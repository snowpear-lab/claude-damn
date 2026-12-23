using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Shell;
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

    private static async Task VerifyTelemetryAsync(Action<bool, string> check, ClaudeDamnConfig config)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var endpoint = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        var healthy = true;
        var cli = false;
        using var gateway = new IndependentGateway(endpoint, _ => cli ? IndependentGateway.ClientKind.Cli : IndependentGateway.ClientKind.Claude, 0, _ =>
            Task.FromResult(new GatewayHealth(healthy, "test", "1.1.1.1", "US"))) { ReadExitPolicy = () => config };
        var first = await gateway.ProbeAsync();
        const string ingest = LiveRouteAudit.DesktopIngest;
        async Task<TcpClient> Connect(string host)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\n\r\n"), token);
            return client;
        }
        async Task<TcpClient> Accept(string host, TcpClient client)
        {
            var peer = await upstream.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await stream.ReadExactlyAsync(new byte[3], token);
            await stream.WriteAsync(new byte[] { 5, 0 }, token);
            await stream.ReadExactlyAsync(new byte[host.Length + 7], token);
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 1 }, token);
            await client.GetStream().ReadExactlyAsync(new byte["HTTP/1.1 200 Connection Established\r\n\r\n".Length], token);
            return peer;
        }
        using var old = await Connect(ingest);
        using var oldPeer = await Accept(ingest, old);
        cli = true;
        using var analytics = await Connect("api.segment.io");
        using var analyticsPeer = await Accept("api.segment.io", analytics);
        check(gateway.Snapshot().Health?.Telemetry == new GatewayTelemetry(false, 1, 1, 1, 0) { BlockAnalytics = false, Services = new(0, 1, 0), CliActive = 1 }, "关闭时仍审计上报和分析服务");
        config = ClaudeDamnConfigStore.SanitizeAndValidate(config with { BlockDesktopTelemetry = true }, true);
        check(await ClashInspector.PlanTelemetryChangeAsync(config, token) is { CanSave: true, RepairVerge: false },
            "独立网关不修改 Clash");
        check((await gateway.ProbeAsync()).Telemetry?.Matches(config) == true,
            "启用时首次复检不能把已撤销的上报连接误报为泄漏");
        check(await old.GetStream().ReadAsync(new byte[1], token) == 0,
            "开启时断开现有上报连接");
        cli = false;
        using var http = await Connect(ingest.ToUpperInvariant() + ".");
        var status = new byte[12];
        await http.GetStream().ReadExactlyAsync(status, token);
        check(Encoding.ASCII.GetString(status) == "HTTP/1.1 403", "HTTP 拒绝大小写和末尾点变体");
        using var socks = new TcpClient();
        await socks.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var front = socks.GetStream();
        await front.WriteAsync(new byte[] { 5, 1, 0 }, token);
        await front.ReadExactlyAsync(new byte[2], token);
        byte[] request = [5, 1, 0, 3, (byte)ingest.Length, .. Encoding.ASCII.GetBytes(ingest), 0, 80];
        await front.WriteAsync(request, token);
        var reply = new byte[10];
        await front.ReadExactlyAsync(reply, token);
        check(reply is [5, 2, ..] && !upstream.Pending(), "SOCKS5 和 HTTP 都在上游握手前拒绝");
        using var other = await Connect("other.sentry.io");
        using var otherPeer = await Accept("other.sentry.io", other);
        var flow = gateway.Snapshot();
        check(flow.Session == first.Session && flow.Errors == 0 && flow.Health?.Telemetry == new GatewayTelemetry(true, 1, 0, 1, 2)
            { BlockAnalytics = false, Services = new(0, 1, 0), CliActive = 1 }
            && !JsonSerializer.Serialize(flow with { TelemetryBlocks = null }).Contains("sentry.io"), "保留其他连接，不记录域名或误报网关异常");
        check(JsonSerializer.Deserialize<GatewayFlow>(JsonSerializer.Serialize(flow))!.TelemetryBlocks is
            [{ Service: TelemetryTarget.DesktopIngest, Host: ingest, Port: 80, Cli: false, Count: 1 }, { Host: ingest, Port: 443, Count: 1 }],
            "拦截明细只包含被拒绝的遥测域名，大小写和末尾点归为同一目标");
        check((await gateway.ProbeAsync()).Telemetry == flow.Health?.Telemetry, "完整复检与轻量采样计数一致");
        config = config with { BlockDesktopTelemetry = false, BlockGatewayAnalytics = true };
        check(gateway.RevalidateExit() && gateway.Snapshot().Health?.Telemetry?.Matches(config) == true,
            "切换分析策略后立即采样应反映已关闭的上游连接");
        check(await analytics.GetStream().ReadAsync(new byte[1], token) == 0,
            "独立切换分析策略后应撤销 CLI 旧连接");
        cli = true;
        foreach (var host in new[] { "api.segment.io", "api.datadoghq.com", "STATSIG.COM." })
        {
            using var rejected = await Connect(host);
            await rejected.GetStream().ReadExactlyAsync(status, token);
            check(Encoding.ASCII.GetString(status) == "HTTP/1.1 403" && !upstream.Pending(), "分析服务在上游握手前拒绝");
        }
        var current = gateway.Snapshot();
        var view = TelemetryView.Compose(config, null, current);
        check(current.Errors == 0 && current.Health?.Telemetry is
            { BlockAnalytics: true, Blocked: 5, CliBlocked: 3, AnalyticsBlocked: 3, Sentry: 1, Analytics: 0 } &&
            view.Status == "遥测拦截已核验" && view.Tone == Tone.Ok && !current.CliBlocked &&
            view.Note.Contains("CLI 活跃 0 · 拦截 3") && view.Blocked?.Total == "5",
            "独立核验分析策略、分端统计和累计拦截");
        check(view.Blocked is { Rows: [{ Client: "CLI", Service: "Statsig", Target: "statsig.com:443", Count: "1 次" },
                { Service: "Datadog", Target: "api.datadoghq.com:443" }, { Service: "Segment", Target: "api.segment.io:443" },
                { Client: "Desktop", Service: "Sentry", Purpose: "崩溃和错误上报", Target: ingest + ":80" }, { Target: ingest + ":443" }] } shown &&
            !shown.Summary.Contains("另有"), "拦截详情按最近时间列出客户端、服务、域名和次数");
        var repeated = current with { TelemetryBlocks = [current.TelemetryBlocks![0] with { Count = 3, First = current.At.AddDays(-1) }] };
        check(TelemetryView.Compose(config, null, repeated).Blocked is { Rows: [{ Count: "3 次" } again] } partial &&
            again.Time.StartsWith($"首次 {current.At.AddDays(-1).ToLocalTime():MM-dd HH:mm} · 最近 ") && partial.Summary.Contains("另有 2 次"),
            "合并重复请求，跨天显示日期，并说明未列出的次数");
        check(TelemetryView.Compose(config, null, current with { TelemetryBlocks = null }).Blocked is
                { Total: "5", Rows.Length: 0 } legacy && legacy.Summary.Contains("更新并重启管理员助手") &&
            TelemetryView.Compose(config with { IndependentGatewayEnabled = false }, null, null) is { HasBlocked: false, Metrics.Length: 5 },
            "旧助手只有总次数时提示更新，普通模式不显示拦截详情");
        check(TelemetryView.Compose(config, null, current with { Session = Guid.NewGuid() }) is
                { Blocked: { Total: "—", Rows.Length: 0 } } changed && changed.Metrics.All(m => m.Value == "—") &&
            TelemetryView.Compose(config, null, null).Status == "未核验", "换会话与无样本不能显示旧计数");
        check(LiveRouteAudit.ForGateway(config, current.Health! with { Telemetry = new(false, 0, 0, 0, 0) }, current.At).MustBlock,
            "仅支持 Sentry 的旧助手不能通过分析服务阻断核验");
        var logger = new ClaudeDamnLogger(Path.GetTempFileName());
        try
        {
            var audit = LiveRouteAudit.ForGateway(config, current.Health, current.At);
            logger.LogRouteAudit(audit, enabled: true);
            logger.LogRouteAudit(audit with { GatewaySample = audit.GatewaySample! with { Blocked = long.MaxValue } }, enabled: true);
            var lines = logger.ReadSanitizedTail();
            check(lines.Count == 2 && lines[0].Contains("gateway-telemetry-blocked=5 ") &&
                lines[1].Contains($"gateway-telemetry-blocked={long.MaxValue} ") && lines.All(l => !l.Contains("sentry.io")),
                "网关审计日志应保留长整型计数，不写入域名");
        }
        finally { File.Delete(logger.LogPath); }
        for (var i = 0; i < IndependentGateway.MaxTelemetryBlocks; i++)
        {
            using var rejected = await Connect($"n{i}.segment.io");
            await rejected.GetStream().ReadExactlyAsync(status, token);
        }
        var crowded = gateway.Snapshot();
        check(crowded.TelemetryBlocks!.Count == IndependentGateway.MaxTelemetryBlocks &&
            TelemetryView.Compose(config, null, crowded).Blocked!.Summary.Contains("另有 5 次"), "域名过多时限制明细数量，总次数仍完整");
        using var lookalike = await Connect("api.segment.io.invalid");
        using var lookalikePeer = await Accept("api.segment.io.invalid", lookalike);
        using var reopened = await Connect(ingest);
        using var reopenedPeer = await Accept(ingest, reopened);
        check(gateway.Snapshot().Health?.Telemetry is { Enabled: false, DesktopIngest: 1 }, "关闭后允许新上报连接");
        healthy = false;
        await gateway.ProbeAsync();
        healthy = true;
        check((await gateway.ProbeAsync()).Telemetry == new GatewayTelemetry(false, 0, 0, 0, 0) { BlockAnalytics = true, Services = new(0, 0, 0) } &&
            gateway.Snapshot().TelemetryBlocks is { Count: 0 }, "新会话清除历史计数和拦截明细");
        var idle = gateway.Snapshot();
        var auditOnly = idle with { Health = idle.Health! with { Telemetry = idle.Health.Telemetry! with { BlockAnalytics = false } } };
        check(TelemetryView.Compose(config, null, idle).Blocked is { Total: "0", Rows.Length: 0 } none && none.Summary.Contains("还没有拦截") &&
            TelemetryView.Compose(config with { BlockGatewayAnalytics = false }, null, auditOnly).Blocked is { Total: "0" } audited &&
            audited.Summary.Contains("只审计"), "没有拦截和只审计时给出不同说明");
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
        check(failed.Detail.Contains("免认证"), "上游拒绝免认证握手时，心跳应保留明确的失败原因");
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
              monitor.ProtectionStatus(id).Text == "网关已限制 UDP" && monitor.UdpCount == 1,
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

    private static void VerifyConnectionNotices(Action<bool, string> check, ClaudeDamnConfig config, GatewayFlow sample)
    {
        var interrupted = JsonSerializer.Deserialize<GatewayEvent>(JsonSerializer.Serialize(new
        {
            At = sample.At.AddSeconds(-17), Id = 13, Stage = "传输中断", Target = "域名 · TCP 443", Milliseconds = (int?)null
        }))!;
        var flow = sample with { Active = 8, Errors = 4, Events = [interrupted] };
        FlowView View(GatewayFlow current) => FlowView.Compose(config, null, current, null);
        var recovered = View(flow with { Events = [], LastFailure = null, Reconnects = 1 });
        check(recovered.Hint.Contains("当前没有可用的异常明细") && !recovered.ShowNotice,
            "重连后只保留累计异常次数时应说明明细缺失，不推断故障原因");
        var live = View(flow);
        check(live is { State: "已连接", Tone: Tone.Ok, NoticeTone: Tone.Warn, ShowNotice: true } &&
            live.Note.Contains("#13") && live.Note.Contains("传输中断") && live.Note.Contains("未记录") &&
            live.Note.Contains("8 条") && live.Note.Contains("未触发全局阻断"), "旧助手的单条中断须说明范围，不误报网关故障");
        var active = FlowView.Compose(config, null, flow with { Upload = flow.Upload + 10, At = flow.At.AddSeconds(1) }, flow);
        check(active.State == "传输中" && active.Tone == Tone.Ok && active.ShowNotice, "单条中断不能覆盖其他连接的实时传输");
        var idle = View(flow with { Active = 0 });
        check(idle.Tone == Tone.Warn && idle.Note.Contains("当前无活跃连接"), "无其他连接时只提示单条失败");
        var later = View(flow with { At = flow.At.AddSeconds(13) });
        check(!later.ShowNotice && later.State == "已连接" && later.History.Single().HasReason,
            "旧事件不能持续告警，详情应保留原因");
        var future = View(flow with { Events = [interrupted with { At = flow.At.AddSeconds(1) }] });
        check(!future.ShowNotice, "时钟回拨时不能用未来的事件告警");
        var superseded = View(flow with { Events = [new(flow.At, 14, "已连接", "TCP", 12), interrupted] });
        check(superseded.State == "已连接" && superseded.ShowNotice && superseded.Note.Contains("#13"),
            "同一轮出现新连接时仍应说明此前中断的原因");
        var lost = View(flow with { Health = flow.Health! with { Ready = false, Detail = "上游失联" } });
        check(lost.Tone == Tone.Error && lost.Note.Contains("上游失联") && !lost.Note.Contains("#13"),
            "上游中断优先于历史连接告警");
        var stale = View(flow with { At = flow.At.AddSeconds(46) });
        check(stale.ShowNotice && stale.State == "等待复核" && !stale.Note.Contains("网关在线"), "过期出口不能显示网关在线");
        var trip = new BlockNotice("WFP 核验失败", sample.At);
        var blocked = FlowView.Compose(config, null, flow, null, trip);
        check(blocked.State == "已阻断" && blocked.Note.Contains(trip.Summary) && !blocked.Note.Contains("未触发"),
            "全局锁定应显示真实阻断原因");
        var unconfirmed = FlowView.Compose(config, null, flow, null, trip with { Unconfirmed = true });
        check(unconfirmed.State == "阻断未确认" && unconfirmed.PathCheck.Contains("阻断未确认") &&
            unconfirmed.Note.Contains(trip.Summary) && !unconfirmed.Note.Contains("未触发"),
            "防火墙未确认阻断时，标题、提示与详情不能声称已阻断或未触发");
        var reset = new IOException("sensitive.invalid", new SocketException((int)SocketError.ConnectionReset));
        var reason = IndependentGateway.ConnectionError(reset, "上游端");
        check(reason.Contains("上游端") && reason.Contains("重置") && !reason.Contains("sensitive"),
            "保留断开侧与网络错误类别，不传播原始异常");
    }

    private static async Task VerifyRelayFailuresAsync(Action<bool, string> check, ClaudeDamnConfig config)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var profile = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        var asCli = false;
        using var gateway = new IndependentGateway(profile, _ => Volatile.Read(ref asCli)
            ? IndependentGateway.ClientKind.Cli : IndependentGateway.ClientKind.Claude, 0,
            _ => Task.FromResult(new GatewayHealth(true, "ok", "1.1.1.1", "US")));
        var initial = await gateway.ProbeAsync();
        async Task<TcpClient> OpenAsync(TcpClient local, byte method = 0)
        {
            await local.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            var front = local.GetStream();
            await front.WriteAsync(new byte[] { 5, 1, 0 }, token);
            await front.ReadExactlyAsync(new byte[2], token);
            byte[] connect = [5, 1, 0, 1, 203, 0, 113, 8, 1, 187];
            await front.WriteAsync(connect, token);
            var peer = await upstream.AcceptTcpClientAsync(token);
            var back = peer.GetStream();
            await back.ReadExactlyAsync(new byte[3], token);
            await back.WriteAsync(new byte[] { 5, method }, token);
            if (method != 0) return peer;
            await back.ReadExactlyAsync(new byte[connect.Length], token);
            await back.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
            await front.ReadExactlyAsync(new byte[10], token);
            await front.WriteAsync("test"u8.ToArray(), token);
            await back.ReadExactlyAsync(new byte[4], token);
            return peer;
        }
        using var healthy = new TcpClient();
        using var healthyServer = await OpenAsync(healthy);
        foreach (var localReset in new[] { false, true })
        {
            using var local = new TcpClient();
            using var peer = await OpenAsync(local);
            var reset = localReset ? local : peer;
            var opposite = (localReset ? peer : local).GetStream();
            // TcpClient.Dispose can send a graceful FIN via NetworkStream first.
            reset.Client.Close(0);
            await opposite.ReadAsync(new byte[1], token);
            var flow = gateway.Snapshot();
            var side = localReset ? "Claude 端" : "上游端";
            check(flow is { Active: 1, Health.Ready: true } && flow.Session == initial.Session &&
                flow.Events[0] is { Stage: "传输中断" } failure && failure.Reason.Contains(side) &&
                failure.Reason.Contains("重置") && !JsonSerializer.Serialize(flow).Contains("203.0.113.8"),
                $"{side}重置应记录脱敏原因，保留原会话及其他连接");
        }
        await healthyServer.GetStream().WriteAsync("ok"u8.ToArray(), token);
        var reply = new byte[2];
        await healthy.GetStream().ReadExactlyAsync(reply, token);
        check(reply.AsSpan().SequenceEqual("ok"u8), "单条连接重置后，其他连接仍可实际传输");
        // A burst of successful short connections can replace all eight events between polls.
        for (var i = 0; i < 3; i++)
        {
            using var local = new TcpClient();
            using var peer = await OpenAsync(local);
            peer.Client.Shutdown(SocketShutdown.Send);
            await local.GetStream().ReadAsync(new byte[1], token);
        }
        var busy = JsonSerializer.Deserialize<GatewayFlow>(JsonSerializer.Serialize(gateway.Snapshot()))!;
        var notice = FlowView.Compose(config, null, busy, null);
        check(busy.Errors == 2 && busy.Events.All(e => e.Stage != "传输中断") &&
            notice.ShowNotice && notice.Note.Contains("#3") && notice.Note.Contains("Claude 端"),
            "短连接挤出最近 8 条事件时，轮询仍可读到最近一次中断原因");
        var history = FlowView.Compose(config, null, busy with { At = busy.At.AddSeconds(30) }, null);
        check(!history.ShowNotice && history.Note.Contains("上次异常") && history.Note.Contains("#3"),
            "提示到期后，已移出最近 8 条记录的异常仍可在展开详情中查看");
        using (var ipv6 = new TcpClient())
        {
            await ipv6.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            var stream = ipv6.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
            await stream.ReadExactlyAsync(reply, token);
            await stream.WriteAsync(new byte[] { 5, 1, 0, 4 }, token);
            var refused = new byte[10];
            await stream.ReadExactlyAsync(refused, token);
            await stream.ReadAsync(new byte[1], token);
            var policy = FlowView.Compose(config, null, gateway.Snapshot(), null);
            check(refused[1] == 7 && !upstream.Pending() && policy.State == "已连接" &&
                policy.Note.Contains("IPv6") && policy.Note.Contains("未触发全局阻断"),
                "未启用 IPv6 转发时只拒绝该请求，并标明具体策略");
        }
        // Keep the original Desktop stream alive while disconnecting, refusing and restoring CLI traffic.
        Volatile.Write(ref asCli, true);
        using (var cli = new TcpClient())
        using (var cliServer = await OpenAsync(cli))
        {
            var both = gateway.Snapshot();
            check(both.Active == 2 && both.CliPorts?.Single() == ((IPEndPoint)cli.Client.LocalEndPoint!).Port,
                "CLI 端口应独立标记");
            gateway.BlockCli(true);
            check(await cli.GetStream().ReadAsync(new byte[1], token) == 0 &&
                await cliServer.GetStream().ReadAsync(new byte[1], token) == 0, "阻断 CLI 应立即关闭两端的流");
            using var rejectedCli = new TcpClient();
            await rejectedCli.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
            check(await rejectedCli.GetStream().ReadAsync(new byte[1], token) == 0 && !upstream.Pending(),
                "阻断期间拒绝 CLI 重连");
            var onlyDesktop = gateway.Snapshot();
            check(onlyDesktop is { Active: 1, CliBlocked: true, CliPorts.Length: 0, Health.Ready: true } &&
                onlyDesktop.Session == initial.Session && onlyDesktop.Errors == both.Errors,
                "CLI 阻断不污染网关健康状态、异常计数或 Desktop 会话");
            await healthy.GetStream().WriteAsync("ok"u8.ToArray(), token);
            await healthyServer.GetStream().ReadExactlyAsync(reply, token);
            check(reply.AsSpan().SequenceEqual("ok"u8), "CLI 阻断期间 Desktop 长连接仍能传输");
            gateway.BlockCli(false);
            using var resumedCli = new TcpClient();
            using var resumedPeer = await OpenAsync(resumedCli);
            check(gateway.Snapshot() is { Active: 2, CliBlocked: false, CliPorts.Length: 1 }, "手动恢复后允许新的 CLI 连接");
        }
        Volatile.Write(ref asCli, false);
        using var denied = new TcpClient();
        using var auth = await OpenAsync(denied, 2);
        await denied.GetStream().ReadAsync(new byte[1], token);
        var down = gateway.Snapshot();
        check(down is { Health.Ready: false, Active: 0 } && down.Health.Detail.Contains("免认证") &&
            down.Events[0].Reason.Contains("免认证"), "上游拒绝握手应暂停网关，并在详情和提示中说明原因");
        await gateway.ProbeAsync();
        check(!FlowView.Compose(config, null, gateway.Snapshot(), null).ShowNotice,
            "新会话不应显示上个会话的失败提示");
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("Independent: " + message); }
        await ProtectionCoordinatorTests.OnDispatcherAsync(() => VerifySetupAsync(Check));
        await VerifyHeartbeatAsync(Check);
        await GatewayLatencyTests.RunAsync(Check);
        await GatewayRouteTests.RunAsync(Check);
        var cfg = new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true);
        await VerifyRelayFailuresAsync(Check, cfg);
        await VerifyTelemetryAsync(Check, cfg);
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

        var telemetryConfig = cfg with { BlockDesktopTelemetry = true };
        async Task<ClaudeDamnReport> Audit(GatewayTelemetry? value) =>
            await new ClaudeDamnCheckEngine(new Probe(network with
            {
                IndependentGateway = network.IndependentGateway! with { Telemetry = value }
            }), new FakeInspector(), new FakeClock()).RunAsync(telemetryConfig, false, default);
        foreach (var telemetrySample in new GatewayTelemetry?[] { null, new(false, 0, 0, 0, 0), new(true, 1, 1, 0, 0) })
            Check((await Audit(telemetrySample)).BlockingFailures.Any(c => c.Id == ClaudeDamnCheckIds.LiveRoutes),
                "已开启时旧助手、策略不一致或残留连接不能通过网关核验");
        var verified = await Audit(new(true, 2, 0, 1, 4));
        Check(verified.BlockingFailures.Count == 0 &&
            SettingsService.CurrentTelemetryAudit(verified)?.MatchesTelemetrySetting(true) == true &&
            SettingsService.DescribeTelemetryResult(new(true, false, ""), null, telemetryConfig, verified) is
                { Verified: true, Text: var detail } && detail.Contains("已拦截 4 次") && !detail.Contains("Clash"),
            "已核验的网关计数传递到设置页面");
        var stale = EvidenceFreshness.AfterSingleCheckFailure(verified, ClaudeDamnCheckIds.HelperService, 1000, true);
        Check(SettingsService.CurrentTelemetryAudit(stale) == null &&
            stale.BlockingFailures.Any(c => c.Id == ClaudeDamnCheckIds.LiveRoutes) &&
            !verified.Network.LiveRoutes!.MatchesTelemetryMode(telemetryConfig with { IndependentGatewayEnabled = false }),
            "助手复检失败或切换模式时不得沿用网关阻断结论");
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
        var trip = BlockNotice.Create([unexpected], null, null, new FakeClock().UtcNow);
        var reason = trip.Reason;
        Check(unexpected.Status == CheckStatus.Fail && unexpected.Evidence["unexpected"] == "nonzero" &&
            trip.Summary.Contains("2 条异常连接") && trip.Summary.Contains(ClaudeDamnConfig.IndependentPort.ToString()) &&
            trip.Summary.Contains("本机端口与入口不符 1 条") && trip.Summary.Contains("非回环地址 1 条") &&
            !reason.Contains("采集失败") && !reason.Contains("203.0.113.10") && !trip.Summary.Contains("PID") &&
            reason.Contains("TCP 7890") && reason.Contains("Claude.exe（PID 10）") &&
            FlowView.Compose(cfg, null, null, null, trip).Note.Contains(reason),
            "异常连接应分类汇总，在网关页逐条显示进程、端口和原因，隐藏外部地址");
        var otherTargets = network with { TcpEndpoints = [
            allowedEndpoint with { ProcessId = 404, RemoteAddress = "::1" },
            allowedEndpoint with { RemoteAddress = "127.0.0.2" },
            allowedEndpoint with { RemoteAddress = "", RemotePort = 0 },
            .. Enumerable.Repeat(allowedEndpoint with { RemoteAddress = "2001:db8::1", RemotePort = 443 }, 5)] };
        var other = (await Report(otherTargets)).BlockingFailures.Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections);
        Check(other.Detail.Contains("本机回环地址与入口不符 2 条") && other.Detail.Contains("PID 404 → ::1") &&
            other.Detail.Contains("目标端口未知，目标地址未知") && other.Detail.Contains("非回环地址 5 条") &&
            !other.Detail.Contains("2001:db8") && other.Detail.Contains("其余 2 条未展开") &&
            other.Evidence["unexpected_count"] == "8", "区分其他回环地址、地址未知和外部地址，限制明细行数");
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
        var restoredDiagnostics = await Report(network with
        {
            ExitTimezone = "America/New_York",
            ExitWindowsTimezone = "Eastern Standard Time",
            CurrentWindowsTimezone = "UTC",
            ClashRulesStatus = "fail",
            ClashRulesDetail = "diagnostic failure"
        });
        var restoredIds = new[]
        {
            ClaudeDamnCheckIds.IpConsistency, ClaudeDamnCheckIds.Timezone,
            ClaudeDamnCheckIds.Ipv6, ClaudeDamnCheckIds.WebRtc,
            ClaudeDamnCheckIds.ClashRules, ClaudeDamnCheckIds.ClientLanguage,
            ClaudeDamnCheckIds.Asn
        };
        Check(restoredIds.All(id => restoredDiagnostics.Checks.Any(check => check.Id == id)),
            "独立网关应恢复必要的诊断指标");
        Check(!restoredDiagnostics.BlockingFailures.Any(check => restoredIds.Contains(check.Id)),
            "独立网关诊断指标异常不得阻断网关安全门禁");
        Check(!await Gate(network with { IndependentGateway = null }) &&
              !await Gate(network with { WfpPolicyState = "off" }) &&
              !await Gate(network with { HelperAlive = false }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "127.0.0.1", 50002, "127.0.0.1", 7890)] }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "192.168.1.5", 50002, "1.1.1.1", 443)] }),
              "fail closed on missing gateway, policy, helper, foreign loopback or direct traffic");
        var args = ClaudeLauncher.CreateStartInfo(@"C:\Apps\Claude.exe", true).ArgumentList;
        var gitEnv = ClaudeLauncher.CreateStartInfo(@"C:\Apps\Claude.exe", true).Environment;
        var index = int.Parse(gitEnv["GIT_CONFIG_COUNT"]!) - 1;
        ClaudeLauncher.CreateStartInfo(@"C:\Apps\Claude.exe").Environment.TryGetValue("GIT_CONFIG_COUNT", out var directCount);
        Check(gitEnv[$"GIT_CONFIG_KEY_{index}"] == "http.proxy" &&
            gitEnv[$"GIT_CONFIG_VALUE_{index}"] == "http://127.0.0.1:37429" &&
            directCount == Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), "Git proxy scoped to independent launch");
        var desktop = new ProcessInfo(201, 0, "Claude", @"C:\Apps\Claude.exe", "sid");
        var git = new ProcessInfo(202, 201, "git", @"C:\Git\git.exe", "sid");
        var child = new ProcessInfo(203, 202, "git-remote-https", @"C:\Git\git-remote-https.exe", "sid");
        Check(ClaudeGit.HasClaudeAncestor(child, [desktop, git, child], [desktop.Path]) &&
            !ClaudeGit.HasClaudeAncestor(child, [git, child], [desktop.Path]) &&
            !ClaudeGit.HasClaudeAncestor(child, [desktop, git with { UserSid = "other" }, child], [desktop.Path]) &&
            !ClaudeGit.HasClaudeAncestor(child, [git with { ParentProcessId = 203 }, child], [desktop.Path]),
            "Git requires live same-user Desktop ancestry");
        var first = new TransportEndpoint(203, "TCP", "127.0.0.1", 51000, "127.0.0.1", 51001);
        var second = first with { LocalPort = 51001, RemotePort = 51000 };
        var external = first with { RemoteAddress = "203.0.113.7", RemotePort = 443 };
        IReadOnlyList<TransportEndpoint> Filter(params TransportEndpoint[] rows) =>
            WindowsEnvironmentProbe.WithoutInternalPairs(rows, [child], _ => (child.Path, child.UserSid));
        Check(Filter(first, second, external).SequenceEqual([external]) &&
            Filter(first, second with { ProcessId = 204 }).Count == 2 &&
            Filter(first).Count == 1 && Filter(first, first, second).Count == 3 &&
            WindowsEnvironmentProbe.WithoutInternalPairs([first, second], [], _ => ("", "")).Count == 2 &&
            WindowsEnvironmentProbe.WithoutInternalPairs([first, second], [child], _ => (child.Path, "other")).Count == 2 &&
            WindowsEnvironmentProbe.WithoutInternalPairs([first, second], [child], _ => ("other.exe", child.UserSid)).Count == 2,
            "只有两端都在进程树内、双向匹配且身份复核通过的回环连接才属于内部通信");
        var tool = child with { Name = "node.exe", Path = @"C:\tools\node.exe" };
        var ipv6 = new[] { first, second }.Select(t => t with { LocalAddress = "::1", RemoteAddress = "::1" }).ToArray();
        Check(WindowsEnvironmentProbe.WithoutInternalPairs(ipv6, [tool], _ => (tool.Path, tool.UserSid)).Count == 0 &&
            Filter(first with { LocalPort = ClaudeDamnConfig.IndependentPort },
                second with { RemotePort = ClaudeDamnConfig.IndependentPort }).Count == 2 &&
            Filter(first with { Protocol = "UDP" }, second with { Protocol = "UDP" }).Count == 2 &&
            Filter(first with { LocalAddress = "::1" }, second with { RemoteAddress = "::1" }).Count == 2,
            "识别同进程 IPv6 回环对，不排除网关端口、UDP 或地址不匹配的端点");
        var pairCheck = (await Report(network with { InternalSocketPairs = 2 })).Checks
            .Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections);
        var log = new ClaudeDamnLogger(Path.GetTempFileName());
        try
        {
            log.LogAction("trip-block", "blocked", 0, [unexpected]);
            log.LogAction("full-check", "ok", 0, [pairCheck]);
            var recorded = log.ReadSanitizedTail();
            Check(recorded.Count == 2 && recorded[0].Contains("tcp-unexpected=2 tcp-local=1 tcp-nonlocal=1") &&
                recorded[0].Contains($"tcp-source=Claude.exe>local:7890,Claude.exe>remote:{ClaudeDamnConfig.IndependentPort}") && !recorded[0].Contains("203.0.113.10") &&
                recorded[1].Contains("tcp-pairs=2") && pairCheck.Detail.Contains("内部回环通信 2 对"),
                "记录异常分类、程序名和目标端口，以及已核实的内部通信数量");
        }
        finally { File.Delete(log.LogPath); }
        Check(args.SequenceEqual(new[] { "--proxy-server=http://127.0.0.1:37429", "--disable-quic",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp" }),
            "独立网关应保留代理和 UDP 限制，不能传入导致 Claude 立即退出的域名覆盖参数");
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
        var policy = cfg with { ExitIpAllowlistEnabled = true, ExitIpAllowlist = ["1.1.1.1", "8.8.8.8"] };
        Check(allowed.MatchesPolicy(policy) && !(allowed with { Ip = "9.9.9.9" }).MatchesPolicy(policy) &&
            !allowed.MatchesPolicy(policy with { ExpectedExitIp = "8.8.8.8" }) &&
            !allowed.MatchesPolicy(policy with { ExpectedExitCountry = "FR" }), "白名单不可替代固定 IP 和国家检查");
        using (var locked = new IndependentGateway(endpoint, _ => true, 0,
                   _ => Task.FromResult(allowed with { CheckedAt = DateTimeOffset.UtcNow })) { ReadExitPolicy = () => policy })
        {
            var approved = await locked.ProbeAsync();
            Check(approved.Ready && approved.SupportsExitIpAllowlist, "白名单内的出口可以转发");
            using var connectedClient = new TcpClient();
            await connectedClient.ConnectAsync(IPAddress.Loopback, locked.Port, token);
            var gatedStream = connectedClient.GetStream();
            await gatedStream.WriteAsync(new byte[] { 5, 1, 0 }, token);
            await gatedStream.ReadExactlyAsync(new byte[2], token);
            policy = policy with { ExitIpAllowlist = ["8.8.8.8"] };
            locked.StartMonitoring(TimeSpan.FromMinutes(1));
            Check(await gatedStream.ReadAsync(new byte[1], token) == 0, "没有本机 Clash 控制器时也应在下次心跳前撤销旧连接");
            Check(locked.Snapshot().Session != approved.Session &&
                locked.Snapshot().Health is { Ready: false } rejectedHealth && rejectedHealth.Detail.Contains("白名单"),
                "名单移除当前出口时撤销会话");
            Check(!(await locked.ProbeAsync()).Ready, "重新探测不可放行名单外出口");
            policy = policy with { ExitIpAllowlistEnabled = false };
            Check((await locked.ProbeAsync()).Ready, "关闭白名单后通过重新探测恢复");
        }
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
        using (var gitBridge = new IndependentGateway(endpoint, _ => IndependentGateway.ClientKind.GitHttps, 0,
                   _ => Task.FromResult(allowed)))
        {
            await gitBridge.ProbeAsync();
            using var wrongPort = new TcpClient();
            await wrongPort.ConnectAsync(IPAddress.Loopback, gitBridge.Port, token);
            await wrongPort.GetStream().WriteAsync("CONNECT example.org:80 HTTP/1.1\r\n\r\n"u8.ToArray(), token);
            Check(Encoding.ASCII.GetString(await Read(wrongPort.GetStream(), 12)) == "HTTP/1.1 403" &&
                !upstream.Pending(), "Git tunnel restricted to 443");
        }
        using (var bridge = new IndependentGateway(endpoint, _ => true, 0, _ => Task.FromResult(allowed)))
        {
            await bridge.ProbeAsync();
            foreach (var (authority, status) in new[] { ("[::1]:443", 403), ("user@host:443", 400),
                         ("example.org:0", 400), ("example.org:65536", 400), ("example.org:443/path", 400) })
            {
                using var invalidClient = new TcpClient();
                await invalidClient.ConnectAsync(IPAddress.Loopback, bridge.Port, token);
                var rejectedStream = invalidClient.GetStream();
                await rejectedStream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n\r\n"), token);
                Check(Encoding.ASCII.GetString(await Read(rejectedStream, 12)) == $"HTTP/1.1 {status}" && !upstream.Pending(),
                    "reject disallowed HTTP target before upstream negotiation");
            }
            foreach (var success in new[] { true, false })
            {
                using var code = new TcpClient();
                await code.ConnectAsync(IPAddress.Loopback, bridge.Port, token);
                var codeStream = code.GetStream();
                await codeStream.WriteAsync("CONNECT never-resolve.invalid:443 HTTP/1.1\r\nHost: never-resolve.invalid:443\r\n\r\nping"u8.ToArray(), token);
                using var tunnel = await upstream.AcceptTcpClientAsync(token);
                var proxy = tunnel.GetStream();
                Check((await Read(proxy, 3)).SequenceEqual(hello), "HTTP bridge negotiates SOCKS5");
                await proxy.WriteAsync(ok, token);
                Check((await Read(proxy, connect.Length)).SequenceEqual(connect), "HTTP bridge forwards domain without resolving");
                var response = connected.ToArray();
                if (!success) response[1] = 5;
                await proxy.WriteAsync(response, token);
                var expected = success ? "HTTP/1.1 200 Connection Established\r\n\r\n" : "HTTP/1.1 502 Bad Gateway\r\n\r\n";
                Check(Encoding.ASCII.GetString(await Read(codeStream, expected.Length)) == expected, "CONNECT follows upstream result");
                if (!success) continue;
                Check(Encoding.ASCII.GetString(await Read(proxy, 4)) == "ping", "preserve early tunnel data");
                await proxy.WriteAsync("pong"u8.ToArray(), token);
                Check(Encoding.ASCII.GetString(await Read(codeStream, 4)) == "pong", "HTTP tunnel download");
            }
            Check(!JsonSerializer.Serialize(bridge.Snapshot()).Contains("never-resolve"), "HTTP target stays private");
        }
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
        VerifyConnectionNotices(Check, cfg, sample);
        await VerifyProbeAsync(Check, sample, token);
        var report = new ClaudeDamnReport(DateTimeOffset.UtcNow, [], network with
        {
            IndependentGateway = sample.Health,
            TcpEndpoints = [network.TcpEndpoints![0] with { LocalPort = sample.ClientPorts!.Single() }]
        }, [new ProcessInfo(10, 0, "Claude", "Claude.exe", "sid")]);
        Check(FlowView.Compose(cfg, report, sample, before).PathCheck == "已核对 Claude 连接" &&
            FlowView.Compose(cfg, report, sample with { ClientPorts = [] }, before).PathCheck != "已核对 Claude 连接",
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
            Check(FlowView.Compose(cfg, invalid, sample, before).PathCheck != "已核对 Claude 连接", "reject mismatched process evidence");
        Check(FlowView.Compose(cfg, report, sample with { Health = null }, before) is
            { State: "助手需更新", PathCheck: "未核验", Ingress.Pulse: null }, "legacy helper is not verified");
        Check(sample is { Active: 1, Attempts: 1, Connected: 1, Upload: 12, Download: 15, Errors: 0 },
            "real counts exclude handshake");
        Check(!JsonSerializer.Serialize(sample).Contains("never-resolve") && !JsonSerializer.Serialize(sample).Contains("hello"),
            "no destination or content captured");
        var view = FlowView.Compose(cfg, null, sample, before with { At = sample.At.AddSeconds(-1) });
        Check(view.Ingress.Pulse is { Send: true, Receive: true } && view.State == "传输中" &&
            view.Ingress.Up.Contains("12 B/s") && view.Ingress.Down.Contains("15 B/s"), "both animation lanes");
        var next = sample with { At = sample.At.AddSeconds(1), Upload = 24, Download = 30 };
        var dualConfig = cfg with { GatewayCliEnabled = true };
        var cliPort = sample.ClientPorts!.Single() + 1;
        var dualFlow = next with { ClientPorts = [.. sample.ClientPorts!, cliPort], CliPorts = [cliPort] };
        var dualReport = report with { Cli = report with
        {
            ProtectedProcesses = [new ProcessInfo(11, 0, "claude", "claude.exe", "sid")],
            Network = report.Network with { TcpEndpoints = [report.Network.TcpEndpoints![0] with { LocalPort = cliPort, ProcessId = 11 }] }
        }};
        var dualView = FlowView.Compose(dualConfig, dualReport, dualFlow, sample);
        Check(dualView.PathCheck == "Desktop · 已核对\nCLI · 已核对" && dualView.Client == "桌面 1 · CLI 1",
            "网关自检分别核对两端的进程与连接");
        Check(!FlowView.Compose(dualConfig, dualReport, dualFlow with { CliPorts = sample.ClientPorts }, sample).PathCheck.Contains("已核对")
            && !FlowView.Compose(dualConfig, dualReport, dualFlow with { CliPorts = null }, sample).PathCheck.Contains("已核对"),
            "端口分组相反或不可用时不能确认任何一端");
        var blockedSide = new BlockNotice("出口异常", sample.At);
        Check(FlowView.Compose(dualConfig, dualReport, dualFlow, sample, blockedSide) is
            { State: "Desktop 已阻断", PathCheck: "Desktop · 已阻断\nCLI · 已核对", Download: 15, Ingress.Dimmed: false } &&
            FlowView.Compose(dualConfig, dualReport, dualFlow with { CliBlocked = true }, sample) is
            { State: "CLI 已阻断", PathCheck: "Desktop · 已核对\nCLI · 已阻断", Upload: 12, Ingress.Dimmed: false } &&
            FlowView.Compose(dualConfig, dualReport, dualFlow, sample, blockedSide, blockedSide) is
            { AllBlocked: true, Upload: null, Ingress.Dimmed: true }, "单端阻断保留另一端的速率和网关自检");
        var continued = FlowView.Compose(cfg, null, next, sample);
        Check(continued.Ingress.Pulse is { Send: true, Receive: true } && continued.Ingress.Pulse != view.Ingress.Pulse &&
            continued.Egress.Pulse == continued.Ingress.Pulse, "consecutive samples refresh both links");
        Check(FlowView.Compose(cfg, null, next with { Upload = sample.Upload }, sample).Ingress.Pulse is { Send: false, Receive: true } &&
            FlowView.Compose(cfg, null, next with { Download = sample.Download }, sample).Ingress.Pulse is { Send: true, Receive: false } &&
            FlowView.Compose(cfg, null, next, sample, new BlockNotice("WFP", sample.At)).Ingress.Pulse == null, "single direction and blocked flow");
        Check(FlowView.Compose(cfg, null, sample, sample).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, sample, before with { Session = Guid.NewGuid() }).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, null, sample).Metrics[0].Value == "—", "idle, reset and missing sample");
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
            var refused = JsonSerializer.Deserialize<GatewayFlow>(JsonSerializer.Serialize(gateway.Snapshot()))!;
            var notice = FlowView.Compose(cfg, report, refused, null);
            Check(notice.State == "已连接" && notice.ShowNotice && notice.Note.Contains("目标拒绝连接") &&
                notice.History.First().Reason.Contains("目标拒绝连接") && !JsonSerializer.Serialize(refused).Contains("never-resolve"),
                "目标拒绝应通过助手传递脱敏原因，折叠和展开均可读");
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
