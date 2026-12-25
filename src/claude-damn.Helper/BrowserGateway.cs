using System.Net;
using System.Net.Sockets;
using System.Text;
using ClaudeDamn.Core;

namespace ClaudeDamn.Helper;

/// <param name="Session">Ends when forwarding is paused.</param>
/// <param name="Cut">Ends when Claude Desktop is blocked.</param>
internal readonly record struct BrowserPermit(CancellationToken Session, CancellationToken Cut)
{
    public bool Ended => Session.IsCancellationRequested || Cut.IsCancellationRequested;
}

/// <summary>
/// Entrance for browsers: HTTPS to the sites <c>classify</c> accepts, over the same upstream.
/// It forwards only while the main gateway does. A failure here ends that connection alone, so nothing a
/// browser does can pause Claude.
/// </summary>
internal sealed class BrowserGateway : IDisposable
{
    private readonly TcpListener _listener;
    private readonly GatewayUpstream _upstream;
    private readonly GatewayRouteCheck? _checkRoute;
    private readonly Func<string, BrowserHost> _classify;
    private readonly Func<BrowserHost, BrowserPermit?> _permit;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(256);
    private readonly object _gate = new();
    private readonly Task _accept;
    private int _active;
    private long _connected, _refused;
    private string _failure = "";

    /// <param name="permit">Null while this kind of host is not forwarded.</param>
    internal BrowserGateway(GatewayUpstream upstream, GatewayRouteCheck? checkRoute, Func<string, BrowserHost> classify,
        Func<BrowserHost, BrowserPermit?> permit, int port)
    {
        _upstream = upstream;
        _checkRoute = checkRoute;
        _classify = classify;
        _permit = permit;
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        _listener.Start(128);
        _accept = AcceptAsync(_stop.Token);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool Online => !_accept.IsCompleted;

    public BrowserFlow Snapshot()
    {
        lock (_gate) return new(Online, _active, _connected, _refused, _failure);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(token);
                var browser = await _listener.AcceptTcpClientAsync(token);
                _ = Task.Run(async () =>
                {
                    using (browser)
                    try { await ServeAsync(browser); }
                    catch (Exception) { /* The connection has ended. ServeAsync recorded what the user can act on. */ }
                    finally { _slots.Release(); }
                });
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { _listener.Stop(); }
    }

    private async Task ServeAsync(TcpClient browser)
    {
        browser.NoDelay = true;
        var front = browser.GetStream();
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        opening.CancelAfter(TimeSpan.FromSeconds(12));
        Task Reply(string status) =>
            front.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token).AsTask();

        var (line, pending) = await ReadRequestAsync(front, opening.Token);
        if (line.Split(' ') is not [var method, var target, "HTTP/1.1" or "HTTP/1.0"])
        {
            await Reply("400 Bad Request");
            return;
        }
        if (method != "CONNECT")
        {
            // Nothing is ever forwarded in the clear.
            await Reply(!Uri.TryCreate(target, UriKind.Absolute, out var page) || page is not { Scheme: "http", IsDefaultPort: true }
                ? "403 Forbidden"
                // The dedicated window asks whether it is connected here. Its start page has no origin, so websites cannot read this.
                : page == ClaudeWindow.Marker ? "204 No Content\r\nAccess-Control-Allow-Origin: null"
                : _classify(page.IdnHost) != BrowserHost.Other
                ? $"307 Temporary Redirect\r\nLocation: https://{page.IdnHost}{page.PathAndQuery}" : "403 Forbidden");
            return;
        }
        var host = target.EndsWith(":443", StringComparison.Ordinal) ? target[..^4].TrimEnd('.').ToLowerInvariant() : "";
        var kind = _classify(host);
        if (kind == BrowserHost.Other)
        {
            await Reply("403 Forbidden");
            return;
        }
        if (_permit(kind) is not { } permit)
        {
            lock (_gate) _refused++;
            await Reply("503 Service Unavailable");
            return;
        }
        await RelayAsync(front, pending, host, kind, permit, Reply);
    }

    private async Task RelayAsync(NetworkStream front, ReadOnlyMemory<byte> pending, string host, BrowserHost kind,
        BrowserPermit permit, Func<string, Task> reply)
    {
        using var remote = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(permit.Session, permit.Cut, _stop.Token);
        stream.CancelAfter(TimeSpan.FromSeconds(12));
        var token = stream.Token;
        // Shared hosts follow the user's own Clash rules. Refusing them here would break other websites.
        var check = kind == BrowserHost.Claude ? _checkRoute : null;
        var established = false;
        try
        {
            NetworkStream back;
            var reason = "";
            try
            {
                await _upstream.ConnectAsync(remote, token);
                back = remote.GetStream();
                if (check != null) await check(host, token);
                await back.WriteAsync((byte[])[5, 1, 0, 3, (byte)host.Length, .. Encoding.ASCII.GetBytes(host), 1, 187], token);
                var answer = await IndependentGateway.ReadAsync(back, 4, token);
                if (answer is not [5, _, 0, _]) throw new InvalidDataException();
                if (answer[1] != 0) reason = IndependentGateway.ConnectFailure(answer[1]);
                await IndependentGateway.AddressAsync(back, answer[3], token);
                if (reason.Length > 0) throw new IOException();
            }
            catch (Exception error)
            {
                if (permit.Ended || _stop.IsCancellationRequested) return;
                lock (_gate)
                {
                    _refused++;
                    _failure = error is GatewayRouteException ? error.Message.Replace("已暂停转发", "已拒绝该连接")
                        : reason.Length > 0 ? reason : IndependentGateway.ConnectionError(error, "上游端");
                }
                await reply("502 Bad Gateway");
                return;
            }
            await front.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), token);
            established = true;
            lock (_gate)
            {
                _active++;
                _connected++;
                _failure = "";
            }
            stream.CancelAfter(Timeout.Infinite);

            async Task UploadAsync()
            {
                var first = pending;
                if (first.IsEmpty)
                {
                    var buffer = new byte[16384];
                    first = buffer.AsMemory(0, await front.ReadAsync(buffer, token));
                    if (first.IsEmpty) return;
                }
                // Clash can defer its route until the first bytes arrive.
                if (check != null) await check(host, token);
                await back.WriteAsync(first, token);
                await front.CopyToAsync(back, token);
            }
            var send = UploadAsync();
            var receive = back.CopyToAsync(front, token);
            if (await Task.WhenAny(send, receive) == send && send.IsCompletedSuccessfully)
            {
                remote.Client.Shutdown(SocketShutdown.Send);
                await receive;
                return;
            }
            await stream.CancelAsync();
            try { await Task.WhenAll(send, receive); }
            catch (Exception error)
            {
                if (send.Exception?.InnerException is GatewayRouteException route)
                    lock (_gate) _failure = route.Message.Replace("已暂停转发", "已断开该连接").Replace("已拒绝该连接", "已断开该连接");
                else if (error is not (OperationCanceledException or IOException or SocketException)) throw;
            }
        }
        finally { if (established) lock (_gate) _active--; }
    }

    private static async Task<(string Line, ReadOnlyMemory<byte> Extra)> ReadRequestAsync(Stream front, CancellationToken token)
    {
        // A plain request carries cookies, so it can be much longer than a CONNECT.
        var data = new byte[4096];
        for (var used = 0; ;)
        {
            if (used == data.Length)
            {
                if (used >= 65536) throw new InvalidDataException();
                Array.Resize(ref data, used * 2);
            }
            var read = await front.ReadAsync(data.AsMemory(used), token);
            if (read == 0) throw new EndOfStreamException();
            var from = Math.Max(0, used - 3);
            used += read;
            var end = data.AsSpan(from, used - from).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            var line = Encoding.ASCII.GetString(data, 0, data.AsSpan().IndexOf((byte)'\r'));
            return (line, data.AsMemory(from + end + 4, used - from - end - 4).ToArray());
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
