using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

internal static class IndependentGatewayTests
{
    internal sealed class FakeSetup : IGatewaySetup
    {
        public GatewayUpstream? Saved { get; set; }
        public GatewayUpstream? Detected { get; set; }
        public int Detections { get; private set; }
        public int Writes { get; private set; }
        public bool CancelInstall { get; set; }
        public GatewayUpstream? Read() => Saved;
        public Task<GatewayUpstream?> DetectAsync(ClaudeDamnConfig config, CancellationToken token)
        {
            Detections++;
            return Task.FromResult(Detected);
        }
        public Task InstallAsync(GatewayUpstream profile, GatewayUpstream? previous)
        {
            if (CancelInstall) throw new System.ComponentModel.Win32Exception(1223);
            if (Saved != previous) throw new InvalidOperationException("profile changed");
            Writes++;
            Saved = profile;
            return Task.CompletedTask;
        }
    }

    private sealed class Prompt : IUserPrompt
    {
        public Func<bool> Accept { get; set; } = () => true;
        public string Message { get; private set; } = "";
        public void ShowMainWindow() { }
        public void Alert(string title, string message, bool warning = true) => Message = message;
        public bool Confirm(string title, string message, bool warning = true, string action = "继续")
        {
            Message = message;
            return Accept();
        }
    }

    internal sealed class Probe(NetworkSnapshot network) : IEnvironmentProbe
    {
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken token) => Task.FromResult(network);
    }

    private static async Task VerifySetupAsync(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-gateway-app-");
        try
        {
            var prompt = new Prompt();
            var helper = new ProtectionCoordinatorTests.FakeHelper();
            var checks = new ProtectionCoordinatorTests.FakeChecks();
            var sample = await new ExtendedFakeProbe().CaptureNetworkAsync(new(), [], true, CancellationToken.None);
            var fullChecks = 0;
            checks.Always = (_, full, _) =>
            {
                if (full) fullChecks++;
                return Task.FromResult(new ClaudeDamnReport(DateTimeOffset.UtcNow, [], sample, []));
            };
            var setup = new FakeSetup();
            var services = ProtectionCoordinatorTests.FakeServices(folder.FullName, helper, checks, gateway: setup);
            var store = services.ConfigStore;
            using var coordinator = new ProtectionCoordinator(prompt, Dispatcher.CurrentDispatcher, services);
            check(!await coordinator.ChangeIndependentAsync(true) && prompt.Message.Contains("未识别"), "missing proxy requires manual setup");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            setup.Detected = new("127.0.0.1", port);
            prompt.Accept = () => false;
            check(!await coordinator.ChangeIndependentAsync(true) && prompt.Message.Contains($":{port}"), "confirm the detected port");
            prompt.Accept = () => true;
            var status = helper.Status;
            helper.Status = status with { SupportsGatewayMonitoring = false };
            check(!await coordinator.ChangeIndependentAsync(true) && prompt.Message == GatewayHealth.UpdateHelper, "old helper rejected");
            helper.Status = status with { Success = false };
            check(!await coordinator.ChangeIndependentAsync(true) && setup.Writes == 0, "helper unavailable before privileged write");
            helper.Status = status;
            setup.CancelInstall = true;
            check(!await coordinator.ChangeIndependentAsync(true) && setup.Writes == 0 && !File.Exists(store.ConfigPath)
                && helper.Commands.Count == 0, "UAC cancellation preserves settings and protections");
            setup.CancelInstall = false;
            check(await coordinator.ChangeIndependentAsync(true) && setup.Writes == 1 && setup.Saved == setup.Detected &&
                store.Load() is { IndependentGatewayEnabled: true, WfpStrictEnabled: true, WfpAllowLoopback: false } &&
                helper.Commands.SequenceEqual(["gateway-start-claude"]) && fullChecks == 1, "first run configures, starts, then verifies");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            async Task<bool> WithGreeting(string? localPort = null)
            {
                var start = coordinator.ChangeIndependentAsync(true, localPort == null ? null : GatewaySetup.Local(localPort));
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                await stream.ReadExactlyAsync(new byte[3], token);
                await stream.WriteAsync(new byte[] { 5, 0 }, token);
                return await start.WaitAsync(token);
            }
            var detections = setup.Detections;
            setup.Saved = setup.Saved! with { ForwardIpv6 = true };
            check(await WithGreeting(port.ToString()) && setup.Saved.ForwardIpv6 && setup.Writes == 1,
                "confirming the same address preserves IPv6");
            helper.Clear();
            prompt.Accept = () => { setup.Saved = null; return true; };
            check(!await WithGreeting() && helper.Commands.Count == 0, "profile changed after confirmation");
            setup.Saved = setup.Detected;
            prompt.Accept = () => { File.Delete(store.ConfigPath); return true; };
            check(!await WithGreeting() && !File.Exists(store.ConfigPath) && helper.Commands.Count == 0,
                "deletion while confirming must not resurrect a stale config");
            prompt.Accept = () => true;
            store.Save(coordinator.State.Config);
            listener.Stop();
            check(!await coordinator.ChangeIndependentAsync(true) && setup.Detections == detections && helper.Commands.Count == 0,
                "saved offline proxy is never replaced by detection");
            var previous = store.Load();
            await coordinator.SaveSettingsAsync(previous with { IndependentGatewayEnabled = false }, previous, true, _ => { });
            check(store.Load().IndependentGatewayEnabled, "restored settings cannot disable the gateway");
            helper.Status = status with { SupportsGatewayMonitoring = false };
            check(await coordinator.ChangeIndependentAsync(false) && !store.Load().IndependentGatewayEnabled &&
                helper.Commands.Contains("gateway-disable"), "legacy helper still allows explicit shutdown");
            await coordinator.SaveSettingsAsync(previous, store.Load(), true, _ => { });
            check(!store.Load().IndependentGatewayEnabled, "restored settings cannot start the gateway");
            await coordinator.ExitAsync();
        }
        finally { folder.Delete(true); }
    }

    private static async Task VerifyProbeAsync(Action<bool, string> check, GatewayFlow sample, CancellationToken token)
    {
        var probe = new WindowsEnvironmentProbe();
        var commands = new List<string>();
        var response = JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, flow = sample });
        Task<GatewayHealth> Query(bool full = false) => probe.ReadGatewayHealthAsync(full, (command, _) =>
        {
            commands.Add(command);
            return Task.FromResult(response);
        }, token);
        check(await Query() == sample.Health, "light check reads current helper evidence");
        foreach (var invalid in new[]
        {
            sample with { Health = null },
            sample with { Health = sample.Health! with { Ready = false } },
            sample with { Session = Guid.NewGuid() },
            sample with { Health = sample.Health! with { CheckedAt = sample.At.AddSeconds(-46) } }
        })
        {
            response = JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, flow = invalid });
            check(!(await Query()).Ready, "unavailable or stale helper evidence fails closed");
        }
        check(commands.Count == 5 && commands.All(command => command == "gateway-flow"), "light checks do not interrupt backoff");
        response = JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, health = sample.Health! with { CheckedAt = null } });
        check(!(await Query(true)).Ready, "legacy full probe cannot satisfy the launch gate");
        response = JsonSerializer.SerializeToElement(new { ok = true, health = sample.Health });
        check(!(await Query(true)).Ready, "legacy helper with valid exit but no route guard is unsafe");
        response = JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, health = sample.Health });
        check((await Query(true)).Ready && commands[^1] == "gateway-probe", "self-check requests fresh exit");
    }

    private static async Task VerifyHeartbeatAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var profile = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        var exit = new GatewayHealth(true, "ok", "1.1.1.1", "US");
        using var gateway = new IndependentGateway(profile, _ => true, 0, _ => Task.FromResult(exit));
        var first = await gateway.ProbeAsync();
        async Task<GatewayHealth> Heartbeat(byte method)
        {
            var probe = gateway.ProbeAsync(heartbeat: true);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var hello = new byte[3];
            await stream.ReadExactlyAsync(hello, token);
            check(hello is [5, 1, 0], "heartbeat uses the pinned SOCKS5 endpoint");
            await stream.WriteAsync(new byte[] { 5, method }, token);
            return await probe.WaitAsync(token);
        }
        check(await Heartbeat(0) == first, "heartbeat cannot extend the age of the verified public exit");
        var failed = await Heartbeat(2);
        check(!failed.Ready && failed.Session != first.Session, "authentication change pauses forwarding");
        exit = new(false, "unexpected country", "1.1.1.1", "FR");
        check(!(await gateway.ProbeAsync(heartbeat: true)).Ready && gateway.Snapshot().Reconnects == 0,
            "handshake alone cannot restore traffic after a policy failure");
        exit = new(true, "ok", "1.1.1.1", "US");
        check((await gateway.ProbeAsync()).Ready && gateway.Snapshot().Reconnects == 1, "manual recovery verifies the exit");
        var restored = gateway.Snapshot();
        check(!gateway.Verified() && gateway.Snapshot() is { Health.Ready: false } unverified &&
            unverified.Session != restored.Session, "missing WFP permit invalidates the live session immediately");
    }

    private static async Task VerifyDomainAsync(Action<bool, string> check, NetworkSnapshot network, ClaudeDamnConfig config)
    {
        const string id = ClaudeDamnCheckIds.Dns;
        var clock = new FakeClock();
        var now = clock.UtcNow;
        var health = network.IndependentGateway! with { CheckedAt = now };
        // Observe the real .NET SOCKS handshake without ever reaching an external host.
        using (var upstream = new TcpListener(IPAddress.Loopback, 0))
        {
            upstream.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            using var client = new GatewayUpstream("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port)
                .CreateProbeClient((_, _) => Task.CompletedTask);
            var attempt = IndependentGateway.ProbeDomainAsync(client, token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var greeting = new byte[3];
            await stream.ReadExactlyAsync(greeting, token);
            check(greeting is [5, 1, 0], "domain probe uses SOCKS5");
            await stream.WriteAsync(new byte[] { 5, 0 }, token);
            var header = new byte[5];
            await stream.ReadExactlyAsync(header, token);
            check(header is [5, 1, 0, 3, 9], "SOCKS5 CONNECT passes the hostname, not an IP");
            var destination = new byte[11];
            await stream.ReadExactlyAsync(destination, token);
            check(Encoding.ASCII.GetString(destination, 0, 9) == "claude.ai" && destination[9] == 1 && destination[10] == 187,
                "proxy receives claude.ai:443");
            await stream.WriteAsync(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
            check(!(await attempt).Responded, "SOCKS refusal cannot satisfy the domain check");
        }
        using var challenge = new HttpClient(new MockHttpHandler(request =>
        {
            check(request.Method == HttpMethod.Head && request.RequestUri?.AbsoluteUri == "https://claude.ai/",
                "domain check uses a fixed HTTPS target");
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }));
        var response = await IndependentGateway.ProbeDomainAsync(challenge, CancellationToken.None);
        check(response.Responded && response.HttpStatus == 403, "HTTP challenge proves domain connectivity");
        using var broken = new HttpClient(new MockHttpHandler(_ => throw new HttpRequestException(HttpRequestError.SecureConnectionError)));
        var tls = await IndependentGateway.ProbeDomainAsync(broken, CancellationToken.None);
        check(!tls.Responded && tls.Error.Contains("TLS"), "TLS failure is not a DNS verdict");

        async Task<ClaudeDamnReport> Report(GatewayHealth status, bool disabled = false)
        {
            var observations = new Dictionary<string, CollectionObservation>(network.Observations!);
            if (status.Domain is { } probe) observations[id] = new(probe.Responded, probe.CheckedAt, probe.Error, true);
            var snapshot = network with { IndependentGateway = status, Observations = observations };
            return await new ClaudeDamnCheckEngine(new Probe(snapshot), new FakeInspector(), clock)
                .RunAsync(disabled ? config with { DisabledOptionalChecks = [id] } : config, false, CancellationToken.None);
        }
        var sample = response with { CheckedAt = now.AddMinutes(-1) };
        var good = health with { Domain = sample };
        var report = await Report(good);
        var monitor = new MonitorSnapshot(report, config);
        var row = monitor.Rows.Single(r => r.Check.Id == id);
        var detail = ChecksComposer.Detail(monitor, report, config, id)!;
        check(row.Check.Status == CheckStatus.Ok && row.Check.IsCached && row.Check.ObservedAt == sample.CheckedAt &&
            !row.IsIssue && row.Reading.Contains("claude.ai") && !row.Check.Evidence.ContainsKey("servers") &&
            detail.Facts.Any(f => f.Value.Contains("403")) && detail.Facts.Any(f => f.Value.Contains("Windows DNS")),
            "independent DNS shows the actual target and scope instead of empty TUN counters");
        foreach (var invalid in new[] { health, good with { Ready = false }, good with { CheckedAt = now.AddSeconds(-46) },
                     good with { Domain = sample with { CheckedAt = now.AddMinutes(-31) } },
                     good with { Domain = sample with { CheckedAt = now.AddMinutes(1) } } })
            check((await Report(invalid)).Checks.Single(c => c.Id == id).Status == CheckStatus.Unknown,
                "offline, missing or stale domain evidence cannot pass");
        var failure = (await Report(health with { Domain = tls with { CheckedAt = now } })).Checks.Single(c => c.Id == id);
        check(failure.Status == CheckStatus.Warn && !failure.Blocking && failure.Detail.Contains("TLS"),
            "domain failure is advisory");
        check((await Report(good, true)).Checks.Single(c => c.Id == id).Status == CheckStatus.Skip, "disabled domain check");
    }

    private static async Task VerifyUdpAsync(Action<bool, string> check, NetworkSnapshot network, ClaudeDamnConfig config)
    {
        const string id = ClaudeDamnCheckIds.TcpOnlyPolicy;
        var clock = new FakeClock();
        var now = clock.UtcNow;
        var policy = new CollectionObservation(true, now.AddSeconds(-2));
        var observations = new Dictionary<string, CollectionObservation>(network.Observations!)
        {
            [ClaudeDamnCheckIds.WfpPolicy] = policy,
            [id] = policy
        };
        var active = network with
        {
            IndependentGateway = network.IndependentGateway! with { CheckedAt = now },
            TcpOnlyState = "off",
            Observations = observations,
            UdpEndpoints = [new(10, "UDP", "0.0.0.0", 53201)]
        };
        Task<ClaudeDamnReport> Report(NetworkSnapshot sample, bool extra = false) =>
            new ClaudeDamnCheckEngine(new Probe(sample), new FakeInspector(), clock)
                .RunAsync(config with { TcpOnlyEnabled = extra }, true, CancellationToken.None);
        var report = await Report(active);
        var monitor = new MonitorSnapshot(report, config);
        var row = monitor.Rows.Single(r => r.Check.Id == id);
        check(row.Check.Status == CheckStatus.Ok && !row.Check.Blocking && row.Check.ObservedAt == policy.ObservedAt &&
              monitor.ProtectionStatus(id).Text == "网关已核验" && monitor.UdpCount == 1,
            "gateway rules can be verified while the extra switch is off and a local UDP endpoint is bound");
        var facts = ChecksComposer.Detail(monitor, report, config, id)!.Facts;
        check(facts.Any(f => f.Value.Contains("WFP")) && facts.Any(f => f.Value.Contains("抓包")),
            "UDP detail distinguishes WFP rule readback from packet capture");
        foreach (var invalid in new[]
        {
            active with { IndependentGateway = null }, active with { WfpPolicyState = "stale" },
            active with { HelperAlive = false }, active with { FirewallPolicyEffective = false },
            active with { IndependentGateway = active.IndependentGateway! with { CheckedAt = now.AddSeconds(-46) } },
            active with { Observations = null }, active with { Observations = new Dictionary<string, CollectionObservation>(observations)
                { [ClaudeDamnCheckIds.WfpPolicy] = policy with { IsCached = true } } }
        })
            check((await Report(invalid)).Checks.Single(c => c.Id == id).Status == CheckStatus.Unknown,
                "invalid evidence must not claim gateway UDP protection");
        var stale = EvidenceFreshness.AfterSingleCheckFailure(report, ClaudeDamnCheckIds.WfpPolicy, 5000, true);
        check(new MonitorSnapshot(stale, config).ProtectionStatus(id).Text == "已过期",
            "failed WFP retest invalidates the dependent UDP result");
        var missing = await Report(active, true);
        check(missing.BlockingFailures.Any(c => c.Id == id && c.Status == CheckStatus.Fail),
            "gateway protection cannot substitute for an enabled firewall rule");
        var both = await Report(active with { TcpOnlyState = "active", TcpOnlyDetail = "已读回额外阻断规则" }, true);
        check(new MonitorSnapshot(both, config with { TcpOnlyEnabled = true }).ProtectionStatus(id).Text == "规则已核验",
            "enabled firewall rule has independent evidence");
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("Independent: " + message); }
        await ProtectionCoordinatorTests.OnDispatcherAsync(() => VerifySetupAsync(Check));
        await VerifyHeartbeatAsync(Check);
        await GatewayRouteTests.RunAsync(Check);
        var cfg = new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true);
        var network = new NetworkSnapshot("", "", "127.0.0.1", "", "1.1.1.1", "US", "", "", [], [], [],
            false, new Dictionary<string, string>(), FirewallPolicyEffective: true, WfpPolicyState: "active",
            TcpEndpoints: [new(10, "TCP", "127.0.0.1", 63412, "127.0.0.1", ClaudeDamnConfig.IndependentPort)],
            Observations: new Dictionary<string, CollectionObservation>
            {
                [ClaudeDamnCheckIds.ActiveConnections] = new(true, DateTimeOffset.UtcNow)
            },
            IndependentGateway: new(true, "ok", "1.1.1.1", "US", Guid.NewGuid(), CheckedAt: new FakeClock().UtcNow));
        Task<ClaudeDamnReport> Report(NetworkSnapshot snapshot) =>
            new ClaudeDamnCheckEngine(new Probe(snapshot), new FakeInspector(), new FakeClock())
                .RunAsync(cfg, true, CancellationToken.None);
        async Task<bool> Gate(NetworkSnapshot snapshot) =>
            ProtectionPolicyEvaluator.EvaluateLaunchGate(await Report(snapshot), false, false).Allowed;

        var allowedEndpoint = network.TcpEndpoints!.Single();
        var mixed = network with { TcpEndpoints = [allowedEndpoint, allowedEndpoint with { RemotePort = 7890 },
            allowedEndpoint with { RemoteAddress = "203.0.113.10" }] };
        foreach (var incomplete in new[] { network with { TcpEndpoints = null }, mixed with { Observations = null },
            mixed with { Observations = new Dictionary<string, CollectionObservation>
                { [ClaudeDamnCheckIds.ActiveConnections] = new(false, new FakeClock().UtcNow) } } })
        {
            var failure = (await Report(incomplete)).BlockingFailures.Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections);
            var notice = BlockNotice.Create([failure], null, null, new FakeClock().UtcNow);
            Check(failure.Status == CheckStatus.Fail && failure.Evidence["unexpected"] == "unknown" &&
                notice.Reason.Contains("采集失败") && !notice.Reason.Contains("异常连接"),
                "采集不完整时应阻断，不能根据部分连接断言存在异常");
        }
        var unexpected = (await Report(mixed)).BlockingFailures.Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections);
        var reason = BlockNotice.Create([unexpected], null, null, new FakeClock().UtcNow).Reason;
        Check(unexpected.Status == CheckStatus.Fail && unexpected.Evidence["unexpected"] == "nonzero" &&
            reason.Contains("2 条异常连接") && reason.Contains(ClaudeDamnConfig.IndependentPort.ToString()) &&
            !reason.Contains("采集失败") && !reason.Contains("203.0.113.10"),
            "仅统计目标地址或端口不符的连接，阻断提示不显示远端地址");
        Check(await Gate(network with { TcpEndpoints = [] }), "成功采集到空连接表时应允许启动");
        await VerifyDomainAsync(Check, network, cfg);
        await VerifyUdpAsync(Check, network, cfg);
        Check(await Gate(network), "independent mode does not need TUN");
        var observed = new FakeClock().UtcNow;
        foreach (var at in new DateTimeOffset?[] { null, observed.AddSeconds(-46), observed.AddSeconds(1) })
            Check(!await Gate(network with { IndependentGateway = network.IndependentGateway! with { CheckedAt = at } }),
                "missing, expired or future gateway evidence must deny launch");
        var readyReport = await Report(network);
        Check(ProtectionPolicyEvaluator.RoutingEvidenceCurrent(cfg, readyReport, observed) &&
              !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(cfg, readyReport, observed.AddSeconds(46)),
              "gateway evidence must still be current at launch or recovery");
        Check(!await Gate(network with { IndependentGateway = null }) &&
              !await Gate(network with { WfpPolicyState = "off" }) &&
              !await Gate(network with { HelperAlive = false }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "127.0.0.1", 50002, "127.0.0.1", 7890)] }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "192.168.1.5", 50002, "1.1.1.1", 443)] }),
              "fail closed on missing gateway, policy, helper, foreign loopback or direct traffic");
        var args = ClaudeLauncher.CreateStartInfo(@"C:\Apps\Claude.exe", true).ArgumentList;
        Check(args.Contains("--proxy-server=socks5://127.0.0.1:37429") && args.Contains("--disable-quic") &&
            !args.Contains("--no-proxy-server"), "explicit proxy launch");
        foreach (var invalid in new[] { cfg with { ManagedGatewayEnabled = true }, cfg with { WfpAllowLoopback = true },
                     cfg with { ClaudeRoutingEnabled = true }, cfg with { WfpStrictEnabled = false } })
        {
            try { ClaudeDamnConfigStore.SanitizeAndValidate(invalid, true); failures.Add("accepted inconsistent gateway settings"); }
            catch (ArgumentException) { }
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var endpoint = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        foreach (var invalid in new[] { "", "-1", "0", "65536", "37429", "81 -other" })
        {
            try { GatewaySetup.Local(invalid); failures.Add("Unexpected gateway port " + invalid); }
            catch (ArgumentException) { }
        }
        var temp = Directory.CreateTempSubdirectory("cdg-upstream-");
        try
        {
            var path = Path.Combine(temp.FullName, "gateway.json");
            var empty = GatewaySetup.Fingerprint(null);
            GatewaySetup.WriteAtomic(path, GatewaySetup.Local("7897"), empty);
            try { GatewaySetup.WriteAtomic(path, GatewaySetup.Local("7898"), empty); Check(false, "stale profile overwritten"); }
            catch (InvalidOperationException) { }
            Check(GatewaySetup.ReadProfile(path)?.Port == 7897 && temp.GetFiles().Length == 1, "changed profile preserved");
            GatewaySetup.WriteAtomic(path, GatewaySetup.Local("7898"), GatewaySetup.Fingerprint(GatewaySetup.ReadProfile(path)));
            Check(JsonSerializer.Deserialize<GatewayProfile>(File.ReadAllText(path)) is
                { Server: "127.0.0.1", Port: 7898, ForwardIpv6: false }, "new profile readable by helper");
        }
        finally { temp.Delete(true); }
        var allowed = new GatewayHealth(true, "ok", "1.1.1.1", "US");
        Check(allowed.MatchesPolicy(cfg) && !allowed.MatchesPolicy(cfg with { ExpectedExitCountry = "FR" }) &&
            !allowed.MatchesPolicy(cfg with { ExpectedExitIp = "8.8.8.8" }) &&
            !(allowed with { Ip = "127.0.0.1" }).MatchesPolicy(cfg), "retry respects exit policy");
        var available = true;
        TaskCompletionSource<GatewayHealth>? pending = null;
        using var gateway = new IndependentGateway(endpoint, _ => true, 0, _ =>
            pending?.Task ?? Task.FromResult(Volatile.Read(ref available) ? allowed : new GatewayHealth(false, "offline")));
        using (var unverified = new TcpClient())
        {
            await unverified.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            Check(await unverified.GetStream().ReadAsync(new byte[1], token) == 0, "reject before first exit verification");
        }
        await gateway.ProbeAsync();
        var before = gateway.Snapshot();
        using var browser = new TcpClient();
        await browser.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var front = browser.GetStream();
        async Task<byte[]> Read(Stream stream, int length)
        {
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }
        byte[] hello = [5, 1, 0], ok = [5, 0];
        var detect = ClashInspector.FirstSocksAsync([0, 37429, endpoint.Port], token);
        using (var greeting = await upstream.AcceptTcpClientAsync(token))
        {
            Check((await Read(greeting.GetStream(), 3)).SequenceEqual(hello), "detection uses SOCKS5 greeting");
            await greeting.GetStream().WriteAsync(ok, token);
        }
        Check((await detect)?.Port == endpoint.Port, "detect valid candidate");
        var reject = ClashInspector.FirstSocksAsync([endpoint.Port], token);
        using (var auth = await upstream.AcceptTcpClientAsync(token))
        {
            await Read(auth.GetStream(), 3);
            await auth.GetStream().WriteAsync(new byte[] { 5, 2 }, token);
        }
        Check(await reject == null, "authentication-only proxy not selected");
        var name = Encoding.ASCII.GetBytes("never-resolve.invalid");
        byte[] connect = [5, 1, 0, 3, (byte)name.Length, .. name, 1, 187];
        byte[] connected = [5, 0, 0, 1, 127, 0, 0, 1, 17, 10];
        await front.WriteAsync(hello, token);
        Check((await Read(front, 2)).SequenceEqual(ok), "local greeting");
        await front.WriteAsync(connect, token);
        using var server = await upstream.AcceptTcpClientAsync(token);
        var back = server.GetStream();
        Check((await Read(back, 3)).SequenceEqual(hello), "upstream greeting");
        await back.WriteAsync(ok, token);
        Check((await Read(back, connect.Length)).SequenceEqual(connect), "upstream receives original unresolved domain");
        await back.WriteAsync(connected, token);
        Check((await Read(front, 10)).SequenceEqual(connected), "SOCKS response");
        for (var i = 0; i < 3; i++)
        {
            await front.WriteAsync("ping"u8.ToArray(), token);
            Check(Encoding.ASCII.GetString(await Read(back, 4)) == "ping", "long-lived upload");
            await back.WriteAsync("hello"u8.ToArray(), token);
            Check(Encoding.ASCII.GetString(await Read(front, 5)) == "hello", "long-lived download");
        }
        while (gateway.Snapshot().Download != 15) await Task.Delay(5, token);
        var sample = gateway.Snapshot();
        await VerifyProbeAsync(Check, sample, token);
        var report = new ClaudeDamnReport(DateTimeOffset.UtcNow, [], network with
        {
            IndependentGateway = sample.Health,
            TcpEndpoints = [network.TcpEndpoints![0] with { LocalPort = sample.ClientPorts!.Single() }]
        }, [new ProcessInfo(10, 0, "Claude", "Claude.exe", "sid")]);
        Check(FlowView.Compose(cfg, report, sample, before, false).PathCheck == "已核对 Claude 连接" &&
            FlowView.Compose(cfg, report, sample with { ClientPorts = [] }, before, false).PathCheck != "已核对 Claude 连接",
            "self-check needs a live matching port");
        foreach (var invalid in new[]
        {
            report with { ProtectedProcesses = [] },
            report with { Network = report.Network with { WfpPolicyState = "off" } },
            report with { Network = report.Network with { IndependentGateway = sample.Health! with { Country = "FR" } } },
            report with { Network = report.Network with { TcpEndpoints = [report.Network.TcpEndpoints![0] with { RemotePort = 12345 }] } },
            report with { Network = report.Network with { Observations = new Dictionary<string, CollectionObservation>
                { [ClaudeDamnCheckIds.ActiveConnections] = new(true, sample.At.AddSeconds(-46)) } } }
        })
            Check(FlowView.Compose(cfg, invalid, sample, before, false).PathCheck != "已核对 Claude 连接", "reject mismatched process evidence");
        Check(FlowView.Compose(cfg, report, sample with { Health = null }, before, false) is
            { State: "助手需更新", PathCheck: "未核验", Ingress.Pulse: null }, "legacy helper is not verified");
        Check(sample is { Active: 1, Attempts: 1, Connected: 1, Upload: 12, Download: 15, Errors: 0 },
            "real counts exclude handshake");
        Check(!JsonSerializer.Serialize(sample).Contains("never-resolve") && !JsonSerializer.Serialize(sample).Contains("hello"),
            "no destination or content captured");
        var view = FlowView.Compose(cfg, null, sample, before with { At = sample.At.AddSeconds(-1) }, false);
        Check(view.Ingress.Pulse is { Send: true, Receive: true } && view.State == "传输中" &&
            view.Ingress.Up.Contains("12 B/s") && view.Ingress.Down.Contains("15 B/s"), "both animation lanes");
        var next = sample with { At = sample.At.AddSeconds(1), Upload = 24, Download = 30 };
        var continued = FlowView.Compose(cfg, null, next, sample, false);
        Check(continued.Ingress.Pulse is { Send: true, Receive: true } && continued.Ingress.Pulse != view.Ingress.Pulse &&
            continued.Egress.Pulse == continued.Ingress.Pulse, "consecutive samples refresh both links");
        Check(FlowView.Compose(cfg, null, next with { Upload = sample.Upload }, sample, false).Ingress.Pulse is { Send: false, Receive: true } &&
            FlowView.Compose(cfg, null, next with { Download = sample.Download }, sample, false).Ingress.Pulse is { Send: true, Receive: false } &&
            FlowView.Compose(cfg, null, next, sample, true).Ingress.Pulse == null, "single direction and blocked flow");
        Check(FlowView.Compose(cfg, null, sample, sample, false).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, sample, before with { Session = Guid.NewGuid() }, false).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, null, sample, false).Metrics[0].Value == "—", "idle, reset and missing sample");
        using var rejected = new IndependentGateway(endpoint, _ => false, 0, _ => Task.FromResult(allowed));
        await rejected.ProbeAsync();
        using var stranger = new TcpClient();
        await stranger.ConnectAsync(IPAddress.Loopback, rejected.Port, token);
        try { Check(await stranger.GetStream().ReadAsync(new byte[1], token) == 0, "foreign caller rejected"); }
        catch (IOException) { }
        Check(!upstream.Pending() && rejected.Snapshot().Attempts == 0, "no foreign traffic or counters");
        using (var deniedTarget = new TcpClient())
        {
            await deniedTarget.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            var request = deniedTarget.GetStream();
            await request.WriteAsync(hello, token);
            await Read(request, 2);
            await request.WriteAsync(connect, token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            var response = peer.GetStream();
            await Read(response, 3);
            await response.WriteAsync(ok, token);
            await Read(response, connect.Length);
            await response.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
            Check((await Read(request, 10))[1] == 5, "target refused");
            await request.ReadAsync(new byte[1], token);
            Check(gateway.Snapshot() is { Health.Ready: true, Active: 1, Errors: 1 }, "target refusal keeps other connections");
        }
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlierProbe = gateway.ProbeAsync();
        upstream.Stop();
        using var offline = new TcpClient();
        await offline.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var stream = offline.GetStream();
        await stream.WriteAsync(hello, token);
        await Read(stream, 2);
        await stream.WriteAsync(connect, token);
        Check(await stream.ReadAsync(new byte[1], token) == 0 &&
            gateway.Snapshot() is { Errors: 2, Health.Ready: false, Active: 0 }, "connection failure pauses before next heartbeat");
        pending.SetResult(allowed);
        pending = null;
        Check(!(await earlierProbe.WaitAsync(token)).Ready, "late successful probe cannot re-enable a failed session");
        Volatile.Write(ref available, false);
        gateway.StartMonitoring(TimeSpan.FromMilliseconds(100));
        while (gateway.Snapshot().Health?.Ready != false) await Task.Delay(10, token);
        Check(await back.ReadAsync(new byte[1], token) == 0 && gateway.Snapshot().Session != sample.Session,
            "outage cancels existing streams and invalidates cached exit");
        using var denied = new TcpClient();
        await denied.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        Check(await denied.GetStream().ReadAsync(new byte[1], token) == 0, "no forwarding before recovery");
        // Starting a port-zero listener again would choose a different upstream.
        using var restarted = new TcpListener(IPAddress.Loopback, endpoint.Port);
        restarted.Start();
        Volatile.Write(ref available, true);
        while (gateway.Snapshot().Health?.Ready != true) await Task.Delay(10, token);
        Check(gateway.Snapshot().Reconnects == 1, "automatic recovery");
        using var resumed = new TcpClient();
        await resumed.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var client = resumed.GetStream();
        await client.WriteAsync(hello, token);
        await Read(client, 2);
        await client.WriteAsync(connect, token);
        using var recovered = await restarted.AcceptTcpClientAsync(token);
        var remote = recovered.GetStream();
        await Read(remote, 3);
        await remote.WriteAsync(ok, token);
        await Read(remote, connect.Length);
        await remote.WriteAsync(connected, token);
        await Read(client, 10);
        await client.WriteAsync("ping"u8.ToArray(), token);
        Check(Encoding.ASCII.GetString(await Read(remote, 4)) == "ping", "new connection forwards after retry");
        gateway.Dispose();
        Check(await remote.ReadAsync(new byte[1], token) == 0 && !gateway.Online, "shutdown closes established streams");
    }
}
