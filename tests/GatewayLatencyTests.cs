using ClaudeDamn.Core;
using ClaudeDamn.Helper;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

internal static class GatewayLatencyTests
{
    private static readonly GatewayHealth Good = new(true, "ok", "1.1.1.1", "US");

    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var profile = new GatewayProfile("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        await VerifyOwnerAsync(check, listener, profile.Port, token);
        await VerifyRecoveryAsync(check, profile, token);
        await VerifyStatusPauseAsync(check, profile, token);
        await VerifyRebindAsync(check, profile, token);
        await VerifyBufferedUploadAsync(check, listener, profile, token);
    }

    private static async Task VerifyOwnerAsync(Action<bool, string> check, TcpListener listener, int port, CancellationToken token)
    {
        var api = new NativeNetworkEvidence();
        var owner = new ProcessInfo(Environment.ProcessId, 0, "test", "test.exe", "test");
        using var local = new TcpClient(AddressFamily.InterNetwork);
        await local.ConnectAsync(IPAddress.Loopback, port, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        int client = ((IPEndPoint)peer.Client.RemoteEndPoint!).Port;
        check(api.GatewayClient([owner], client, port) == owner, "live IPv4 TCP owner must match");
        var identity = ProcessSnapshot.InspectProcess(owner.ProcessId);
        var actual = owner with { Path = identity.Path, UserSid = identity.Sid };
        var table = api.CaptureConnections([actual], DateTimeOffset.UtcNow);
        var pair = table.Tcp.Where(t => (t.LocalPort == client && t.RemotePort == port) ||
            (t.LocalPort == port && t.RemotePort == client)).ToArray();
        check(table.Observation.Succeeded && pair.Length == 2 &&
            WindowsEnvironmentProbe.WithoutInternalPairs(pair, [actual], ProcessSnapshot.InspectProcess).Count == 0,
            "live socket pair must have two matching rows and a verified process identity");
        check(api.GatewayClient([owner with { ProcessId = -1 }], client, port) == null &&
              api.GatewayClient([owner], client, 0) == null &&
              api.GatewayClient([owner], client, port == 443 ? 444 : 443) == null &&
              api.GatewayClient([owner, owner], client, port) == null,
              "reject wrong owner, target and ambiguous process identity");
        var broken = new NativeNetworkEvidence(new DetectionEvidenceTests.SyntheticNativeApi { TableError = 5 });
        check(broken.GatewayClient([owner], client, port) == null, "unreadable table must deny access");
        local.Client.Shutdown(SocketShutdown.Send);
        await peer.GetStream().ReadAsync(new byte[1], token);
        check(api.GatewayClient([owner], client, port) == null, "never reuse a previous socket authorization");
    }

    private static async Task VerifyRecoveryAsync(Action<bool, string> check, GatewayProfile profile, CancellationToken token)
    {
        var budget = TimeSpan.FromSeconds(7);
        check(IndependentGateway.DomainBudget(budget, TimeSpan.Zero).TotalSeconds == 4 &&
            IndependentGateway.DomainBudget(budget, TimeSpan.FromSeconds(4)).TotalSeconds == 1 &&
            IndependentGateway.DomainBudget(budget, TimeSpan.FromSeconds(6)) == TimeSpan.Zero,
            "a slow diagnostic cannot spend the final route-check budget");
        int calls = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<GatewayHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<GatewayHealth> Probe(CancellationToken ct)
        {
            if (++calls == 1) return Task.FromResult(Good);
            if (calls == 2) throw new TaskCanceledException("sensitive");
            waiting.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
        using var relay = new IndependentGateway(profile, _ => true, 0, Probe);
        var initial = await relay.ProbeAsync();
        var pending = relay.ProbeAsync();
        await waiting.Task.WaitAsync(token);
        var paused = relay.Snapshot();
        check(paused is { Active: 0, Health: { Ready: false, Rechecking: true, Ip: "" } } &&
              paused.Session != initial.Session && !paused.Health.Detail.Contains("sensitive"),
              "transient loss immediately closes traffic and invalidates the old exit");
        using (var local = new TcpClient())
        {
            await local.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            check(await local.GetStream().ReadAsync(new byte[1], token) == 0, "no access during recheck");
        }
        var joined = relay.ProbeAsync(recheckOnly: true);
        release.SetResult(Good);
        var current = await pending.WaitAsync(token);
        check(await joined.WaitAsync(token) == current && calls == 3 && current.Ready && !current.Rechecking && current.Session == paused.Session &&
              relay.Snapshot().Reconnects == 1, "one fresh exit verification restores the paused session");

        foreach (var (failure, attempts) in new (Exception Error, int Calls)[]
        {
            (new TaskCanceledException(), 2),
            (new HttpRequestException(HttpRequestError.ConnectionError), 2),
            (new HttpRequestException(HttpRequestError.SecureConnectionError), 2),
            (new GatewayHandshakeException(), 1),
            (new GatewayRouteException("DIRECT"), 1),
            (new InvalidDataException("sensitive"), 1)
        })
        {
            int count = 0;
            using var failing = new IndependentGateway(profile, _ => true, 0,
                _ => count++ == 0 ? Task.FromResult(Good) : throw failure);
            await failing.ProbeAsync();
            var result = await failing.ProbeAsync();
            check(!result.Ready && !result.Rechecking && count == 1 + attempts && !result.Detail.Contains("sensitive") &&
                result.Recoverable == (attempts == 2),
                $"bounded retry only for transient errors: {failure.GetType().Name}");
        }

        var routeBlocked = false;
        int probes = 0;
        using var switched = new IndependentGateway(profile, _ => true, 0, _ =>
        {
            if (probes++ == 0) return Task.FromResult(Good);
            routeBlocked = true;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError);
        }, (_, _) => routeBlocked ? throw new GatewayRouteException("DIRECT") : Task.CompletedTask);
        await switched.ProbeAsync();
        check(await switched.ProbeAsync() is { Ready: false, Detail: "DIRECT" } && probes == 2,
            "a route change blocks the retry before contacting the exit provider");

        int tlsCalls = 0;
        using var tls = new IndependentGateway(profile, _ => true, 0, _ => ++tlsCalls == 2
            ? throw new HttpRequestException(HttpRequestError.SecureConnectionError)
            : Task.FromResult(Good));
        var before = await tls.ProbeAsync();
        var after = await tls.ProbeAsync();
        check(after.Ready && tlsCalls == 3 && before.Session != after.Session && tls.Snapshot().Reconnects == 1,
            "TLS recovery requires a new verified session");
    }

    private static async Task VerifyStatusPauseAsync(Action<bool, string> check, GatewayProfile profile, CancellationToken token)
    {
        var slow = new TaskCompletionSource<GatewayHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var relay = new IndependentGateway(profile, _ => true, 0,
            _ => ++calls == 2 ? slow.Task : Task.FromResult(Good));
        var ready = await relay.ProbeAsync();
        var oldProbe = relay.ProbeAsync();
        var ticket = relay.PauseForStatus();
        slow.SetResult(Good);
        check(ticket != ready.Session && !(await oldProbe.WaitAsync(token)).Ready &&
            !(await relay.ProbeAsync(heartbeat: true)).Ready && !relay.ConfirmStatus(ready.Session) &&
            relay.PendingStatus == ticket, "old evidence and heartbeats cannot release a pending status check");
        using var local = new TcpClient();
        await local.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        check(await local.GetStream().ReadAsync(new byte[1], token) == 0, "deny clients during status verification");
        var latest = relay.PauseForStatus();
        check(!relay.ConfirmStatus(ticket) && relay.ConfirmStatus(latest) && !relay.ConfirmStatus(latest) &&
            relay.Snapshot().Health is { Ready: false, Rechecking: true } &&
            (await relay.ProbeAsync(recheckOnly: true)).Ready && calls == 3,
            "only the latest status plus a fresh route and exit check can resume traffic");
    }

    private static async Task VerifyRebindAsync(Action<bool, string> check, GatewayProfile profile, CancellationToken token)
    {
        var next = new ClaudeInstallation("family", "version", "folder", ["new.exe"], "data", null);
        var old = next with { PackageFullName = "old" };
        using var relay = new IndependentGateway(profile, _ => true, 0, _ => Task.FromResult(Good));
        var original = await relay.ProbeAsync();
        var bound = false;
        var refreshes = 0;
        bool Refresh(ClaudeInstallation install)
        {
            refreshes++;
            check(relay.Snapshot().Health is { Ready: false, Rechecking: true }, "pause before WFP replacement");
            return bound = install == next;
        }
        check(relay.VerifyBinding(force => force ? next : old, install => bound && install == next, Refresh) &&
            refreshes == 1, "a successful WFP readback is not reported as a policy failure");
        var paused = relay.Snapshot();
        check(paused.Session != original.Session && paused.Health is { Ready: false, Rechecking: true },
            "rule replacement alone cannot reopen traffic");

        var env = new WindowsEnvironmentProbe();
        async Task<GatewayHealth> Query(GatewayHealth verified)
        {
            var requests = new List<string>();
            var result = await env.ReadGatewayHealthAsync(false, (command, _) =>
            {
                requests.Add(command);
                return Task.FromResult(command == "gateway-flow"
                    ? JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, flow = paused })
                    : JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, health = verified }));
            }, token);
            check(requests.SequenceEqual(["gateway-flow", "gateway-recheck"]), "at most one explicit recheck on transition");
            return result;
        }
        check(!(await Query(original)).Ready, "reject a late successful reply from a replaced session");
        check((await Query(await relay.ProbeAsync())).Ready, "a fresh matching session must pass the monitor");
        check(!relay.VerifyBinding(_ => next, _ => false, _ => true) &&
            relay.Snapshot().Health is { Ready: false, Rechecking: false }, "failed WFP readback remains blocked");
        check(!relay.VerifyBinding(_ => next, _ => false, _ => false) && !relay.Snapshot().Health!.Ready,
            "failed WFP rebuild remains blocked");

        // Traffic is already paused here. Later polls must keep retrying the rebuild.
        bound = false;
        refreshes = 0;
        check(relay.VerifyBinding(_ => next, _ => bound, Refresh) && refreshes == 1 && !relay.Snapshot().Health!.Ready,
            "a failed WFP rebuild must be retried while traffic is paused");
        check((await relay.ProbeAsync()).Ready, "traffic recovers after a later WFP rebuild succeeds");
    }

    private static async Task VerifyBufferedUploadAsync(Action<bool, string> check, TcpListener listener,
        GatewayProfile profile, CancellationToken token)
    {
        foreach (var deny in new[] { false, true })
        {
            int calls = 0;
            Task Guard(string host, CancellationToken ct)
            {
                if (host == "never-resolve.invalid" && ++calls == 2 && deny)
                    throw new GatewayRouteException("DIRECT");
                return Task.CompletedTask;
            }
            using var relay = new IndependentGateway(profile, _ => true, 0, _ => Task.FromResult(Good), Guard);
            await relay.ProbeAsync();
            using var local = new TcpClient();
            await local.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            var front = local.GetStream();
            await front.WriteAsync("CONNECT never-resolve.invalid:443 HTTP/1.1\r\nX: a\r\n\r"u8.ToArray(), token);
            await Task.Delay(20, token);
            check(!listener.Pending(), "partial CONNECT header cannot start upstream traffic");
            await front.WriteAsync("\nfirst"u8.ToArray(), token);
            using var server = await listener.AcceptTcpClientAsync(token);
            var back = server.GetStream();
            await back.ReadExactlyAsync(new byte[3], token);
            await back.WriteAsync(new byte[] { 5, 0 }, token);
            await back.ReadExactlyAsync(new byte[7 + "never-resolve.invalid".Length], token);
            await back.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
            await front.ReadExactlyAsync(new byte["HTTP/1.1 200 Connection Established\r\n\r\n".Length], token);
            if (deny)
            {
                check(await back.ReadAsync(new byte[1], token) == 0 && relay.Snapshot().Upload == 0,
                    "coalesced bytes must not bypass the first-upload route check");
            }
            else
            {
                await front.WriteAsync("second"u8.ToArray(), token);
                var received = new byte[11];
                await back.ReadExactlyAsync(received, token);
                check(Encoding.ASCII.GetString(received) == "firstsecond" && calls == 2,
                    "preserve fragmented headers and early bytes exactly once, in order");
                relay.PauseForStatus();
                check(await back.ReadAsync(new byte[1], token) == 0 && relay.Snapshot().Active == 0,
                    "status pause tears down existing upstream streams");
            }
        }
    }
}
