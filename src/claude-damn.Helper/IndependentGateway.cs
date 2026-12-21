using ClaudeDamn.Core;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;

namespace ClaudeDamn.Helper;

// Dedicated SOCKS5 CONNECT relay. No route changes, payload inspection or destination logging.
internal sealed class IndependentGateway : IDisposable
{
    private readonly TcpListener _listener;
    private readonly GatewayProfile _upstream;
    private readonly Func<IPEndPoint, bool> _authorize;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(128);
    private readonly Queue<GatewayEvent> _events = new();
    private readonly Task _accept;
    private readonly Guid _session = Guid.NewGuid();
    private WfpNetworkPolicy? _permit;
    private long _attempts, _connected, _errors, _upload, _download;
    private int _active;
    private long? _latency;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool Online => !_stop.IsCancellationRequested && !_accept.IsCompleted;

    internal IndependentGateway(GatewayProfile upstream, Func<IPEndPoint, bool> authorize, int port)
    {
        _upstream = upstream;
        _authorize = authorize;
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        _listener.Start(128);
        _accept = AcceptAsync(_stop.Token);
    }

    public static async Task<IndependentGateway> OpenAsync()
    {
        var profile = ManagedGateway.ReadProfile();
        profile.Validate();
        if (profile.Server == "127.0.0.1" && profile.Port == ClaudeDamnConfig.IndependentPort)
            throw new InvalidOperationException("上游端口与独立网关冲突");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await profile.CheckUpstreamAsync(timeout.Token);
        var install = ClaudeInstallDiscovery.Discover(true);
        var paths = install.ExecutablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("无法验证当前用户");
        bool Authorize(IPEndPoint peer)
        {
            var owners = new WindowsProcessInspector().FindClaudeProcessTree()
                .Where(p => p.UserSid == sid && paths.Contains(p.Path)).ToArray();
            if (owners.Length == 0) return false;
            var table = new NativeNetworkEvidence().CaptureConnections(owners, DateTimeOffset.UtcNow);
            return table.Observation.Succeeded && table.Tcp.Any(t => t.LocalPort == peer.Port &&
                t.LocalAddress == "127.0.0.1" && t.RemoteAddress == "127.0.0.1" && t.RemotePort == ClaudeDamnConfig.IndependentPort);
        }
        var relay = new IndependentGateway(profile, Authorize, ClaudeDamnConfig.IndependentPort);
        try
        {
            if (new WindowsProcessInspector().FindClaudeProcessTree().Count != 0)
                throw new InvalidOperationException("Claude 已重新启动，请退出后重试");
            relay._permit = WfpNetworkPolicy.OpenGatewayPermit(install);
            return relay;
        }
        catch { relay.Dispose(); throw; }
    }

    public bool Verified()
    {
        lock (_events)
            return Online && _permit?.GatewayVerified(ClaudeInstallDiscovery.Discover()) == true;
    }

    public async Task<GatewayHealth> ProbeAsync()
    {
        if (!Verified()) return new(false, "独立网关的 WFP 绑定未通过复核");
        using var proxy = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://{_upstream.Server}:{_upstream.Port}"),
            UseProxy = true, AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 16384 };
        var trace = await proxy.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace");
        string Value(string name) => trace.Split('\n').FirstOrDefault(s => s.StartsWith(name + "="))?.Split('=')[1].Trim() ?? "";
        var ip = Value("ip");
        var country = Value("loc");
        return Verified() && IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
            country.Length == 2 && country.All(char.IsAsciiLetterUpper)
            ? new(true, "仅允许 Claude 访问本机专用 TCP 端口", ip, country, _session)
            : new(false, "独立网关上游未返回有效 IPv4 出口");
    }

    public GatewayFlow Snapshot()
    {
        lock (_events)
            return new(_session, DateTimeOffset.UtcNow, _attempts, _active, _connected, _errors,
                Interlocked.Read(ref _upload), Interlocked.Read(ref _download), _latency, _events.Reverse().ToArray());
    }

    private void Record(long id, string stage, string target, long? ms = null)
    {
        lock (_events)
        {
            if (_events.Count == 8) _events.Dequeue();
            _events.Enqueue(new(DateTimeOffset.UtcNow, id, stage, target, ms));
        }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(token);
                var client = await _listener.AcceptTcpClientAsync(token);
                _ = Task.Run(async () =>
                {
                    using (client)
                    try
                    {
                        if (_authorize((IPEndPoint)client.Client.RemoteEndPoint!))
                            await RelayAsync(client, token);
                    }
                    catch (Exception) { /* Reject clients whose ownership could not be established. */ }
                    finally { _slots.Release(); }
                });
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { if (!token.IsCancellationRequested) Dispose(); }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken token)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    private static async Task<byte[]> AddressAsync(Stream stream, byte type, CancellationToken token)
    {
        if (type == 3)
        {
            var length = (await ReadAsync(stream, 1, token))[0];
            if (length == 0) throw new InvalidDataException();
            return [length, .. await ReadAsync(stream, length + 2, token)];
        }
        return await ReadAsync(stream, type switch { 1 => 6, 4 => 18, _ => throw new InvalidDataException() }, token);
    }

    private async Task RelayAsync(TcpClient local, CancellationToken shutdown)
    {
        long id;
        lock (_events) id = ++_attempts;
        var target = "TCP";
        var stage = "协商失败";
        var started = Stopwatch.GetTimestamp();
        var established = false;
        using var remote = new TcpClient(AddressFamily.InterNetwork);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            var front = local.GetStream();
            var hello = await ReadAsync(front, 2, token);
            if (hello[0] != 5 || !(await ReadAsync(front, hello[1], token)).Contains((byte)0))
                throw new InvalidDataException();
            await front.WriteAsync(new byte[] { 5, 0 }, token);
            var head = await ReadAsync(front, 4, token);
            if (head is not [5, 1, 0, _] || (head[3] == 4 && !_upstream.ForwardIpv6))
            {
                await front.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
                stage = "策略拒绝";
                throw new InvalidDataException();
            }
            var address = await AddressAsync(front, head[3], token);
            target = (head[3] switch { 3 => "域名", 1 => "IPv4", _ => "IPv6" }) + " · TCP " + (address[^2] * 256 + address[^1]);
            Record(id, "连接上游", target);
            stage = "上游失败";
            await remote.ConnectAsync(IPAddress.Parse(_upstream.Server), _upstream.Port, token);
            var back = remote.GetStream();
            await back.WriteAsync(new byte[] { 5, 1, 0 }, token);
            if (await ReadAsync(back, 2, token) is not [5, 0]) throw new InvalidDataException();
            await back.WriteAsync(head, token);
            await back.WriteAsync(address, token);
            var reply = await ReadAsync(back, 4, token);
            if (reply is not [5, _, 0, _]) throw new InvalidDataException();
            var bound = await AddressAsync(back, reply[3], token);
            await front.WriteAsync(reply, token);
            await front.WriteAsync(bound, token);
            if (reply[1] != 0) throw new IOException();
            var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (_events) { _connected++; _active++; _latency = ms; }
            established = true;
            Record(id, "已连接", target, ms);
            stage = "传输中断";
            deadline.CancelAfter(Timeout.Infinite);
            var send = PumpAsync(front, back, true, token);
            var receive = PumpAsync(back, front, false, token);
            var finished = await Task.WhenAny(send, receive);
            if (finished == send && send.IsCompletedSuccessfully)
            {
                remote.Client.Shutdown(SocketShutdown.Send);
                await receive;
            }
            else
            {
                await deadline.CancelAsync();
                try { await Task.WhenAll(send, receive); } catch (OperationCanceledException) { }
                await finished;
            }
            Record(id, "已结束", target);
        }
        catch (Exception)
        {
            if (!shutdown.IsCancellationRequested)
            {
                lock (_events) _errors++;
                Record(id, stage, target);
            }
        }
        finally
        {
            if (established) lock (_events) _active--;
        }
    }

    private async Task PumpAsync(Stream source, Stream destination, bool upload, CancellationToken token)
    {
        var buffer = new byte[16384];
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
            if (upload) Interlocked.Add(ref _upload, count);
            else Interlocked.Add(ref _download, count);
        }
    }

    public void Dispose()
    {
        lock (_events)
        {
            _permit?.Dispose();
            _permit = null;
        }
        _stop.Cancel();
        _listener.Stop();
    }
}
