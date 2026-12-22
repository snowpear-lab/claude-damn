using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

internal static class GatewayRouteTests
{
    private static bool Permitted(Action test)
    {
        try { test(); return true; }
        catch (GatewayRouteException) { return false; }
    }

    private static async Task TestControllerAsync(Action<bool, string> check, CancellationToken token)
    {
        using var api = new TcpListener(IPAddress.Loopback, 0);
        api.Start();
        var endpoint = new ClashEndpoint($"http://{api.LocalEndpoint}", "", "test");
        var guard = ClashInspector.GatewayGuard(7897, _ => Task.FromResult<ClashEndpoint?>(endpoint));
        const string global = """{"mode":"global","mixed-port":7897}""";
        const string direct = """{"mode":"direct","mixed-port":7897}""";
        const string proxies = """{"proxies":{"GLOBAL":{"type":"Selector","all":["p"],"now":"p"},"p":{"type":"Vless"}}}""";
        async Task<bool> Verify(params string[] replies)
        {
            var pending = guard("claude.ai", token);
            for (var i = 0; i < replies.Length; i++)
            {
                using var socket = await api.AcceptTcpClientAsync(token);
                var stream = socket.GetStream();
                using var reader = new StreamReader(stream);
                var line = await reader.ReadLineAsync(token);
                var path = i == 1 ? "/proxies" : "/configs";
                check(line == $"GET {path} HTTP/1.1", "only read the expected controller API");
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                var body = replies[i];
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), token);
            }
            try { await pending; return true; }
            catch (GatewayRouteException) { return false; }
        }
        check(await Verify(global, proxies, global), "live controller initially safe");
        check(!await Verify(global, proxies, direct), "switch while fetching groups invalidates earlier mode");
        check(!await Verify(direct), "do not reuse a successful live result");
        check(!await Verify(global, "{}"), "incomplete controller data blocks routing");
        check(await Verify(global, proxies, global), "controller recovers after bad data");
        api.Stop();
        check(!await Verify(), "controller unavailable must fail closed without YAML or cached decisions");
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        bool Mode(string mode, int port = 7897) => Permitted(() => ClashInspector.GatewayMode(
            JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["mode"] = mode, ["mixed-port"] = port }), 7897));
        check(Mode("Global") && Mode("rule") && !Mode("Direct") && !Mode("unknown") && !Mode("global", 9090),
            "only live known modes on the configured port");
        bool Route(string selected, string[]? fallback = null, string? rule = null)
        {
            var proxies = JsonSerializer.SerializeToElement(new
            {
                GLOBAL = new { type = "Selector", now = "group", all = new[] { "DIRECT", "group" } },
                group = new { type = fallback == null ? "Selector" : "Fallback", now = selected,
                    all = fallback ?? ["DIRECT", "exit", "alias", "GLOBAL", "missing", "bad"] },
                exit = new { type = "Vless" }, other = new { type = "Trojan" },
                alias = new { type = "Direct" }, bad = new { type = "Unknown" }
            });
            return Permitted(() => ClashInspector.VerifyGatewayRoute(rule == null ? "global" : "rule", "api.claude.ai", proxies,
                rule == null ? null : JsonSerializer.SerializeToElement(new { rules = new[]
                {
                    new { type = rule, payload = "claude.ai", proxy = "group" },
                    new { type = "Match", payload = "", proxy = "DIRECT" }
                } })));
        }
        check(Route("exit") && Route("exit", ["exit", "other"]) && !Route("exit", ["exit", "alias"]),
            "allow safe automatic groups but reject a direct fallback");
        foreach (var invalid in new[] { "alias", "DIRECT", "GLOBAL", "missing", "bad", "other" })
            check(!Route(invalid), "unsafe or unverifiable choice " + invalid);
        check(Route("exit", rule: "DomainSuffix") && !Route("exit", rule: "Domain") &&
            !Route("DIRECT", rule: "DomainSuffix") && !Route("exit", rule: "RuleSet"),
            "rule mode respects first match and fails closed on opaque rules");
        check(ClashInspector.GatewayGuard(new("192.168.1.2", 1080)) == null, "private upstream remains independent of local Clash");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await TestControllerAsync(check, token);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var upstream = new GatewayProfile("127.0.0.1", ((IPEndPoint)proxy.LocalEndpoint).Port);
        var direct = true;
        Task Guard(string host, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref direct)) throw new GatewayRouteException("DIRECT");
            return Task.CompletedTask;
        }
        using (var probe = upstream.CreateProbeClient(Guard))
        {
            try { await IndependentGateway.ProbeDomainAsync(probe, token); check(false, "blocked probe must fail"); }
            catch (GatewayRouteException) { check(!proxy.Pending(), "no upstream probe while direct"); }
        }

        var exits = 0;
        TaskCompletionSource<GatewayHealth>? delayed = null;
        var safe = new GatewayHealth(true, "ok", "1.1.1.1", "US");
        using var relay = new IndependentGateway(upstream, _ => true, 0, _ =>
        {
            exits++;
            return delayed?.Task ?? Task.FromResult(safe);
        }, Guard);
        check(!(await relay.ProbeAsync()).Ready && exits == 0, "direct mode blocks before exit probe");
        Volatile.Write(ref direct, false);
        var initial = await relay.ProbeAsync();
        check(initial.Ready, "verified proxy ready");
        async Task<bool> Closed(Stream stream)
        {
            try { return await stream.ReadAsync(new byte[1], token) == 0; }
            catch (IOException) { return true; }
        }
        async Task<TcpClient> Connect(TcpClient client, bool allow)
        {
            await client.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            var front = client.GetStream();
            await front.WriteAsync(new byte[] { 5, 1, 0 }, token);
            await front.ReadExactlyAsync(new byte[2], token);
            byte[] target = [5, 1, 0, 3, 9, .. "claude.ai"u8, 1, 187];
            await front.WriteAsync(target, token);
            var server = await proxy.AcceptTcpClientAsync(token);
            var back = server.GetStream();
            await back.ReadExactlyAsync(new byte[3], token);
            if (!allow) Volatile.Write(ref direct, true);
            await back.WriteAsync(new byte[] { 5, 0 }, token);
            if (allow)
            {
                await back.ReadExactlyAsync(new byte[target.Length], token);
                await back.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
                await front.ReadExactlyAsync(new byte[10], token);
            }
            return server;
        }
        using (var client = new TcpClient())
        using (var server = await Connect(client, false))
            check(await Closed(server.GetStream()) && relay.Snapshot().Health is { Ready: false, Detail: "DIRECT" },
                "no CONNECT target sent if mode changes during greeting");
        Volatile.Write(ref direct, false);
        var restored = await relay.ProbeAsync();
        check(restored.Ready && restored.Session != initial.Session, "recovery needs a fresh exit and session");
        using (var client = new TcpClient())
        using (var server = await Connect(client, true))
        {
            Volatile.Write(ref direct, true);
            await client.GetStream().WriteAsync("blocked"u8.ToArray(), token);
            check(await Closed(server.GetStream()) && relay.Snapshot().Upload == 0,
                "switch after CONNECT blocks first upload");
        }
        Volatile.Write(ref direct, false);
        await relay.ProbeAsync();
        using (var client = new TcpClient())
        using (var server = await Connect(client, true))
        {
            await client.GetStream().WriteAsync("ok"u8.ToArray(), token);
            await server.GetStream().ReadExactlyAsync(new byte[2], token);
            relay.StartMonitoring(TimeSpan.FromMinutes(1));
            delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var prior = relay.ProbeAsync();
            Volatile.Write(ref direct, true);
            check(await Closed(server.GetStream()) && relay.Snapshot() is { Active: 0, Health.Ready: false },
                "route watcher terminates established connections independently of heartbeat");
            Volatile.Write(ref direct, false);
            delayed.SetResult(safe);
            check(!(await prior.WaitAsync(token)).Ready, "old successful probe cannot reopen a blocked session");
            delayed = null;
            check((await relay.ProbeAsync()).Ready, "new session must pass both route and exit after recovery");
        }
    }
}
