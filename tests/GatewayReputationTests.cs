using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using ClaudeDamn.App;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

internal static class GatewayReputationTests
{
    private sealed class IdleInspector : IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => [];
    }

    private sealed class Clock : IClaudeDamnClock
    {
        public DateTimeOffset UtcNow { get; set; } = new FakeClock().UtcNow;
    }

    internal static async Task RunAsync(ICollection<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add(message); }
        var folder = Directory.CreateTempSubdirectory("gateway-ip-");
        try
        {
            var config = ClaudeDamnConfig.CreateDefault() with { IndependentGatewayEnabled = true, WfpStrictEnabled = true };
            var clock = new Clock();
            var session = Guid.NewGuid();
            var address = "1.1.1.1";
            var upstream = "127.0.0.1:7897";
            var active = false;
            var risk = 12;
            var offline = false;
            var changeDuringRequest = false;
            var statusCalls = 0;
            Task<JsonElement> Reply(string command, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var health = new GatewayHealth(true, "ok", address, "US", session, 15, clock.UtcNow,
                    new(clock.UtcNow, 200)) { SupportsExitIpAllowlist = true };
                var flow = new GatewayFlow(session, clock.UtcNow, 0, 0, 0, 0, 0, 0, null, [], upstream, health);
                if (command == "gateway-status") statusCalls++;
                return Task.FromResult(command switch
                {
                    "gateway-probe" => JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, health }),
                    "gateway-flow" => JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayRouteGuard = true, flow }),
                    "gateway-status" => JsonSerializer.SerializeToElement(new { ok = true, mode = "claude-only",
                        online = true, wfpState = "active", flow }),
                    _ => throw new InvalidOperationException(command)
                });
            }
            using var direct = new MockHttpHandler(_ => throw new InvalidOperationException("Unexpected direct request"));
            using var directClient = new HttpClient(direct);
            using var handler = new MockHttpHandler(request =>
            {
                if (offline) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (changeDuringRequest) session = Guid.NewGuid();
                var ip = request.RequestUri!.Segments.Last();
                if (request.RequestUri.Host == "www.spamhaus.org")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                        "{\"cidr\":\"203.0.113.0/24\"}\n" + JsonSerializer.Serialize(new { type = "metadata", records = 1,
                            timestamp = clock.UtcNow.ToUnixTimeSeconds(), copyright = "test" })) };
                var body = request.RequestUri.Host switch
                {
                    "api.ipquery.io" => JsonSerializer.Serialize(new { ip, risk = new { risk_score = risk,
                        is_proxy = false, is_vpn = false, is_tor = false, is_datacenter = false } }),
                    "proxycheck.io" => JsonSerializer.Serialize(new Dictionary<string, object> {
                        ["status"] = "ok", [ip] = new { detections = new { risk, proxy = false, vpn = false, tor = false, hosting = false, compromised = false } }
                    }),
                    "iplocate.io" => JsonSerializer.Serialize(new { ip, privacy = new { is_proxy = false,
                        is_vpn = false, is_tor = false, is_hosting = false, is_abuser = false } }),
                    _ => throw new InvalidOperationException("Unexpected provider")
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            });
            var probe = new WindowsEnvironmentProbe(
                ipHistoryStore: new(folder.FullName),
                ipReputationService: new(directClient, Path.Combine(folder.FullName, "cache.json")),
                helperStatusProvider: (_, _, _) => Task.FromResult<HelperStatusSnapshot?>(
                    new(true, "", active ? "active" : "off", "", true, 0, "", active)),
                nativeNetwork: new DetectionEvidenceTests.SyntheticNativeApi { Empty = true }, clock: clock)
            {
                GatewayRequest = Reply,
                GatewayProbeClient = target =>
                {
                    Check(target == new GatewayUpstream("127.0.0.1", 7897), "必须使用当前会话的 SOCKS5 上游");
                    return new HttpClient(handler, disposeHandler: false);
                }
            };
            var engine = new ClaudeDamnCheckEngine(probe, new FakeInspector(), clock);
            active = true;
            var history = Path.Combine(folder.FullName, "claude-usage-ips.log");
            var usage = config with { IpReputation = null, DisabledOptionalChecks = [ClaudeDamnCheckIds.ClashRules] };
            var idle = await probe.CaptureNetworkAsync(usage, [], true, default);
            var retest = await probe.CaptureSingleCheckAsync(idle, ClaudeDamnCheckIds.IpConsistency, usage, [], default);
            Check(retest.IpDriftCount48h == 0 && !File.Exists(history), "空闲完整检查和手动复检不能写入历史");
            var idleReport = await new ClaudeDamnCheckEngine(new IndependentGatewayTests.Probe(retest), new IdleInspector(), clock)
                .RunAsync(usage, true, default);
            var idleView = new MonitorSnapshot(idleReport, usage);
            Check(idleView.UniqueIps is null && idleView.Rows.Any(row => row.Check.Id == ClaudeDamnCheckIds.IpConsistency &&
                row.Check.Status == CheckStatus.Skip && row.Reading.Contains("未运行")), "空闲时界面应说明未参与统计");
            var prelaunch = await engine.RunAsync(usage, false, default);
            Check(prelaunch.Network.IpDriftCount48h == 0 && !File.Exists(history), "不能把启动前的缓存出口计为实际使用");
            var running = await engine.RunAsync(usage, true, default);
            Check(running.Network.IpDriftCount48h == 1 && running.Network.PreviousExitIp == "", "首次运行从空历史开始");
            var beforeIdle = File.ReadAllText(history);
            address = "9.9.9.9";
            await probe.CaptureNetworkAsync(usage, [], true, default);
            Check(beforeIdle == File.ReadAllText(history), "空闲切换节点不能更新上次出口");
            address = "8.8.8.8";
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
            var resumed = await engine.RunSingleCheckAsync(running, ClaudeDamnCheckIds.IpConsistency, usage, default);
            Check(resumed.Network.PreviousExitIp == "1.1.1.1" && resumed.Network.IpDriftCount48h == 2,
                "复检只比较 Claude 运行时的出口");
            var repeated = await engine.RunAsync(usage, false, default);
            Check(repeated.Network.PreviousExitIp == "1.1.1.1", "轻量复用同一探测结果不能覆盖上一次出口");
            var locked = usage with { ExitIpAllowlistEnabled = true, ExitIpAllowlist = ["1.1.1.1", "8.8.8.8"] };
            address = "1.1.1.1";
            var trusted = await engine.RunAsync(locked, true, default);
            Check(trusted.Checks.Any(c => c.Id == ClaudeDamnCheckIds.IpConsistency && c.Status == CheckStatus.Ok) &&
                ProtectionPolicyEvaluator.GatewayEvidenceCurrent(locked, trusted.Network, clock.UtcNow),
                "白名单内切换仍记录实际出口数，不再提醒漂移");
            var legacy = trusted.Network with { IndependentGateway = trusted.Network.IndependentGateway! with { SupportsExitIpAllowlist = false } };
            Check(!ProtectionPolicyEvaluator.GatewayEvidenceCurrent(locked, legacy, clock.UtcNow),
                "白名单开启后，旧助手不能提供放行依据");
            address = "9.9.9.9";
            var refused = await engine.RunAsync(locked, true, default);
            Check(refused.BlockingFailures.Any(c => c.Id == ClaudeDamnCheckIds.EgressIp && c.Detail.Contains("白名单")) &&
                !File.ReadAllText(history).Contains(address), "拒绝的网关出口不能计入已使用的 IP");
            address = "1.1.1.1";
            active = false;
            Task<ClaudeDamnReport> Light() => engine.RunAsync(config, false, default);
            StatusIpQuality View(ClaudeDamnReport report) => new(new MonitorSnapshot(report, config), null);
            var first = await engine.RunAsync(config, true, default);
            Check(View(first).Score == null && handler.RequestCount == 0 && statusCalls == 0,
                "上游未就绪时禁止查询信誉或展示旧分");
            active = true;
            var connected = await Light();
            var view = View(connected);
            Check(view.Score == 80 && view.CapNotice.Contains("分项合计 86.4") && view.Caption.Contains("5/6") && view.Description.Contains("3/3") &&
                view.Rows[3].Score == 100 && new MonitorSnapshot(connected, config).IpQuality.Blacklist == "未命中" &&
                connected.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepBlacklist).Status == CheckStatus.Ok &&
                handler.RequestCount == 4 && statusCalls == 2, "恢复后的首次轻量检查必须查询并显示真实可计分项");
            var stamp = clock.UtcNow;
            clock.UtcNow = stamp.AddMinutes(59);
            var cached = await Light();
            Check(View(cached).CapNotice.Contains("分项合计 91.4") && View(cached).Rows.Last().Reading == "2 个出口" && handler.RequestCount == 4 && statusCalls == 2 &&
                cached.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore) is { IsCached: true } score &&
                score.ObservedAt == stamp, "两次轻量检查复用同一外部信誉采样，运行期间新的出口记录应独立计分");
            foreach (var id in new[] { ClaudeDamnCheckIds.IpRepProxy, ClaudeDamnCheckIds.EgressIp, ClaudeDamnCheckIds.WfpPolicy })
                Check(View(EvidenceFreshness.AfterSingleCheckFailure(cached, id, 20000, true)).Score == null,
                    $"{id} 复检超时后不能继续显示旧分");
            clock.UtcNow = stamp.AddHours(1);
            risk = 81;
            var expired = await Light();
            Check(View(expired).Score == 70.7 && handler.RequestCount == 8 &&
                expired.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore) is { Status: CheckStatus.Fail, Blocking: false } &&
                ProtectionPolicyEvaluator.EvaluateLaunchGate(expired, false, false).Allowed,
                "轻量检查应自动刷新到期缓存，风险结果不能改变独立网关的启动门禁");
            address = "8.8.8.8";
            offline = true;
            var failed = await Light();
            Check(View(failed).Score == null && View(failed).Description.Contains("429") && handler.RequestCount == 12 &&
                ProtectionPolicyEvaluator.EvaluateLaunchGate(failed, false, false).Allowed,
                "切换出口后查询失败必须显示原因，禁止套用其他地址的评分");
            clock.UtcNow = clock.UtcNow.AddSeconds(5);
            Check(View(await Light()).Score == null && handler.RequestCount == 12, "每五秒的轻量检查不得反复请求失败的数据源");
            offline = false;
            risk = 0;
            var retry = await engine.RunSingleCheckAsync(failed, ClaudeDamnCheckIds.IpRepScore, config, default);
            Check(View(retry).CapNotice.Contains("分项合计 95") && handler.RequestCount == 16, "手动复检应立即重试失败的查询，零风险分有效");
            address = "9.9.9.9";
            changeDuringRequest = true;
            var changed = await Light();
            Check(View(changed).Score == null && handler.RequestCount == 20 &&
                !ProtectionPolicyEvaluator.EvaluateLaunchGate(changed, false, false).Allowed,
                "查询期间切换网关会话必须丢弃本轮评分和启动证据");
            var disabled = config with { DisabledOptionalChecks = ClaudeDamnCheckIds.IpReputationIds };
            Check(View(await engine.RunAsync(disabled, true, default)).Score == null && handler.RequestCount == 20,
                "停用全部信誉检查后不得继续请求");
            foreach (var invalid in new[] { "127.0.0.1:37429", "8.8.8.8:7897", "host:7897" })
            {
                upstream = invalid;
                Check(View(await engine.RunAsync(config, true, default)).Score == null, "非法上游不得参与评分");
            }
            Check(direct.RequestCount == 0 && handler.RequestCount == 20, "独立网关失败时不得回退到系统网络");
            changeDuringRequest = false;
            upstream = "127.0.0.1:7897";
            risk = 60;
            clock.UtcNow = clock.UtcNow.AddSeconds(5);
            var reconnected = await engine.RunAsync(config, true, default);
            Check(View(reconnected).Score == 72 && handler.RequestCount == 24,
                "会话切换期间的读数不能落盘，再次连回同一 IP 必须重新查询");
            active = false;
            Check(View(await Light()).Score == null, "断线后应隐藏评分");
            active = true;
            clock.UtcNow = clock.UtcNow.AddSeconds(5);
            var restored = await Light();
            Check(View(restored).Score == 72 && handler.RequestCount == 24 &&
                restored.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore).IsCached,
                "复核成功的结果应在重新连回同一出口后复用，避免重复请求");
            risk = 40;
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
            var forced = await engine.RunSingleCheckAsync(restored, ClaudeDamnCheckIds.IpRepScore, config, default);
            Check(forced.Network.IpReputation?.Score == 40 && handler.RequestCount == 28 &&
                !forced.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore).IsCached, "实时刷新必须绕过内存和文件缓存");
            offline = true;
            var failedRefresh = await engine.RunAsync(config with { RefreshReputation = true }, true, default);
            Check(View(failedRefresh).Score == null && View(await Light()).Score == null && handler.RequestCount == 32,
                "刷新失败和接下来的定时检查不得回显旧分");
        }
        finally { folder.Delete(true); }
    }
}
