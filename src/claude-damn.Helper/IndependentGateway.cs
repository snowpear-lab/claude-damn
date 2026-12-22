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
    // Several short connections can evict the failure between two UI polls.
    private GatewayEvent? _lastFailure;
    private readonly HashSet<int> _clientPorts = new();
    private readonly Task _accept;
    private Guid _session = Guid.NewGuid();
    private readonly SemaphoreSlim _probing = new(1);
    private readonly Func<CancellationToken, Task<GatewayHealth>>? _testProbe;
    private readonly GatewayRouteCheck? _checkRoute;
    private GatewayHealth _health;
    private CancellationTokenSource? _traffic;
    private int _reconnects;
    private WfpNetworkPolicy? _permit;
    private long _attempts, _connected, _errors, _upload, _download;
    private long? _latency;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool Online => !_stop.IsCancellationRequested && !_accept.IsCompleted;

    internal IndependentGateway(GatewayProfile upstream, Func<IPEndPoint, bool> authorize, int port,
        Func<CancellationToken, Task<GatewayHealth>>? testProbe = null, GatewayRouteCheck? checkRoute = null)
    {
        _upstream = upstream;
        _authorize = authorize;
        _testProbe = testProbe;
        _checkRoute = checkRoute ?? (testProbe == null ? ClashInspector.GatewayGuard(upstream) : null);
        _health = new(false, "正在验证上游出口", Session: _session);
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        _listener.Start(128);
        _accept = AcceptAsync(_stop.Token);
    }

    public static IndependentGateway Open()
    {
        var profile = ManagedGateway.ReadProfile();
        profile.ValidateIndependent();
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
            relay.StartMonitoring(TimeSpan.FromSeconds(5));
            return relay;
        }
        catch { relay.Dispose(); throw; }
    }

    public bool Verified()
    {
        Guid session;
        lock (_events)
        {
            if (!Online) return false;
            if (_permit?.GatewayVerified(ClaudeInstallDiscovery.Discover()) == true) return true;
            if (_traffic == null) return false;
            session = _session;
        }
        // A status request can observe a broken binding before the next heartbeat.
        UpdateHealth(session, new(false, "独立网关的 WFP 绑定未通过复核", CheckedAt: DateTimeOffset.UtcNow));
        return false;
    }

    internal static async Task<GatewayDomainProbe> ProbeDomainAsync(HttpClient proxy, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{GatewayDomainProbe.Host}/");
            using var response = await proxy.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // Even a challenge response proves the named HTTPS endpoint answered.
            return new(DateTimeOffset.UtcNow, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return new(DateTimeOffset.UtcNow, null, "域名连接探测超时");
        }
        catch (GatewayRouteException) { throw; }
        catch (HttpRequestException ex)
        {
            return new(DateTimeOffset.UtcNow, null, ex.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "TLS 握手或证书校验失败",
                HttpRequestError.ProxyTunnelError => "SOCKS5 上游未能建立连接",
                _ => "未收到有效的 HTTPS 响应"
            });
        }
    }

    private async Task<GatewayHealth> CheckExitAsync(bool heartbeat, GatewayHealth current, CancellationToken token)
    {
        if (!Verified()) return new(false, "独立网关的 WFP 绑定未通过复核");
        using var proxy = _upstream.CreateProbeClient(_checkRoute);
        var trace = await proxy.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", token);
        string Value(string name) => trace.Split('\n').FirstOrDefault(s => s.StartsWith(name + "="))?.Split('=')[1].Trim() ?? "";
        var ip = Value("ip");
        var country = Value("loc");
        var config = new ClaudeDamnConfigStore().Load();
        var result = new GatewayHealth(true, "仅允许 Claude 访问本机专用 TCP 端口", ip, country);
        if (!config.IndependentGatewayEnabled || !config.WfpStrictEnabled || config.WfpAllowLoopback ||
            config.ManagedGatewayEnabled || config.ClaudeRoutingEnabled || config.BlockDesktopTelemetry || !Verified())
            return new(false, "独立网关配置或 WFP 绑定未通过复核");
        if (!result.MatchesPolicy(config)) return new(false, "上游未返回符合出口策略的公网 IPv4", ip, country);
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Dns)) return result;
        // Heartbeats must not cause repeated requests to Claude or refresh old evidence.
        if (heartbeat)
            return current.Ready && current.Ip == ip && current.Country == country
                ? result with { Domain = current.Domain } : result;
        var domain = await ProbeDomainAsync(proxy, token);
        return Verified() ? result with { Domain = domain } : new(false, "独立网关的 WFP 绑定未通过复核");
    }

    internal void StartMonitoring(TimeSpan interval)
    {
        _ = MonitorAsync(interval);
        if (_checkRoute != null) _ = WatchRouteAsync(_stop.Token);
    }

    // Keep this independent of potentially slow HTTPS probes and reconnect backoff.
    private async Task WatchRouteAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token))
            {
                Guid session;
                lock (_events)
                {
                    if (_traffic == null) continue;
                    session = _session;
                }
                try { await _checkRoute!(GatewayDomainProbe.Host, token); }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    BlockRoute(session, ex);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void BlockRoute(Guid session, Exception error, GatewayEvent? failure = null)
    {
        var detail = error is GatewayRouteException ? error.Message : "无法确认 Clash 代理路径，已暂停转发";
        UpdateHealth(session, new(false, detail, CheckedAt: DateTimeOffset.UtcNow), failure);
    }

    private async Task MonitorAsync(TimeSpan interval)
    {
        var token = _stop.Token;
        var failures = 0;
        try
        {
            while (true)
            {
                // A manual check can restore the relay during backoff. Resume the normal
                // heartbeat on the next tick without issuing extra probes while offline.
                for (var ticks = 1 << Math.Min(failures, 3); ticks > 0; ticks--)
                {
                    await Task.Delay(interval, token);
                    lock (_events) { if (_health.Ready) break; }
                }
                var health = await ProbeAsync(heartbeat: true);
                failures = health.Ready ? 0 : failures + 1;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task<GatewayHealth> ProbeAsync(bool heartbeat = false)
    {
        var token = _stop.Token;
        await _probing.WaitAsync(token);
        try
        {
            GatewayHealth result;
            GatewayHealth current;
            lock (_events) current = _health;
            var started = Stopwatch.GetTimestamp();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                if (_checkRoute != null) await _checkRoute(GatewayDomainProbe.Host, timeout.Token);
                // Leave time for the next heartbeat and HTTPS timeout before evidence expires at 45s.
                var now = DateTimeOffset.UtcNow;
                if (heartbeat && current is { Ready: true, CheckedAt: { } at } &&
                    now >= at && now - at < TimeSpan.FromSeconds(30))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    await _upstream.CheckUpstreamAsync(timeout.Token);
                    if (_testProbe != null || Verified())
                    {
                        lock (_events) return _health;
                    }
                    result = new(false, "独立网关的 WFP 绑定未通过复核");
                }
                else result = _testProbe != null ? await _testProbe(timeout.Token)
                    : await CheckExitAsync(heartbeat, current, timeout.Token);
                if (result.Ready && _checkRoute != null)
                    await _checkRoute(GatewayDomainProbe.Host, timeout.Token);
            }
            catch (Exception ex) when (ex is GatewayRouteException or GatewayHandshakeException)
            {
                result = new(false, ex.Message);
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                result = new(false, "上游连接或出口探测失败，正在重试");
            }
            return UpdateHealth(current.Session, result with
            {
                CheckedAt = DateTimeOffset.UtcNow,
                ProbeMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
        }
        finally { _probing.Release(); }
    }

    private GatewayHealth UpdateHealth(Guid expectedSession, GatewayHealth result, GatewayEvent? failure = null)
    {
        CancellationTokenSource? previous = null;
        lock (_events)
        {
            _stop.Token.ThrowIfCancellationRequested();
            // A live connection may have detected a newer outage while an HTTPS probe was in flight.
            if (_session != expectedSession) return _health;
            if (failure != null) Record(failure);
            if (!result.Ready && _traffic != null)
            {
                previous = _traffic;
                _traffic = null;
                _clientPorts.Clear();
                _session = Guid.NewGuid();
            }
            if (result.Ready && _traffic == null)
            {
                if (_health.CheckedAt != null)
                {
                    _reconnects++;
                    _events.Clear();
                    _lastFailure = null;
                    _latency = null;
                }
                _traffic = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            }
            _health = result with { Session = _session };
            result = _health;
        }
        previous?.Cancel();
        previous?.Dispose();
        return result;
    }

    public GatewayFlow Snapshot()
    {
        lock (_events)
            return new(_session, DateTimeOffset.UtcNow, _attempts, _clientPorts.Count, _connected, _errors,
                Interlocked.Read(ref _upload), Interlocked.Read(ref _download), _latency, _events.Reverse().ToArray(),
                $"{_upstream.Server}:{_upstream.Port}", _health, _reconnects, _clientPorts.ToArray(), _lastFailure);
    }

    // Call under the same lock as the health or active-port change. A snapshot must
    // never describe a gateway outage as an isolated failure on a healthy relay.
    private void Record(GatewayEvent item)
    {
        if (item.IsFailure())
        {
            _errors++;
            _lastFailure = item;
        }
        if (_events.Count == 8) _events.Dequeue();
        _events.Enqueue(item);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(token);
                var client = await _listener.AcceptTcpClientAsync(token);
                CancellationToken permit;
                lock (_events)
                {
                    if (_traffic == null)
                    {
                        client.Dispose();
                        _slots.Release();
                        continue;
                    }
                    permit = _traffic.Token;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    try
                    {
                        if (_authorize((IPEndPoint)client.Client.RemoteEndPoint!))
                            await RelayAsync(client, permit);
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

    // Never put raw exception text, addresses or hostnames in the event stream.
    private static string ConnectFailure(byte reply) => reply switch
    {
        1 => "SOCKS5 上游返回一般错误",
        2 => "上游规则不允许连接该目标",
        3 => "上游无法到达目标网络",
        4 => "上游无法到达目标主机",
        5 => "上游报告目标拒绝连接",
        6 => "上游报告连接 TTL 已过期",
        7 => "上游不支持此 SOCKS5 命令",
        8 => "上游不支持此地址类型",
        _ => $"SOCKS5 上游返回错误码 {reply}"
    };

    private sealed class TransferException(string reason) : IOException(reason);

    internal static string ConnectionError(Exception error, string side)
    {
        var socket = error as SocketException ?? error.InnerException as SocketException;
        return socket?.SocketErrorCode switch
        {
            SocketError.ConnectionReset => $"{side}连接被重置",
            SocketError.ConnectionAborted => $"{side}连接被中止",
            SocketError.ConnectionRefused => $"{side}拒绝连接",
            SocketError.TimedOut => $"{side}连接超时",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable => $"{side}网络不可达",
            SocketError.Shutdown or SocketError.NotConnected => $"{side}连接已关闭",
            _ when error is OperationCanceledException => $"{side}协商超时",
            _ when error is EndOfStreamException => $"{side}提前关闭连接",
            _ when error is GatewayHandshakeException => error.Message,
            _ when error is InvalidDataException => $"{side}的 SOCKS5 报文无效",
            _ when socket != null => $"{side}网络错误（{socket.ErrorCode}）",
            _ => $"{side}通信失败，未取得具体原因"
        };
    }

    private async Task RelayAsync(TcpClient local, CancellationToken shutdown)
    {
        long id;
        var sourcePort = ((IPEndPoint)local.Client.RemoteEndPoint!).Port;
        Guid session;
        lock (_events)
        {
            if (_traffic?.Token != shutdown) return;
            session = _session;
            id = ++_attempts;
        }
        var target = "TCP";
        GatewayEvent Event(string phase, long? ms = null, string reason = "") =>
            new(DateTimeOffset.UtcNow, id, phase, target, ms, reason);
        GatewayEvent? completed = null;
        var stage = "协商失败";
        var reason = "";
        var side = "Claude 端";
        var started = Stopwatch.GetTimestamp();
        var established = false;
        var negotiatingUpstream = false;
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
                stage = "策略拒绝";
                reason = head is [5, 1, 0, 4] ? "未启用显式 IPv6 目标转发" : "网关仅支持 SOCKS5 TCP CONNECT";
                await front.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
                throw new InvalidDataException();
            }
            var address = await AddressAsync(front, head[3], token);
            target = (head[3] switch { 3 => "域名", 1 => "IPv4", _ => "IPv6" }) + " · TCP " + (address[^2] * 256 + address[^1]);
            lock (_events)
            {
                if (_session != session) return;
                Record(Event("连接上游"));
            }
            stage = "上游失败";
            side = "上游端";
            negotiatingUpstream = true;
            await _upstream.ConnectAsync(remote, token);
            // A failed CONNECT to an individual target must not tear down unrelated streams.
            negotiatingUpstream = false;
            var back = remote.GetStream();
            var host = head[3] == 3
                ? System.Text.Encoding.ASCII.GetString(address, 1, address[0])
                : new IPAddress(address.AsSpan(0, address.Length - 2)).ToString();
            if (_checkRoute != null) await _checkRoute(host, token);
            await back.WriteAsync(head, token);
            await back.WriteAsync(address, token);
            var reply = await ReadAsync(back, 4, token);
            if (reply is not [5, _, 0, _]) throw new InvalidDataException();
            if (reply[1] != 0) reason = ConnectFailure(reply[1]);
            var bound = await AddressAsync(back, reply[3], token);
            side = "Claude 端";
            if (reply[1] == 0) stage = "协商失败";
            await front.WriteAsync(reply, token);
            await front.WriteAsync(bound, token);
            if (reply[1] != 0) throw new IOException();
            var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (_events)
            {
                if (_session != session) return;
                _connected++;
                _latency = ms;
                _clientPorts.Add(sourcePort);
                Record(Event("已连接", ms));
            }
            established = true;
            stage = "传输中断";
            side = "上游端";
            deadline.CancelAfter(Timeout.Infinite);
            var send = PumpAsync(front, back, true, token, host);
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
            completed = Event("已结束");
        }
        catch (GatewayRouteException ex)
        {
            if (shutdown.IsCancellationRequested) return;
            BlockRoute(session, ex, Event("上游策略阻断", reason: ex.Message));
        }
        catch (Exception error)
        {
            if (!shutdown.IsCancellationRequested)
            {
                if (reason.Length == 0)
                    reason = error is TransferException transfer ? transfer.Message : ConnectionError(error, side);
                var failure = Event(stage, reason: reason);
                if (negotiatingUpstream)
                    UpdateHealth(session, new(false, reason, CheckedAt: failure.At), failure);
                else completed = failure;
            }
        }
        finally
        {
            lock (_events)
            {
                if (_session == session)
                {
                    if (established) _clientPorts.Remove(sourcePort);
                    if (completed != null) Record(completed);
                }
            }
        }
    }

    private async Task PumpAsync(Stream source, Stream destination, bool upload, CancellationToken token, string? firstHost = null)
    {
        var buffer = new byte[16384];
        while (true)
        {
            int count;
            try { count = await source.ReadAsync(buffer, token); }
            catch (Exception error) when (error is IOException or SocketException)
            {
                throw new TransferException(ConnectionError(error, upload ? "Claude 端" : "上游端"));
            }
            if (count == 0) return;
            // Mihomo can defer route selection until the first bytes arrive.
            if (firstHost != null && _checkRoute != null)
            {
                await _checkRoute(firstHost, token);
                firstHost = null;
            }
            try { await destination.WriteAsync(buffer.AsMemory(0, count), token); }
            catch (Exception error) when (error is IOException or SocketException)
            {
                throw new TransferException(ConnectionError(error, upload ? "上游端" : "Claude 端"));
            }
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
