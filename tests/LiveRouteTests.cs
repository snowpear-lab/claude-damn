using System.IO;
using System.Text.Json;
using ClaudeDamn.Core;

internal static class LiveRouteTests
{
    internal static async Task Run(List<string> failures)
    {
        void Check(bool ok, string label)
        {
            if (!ok) failures.Add("线路与遥测：" + label);
        }
        var config = new ClaudeDamnConfig(WfpStrictEnabled: true, AllowOptionalFailures: true);
        var tcp = new TransportEndpoint(7, "TCP", "198.18.0.1", 51234, "198.18.0.2", 443);
        var group = JsonSerializer.SerializeToElement(new
        {
            node = new { type = "Shadowsocks" },
            group = new { type = "Selector", all = new[] { "node", "DIRECT" }, now = "node" },
            bypass = new { type = "Direct" }
        });
        var rule = new ClashRuleEntry("Match", "", "group");
        var reject = new ClashRuleEntry("Domain", LiveRouteAudit.DesktopIngest, "REJECT");
        object Flow(string chain, string host = LiveRouteAudit.DesktopIngest, string ip = "198.18.0.1",
            string remote = "", string protocol = "tcp") => new
        {
            metadata = new { network = protocol, sourceIP = ip, sourcePort = "51234", destinationPort = 443,
                destinationIP = remote, dnsMode = "fake-ip", host },
            chains = new[] { chain, "group" }
        };
        LiveRouteAudit Audit(object[] entries, ClaudeDamnConfig? cfg = null, ClashRuleEntry[]? rules = null,
            TransportEndpoint[]? endpoints = null) =>
            LiveRouteAudit.Analyze(cfg ?? config, endpoints ?? [tcp], "rule", JsonSerializer.SerializeToElement(entries),
                group, rules ?? [rule]);
        var good = Audit([Flow("node"), Flow("DIRECT", ip: "192.0.2.1")]);
        Check(good is { Proxied: 1, Direct: 0, Sentry: 1, DesktopIngestCount: 1, MustBlock: false }, "Fake-IP 与其他进程隔离");
        Check(Audit([Flow("DIRECT")]).MustBlock && Audit([Flow("bypass")]).MustBlock, "链中存在直连或直连别名");
        Check(Audit([], rules: [rule with { Proxy = "bypass" }]).MustBlock, "启动前直连");
        Check(Audit([Flow("missing")]).Unknown == 1, "未知节点不可算代理");
        Check(Audit([Flow("DIRECT", remote: "192.0.2.2")]).Unknown == 1, "目标不匹配");
        Check(Audit([Flow("DIRECT", protocol: "udp")]).Unknown == 1, "UDP 不可混入 TCP");
        Check(Audit([Flow("node"), Flow("DIRECT")]).Unknown == 1, "多条候选不能随意归属");
        Check(Audit([Flow("node")], endpoints: [tcp, tcp with { RemoteAddress = "198.18.0.3" }]).Unknown == 2,
            "复用端口要求唯一目的地");
        Check(Audit([Flow("node", host: "sentry.io.example.org")]).Sentry == 0, "后缀边界");
        Check(Audit([Flow("node", host: "api.segment.io")]).Analytics == 1, "分析服务");
        Check(Audit([Flow("node", "api.datadoghq.com")]).Services == new AnalyticsCounts(1, 0, 0) &&
            Audit([Flow("node", "segment.io")]).Services == new AnalyticsCounts(0, 1, 0) &&
            Audit([Flow("node", "api.statsig.com.")]).Services == new AnalyticsCounts(0, 0, 1) &&
            Audit([Flow("node", "statsig.com.invalid")]).Analytics == 0, "三类分析服务独立计数及后缀边界");
        var scoped = Audit([Flow("node", "CDN.Claude.Ai."), Flow("DIRECT", "other.claude.ai", ip: "192.0.2.1")]);
        Check(scoped.HttpsRoutes is { Count: 1 } && scoped.HttpsRoutes["cdn.claude.ai"] == ClientRoute.Proxy &&
            !JsonSerializer.Serialize(scoped).Contains("cdn.claude.ai"), "仅关联本进程的精确域名，不序列化线路表");
        Check(Audit([Flow("node", "unrelated.example")]).HttpsRoutes?.Count == 0 &&
            Audit([Flow("node"), Flow("DIRECT")]).HttpsRoutes?.Count == 0, "排除范围外和归属不明的连接");
        Check(Audit([Flow("missing", "stripe.com")]).HttpsRoutes?["stripe.com"] == ClientRoute.Unknown &&
            Audit([Flow("bypass", "claude.ai")]).HttpsRoutes?["claude.ai"] == ClientRoute.Direct,
            "不确定链和直连别名不得计为代理");
        var enabled = config with { BlockDesktopTelemetry = true };
        Check(good.TelemetryState.Contains("仅审计") &&
            Audit([], rules: [reject, rule]).TelemetryState.Contains("仍有置顶") &&
            Audit([], enabled).TelemetryState.Contains("未核验") &&
            Audit([], enabled, [reject, rule]).TelemetryState.Contains("已核验") &&
            Audit([Flow("node")], enabled, [reject, rule]).TelemetryState.Contains("仍有上报"),
            "区分开关、规则和残留上报连接");
        Check(Audit([], enabled).MustBlock && Audit([], enabled, [rule, reject]).MustBlock, "缺失或被遮蔽的拒绝规则");
        Check(Audit([], enabled, [reject, rule]) is { MustBlock: false, RejectVerified: true }, "首条精确规则生效");
        Check(Audit([Flow("node")], enabled, [reject, rule]).MustBlock, "旧遥测连接仍存活");
        Check(!LiveRouteAudit.RejectLoaded([reject with { Type = "DomainSuffix" }]), "不得混用广域阻断");
        var loaded = Audit([], enabled, [reject, rule]);
        var global = LiveRouteAudit.Analyze(enabled, [], "global", JsonSerializer.SerializeToElement(Array.Empty<object>()),
            group, [reject, rule]);
        Check(global.MustBlock && !global.RejectVerified && global.TelemetryState.Contains("全局模式") &&
            TelemetryChangePlan.Create(true, "Clash Verge", global) is { CanSave: true, RepairVerge: true, Global: true } &&
            TelemetryChangePlan.Create(false, "Clash Verge", global) is { CanSave: true, RepairVerge: true, Global: true } &&
            !TelemetryChangePlan.Create(true, "FlClash", global).CanSave,
            "全局模式支持 Verge 双向同步，未核验 DNS 前不放行");
        LiveRouteAudit Global(object[] flows, bool block = true, bool script = true, bool verified = true) =>
            LiveRouteAudit.Analyze(block ? enabled : config, [], "global", JsonSerializer.SerializeToElement(flows),
                JsonSerializer.SerializeToElement(new { GLOBAL = new { type = "Shadowsocks" } }),
                [reject, rule], verified, script);
        var clear = Global([]);
        Check(clear.MatchesTelemetrySetting(true) && !clear.MustBlock && !clear.RejectVerified &&
            clear.TelemetryState.Contains("DNS 已核验") && !(clear with { Collected = false }).MatchesTelemetrySetting(true),
            "全局 DNS 证据与 REJECT 独立");
        Check(!(clear with { ConnectVerified = false }).MatchesTelemetrySetting(true) &&
            (clear with { ConnectVerified = true }).TelemetryState.Contains("CONNECT 已核验"),
            "DNS 通过不能覆盖系统代理 CONNECT 失效");
        Check(Global([], verified: false).MustBlock && Global([Flow("node", ip: "127.0.0.1")]).MustBlock &&
            Global([Flow("node", remote: "192.0.2.1")]).GlobalProxyConflict &&
            !Global([Flow("node", remote: ClashInspector.TelemetryDiscard)]).MustBlock &&
            !Global([Flow("node", host: "other.sentry.io")]).MustBlock,
            "检查代理回环、未重定向连接和丢弃地址，不误判其他 Sentry 域名");
        Check(!Global([], false, true, false).MatchesTelemetrySetting(false) &&
            Global([], false, false, false).MatchesTelemetrySetting(false), "全局模式关闭后提示残留脚本");
        JsonElement Answer(int status, int type, string[] answer) => JsonSerializer.SerializeToElement(new
        {
            Status = status, Question = new[] { new { Qtype = type, Name = LiveRouteAudit.DesktopIngest + "." } }, Answer = answer
        });
        Check(ClashInspector.Refused(Answer(5, 1, []), 1) && ClashInspector.Refused(Answer(5, 28, []), 28) &&
            !ClashInspector.Refused(Answer(5, 1, []), 28) && !ClashInspector.Refused(Answer(0, 1, []), 1) &&
            !ClashInspector.Refused(Answer(5, 1, ["198.18.0.1"]), 1), "核验实际 DNS 拒绝码和问题类型");
        Check(!TelemetryChangePlan.Create(true, "Clash Verge", null).CanSave &&
            !TelemetryChangePlan.Create(true, "Clash Verge", loaded with { Collected = false }).CanSave &&
            TelemetryChangePlan.Create(false, "Clash Verge", null) is { CanSave: true, RepairVerge: false },
            "控制器离线时可关闭但不可开启");
        Check(TelemetryChangePlan.Create(true, "Clash Verge", Audit([], enabled)) is { CanSave: true, RepairVerge: true } &&
            TelemetryChangePlan.Create(false, "Clash Verge", Audit([], config, [reject, rule])) is { CanSave: true, RepairVerge: true },
            "Clash Verge 规则模式下开关双向同步");
        var residual = Audit([], config, [rule, reject]);
        Check(!TelemetryChangePlan.Create(true, "FlClash", Audit([], enabled)).CanSave &&
            TelemetryChangePlan.Create(true, "FlClash", loaded) is { CanSave: true, RepairVerge: false } &&
            TelemetryChangePlan.Create(false, "FlClash", residual) is { RepairVerge: false, Message.Length: > 0 },
            "FlClash 只核验，不改写 Verge 脚本");
        Check(loaded.MatchesTelemetrySetting(true) && !loaded.MatchesTelemetrySetting(false) &&
            !Audit([Flow("node")], enabled, [reject, rule]).MatchesTelemetrySetting(true) &&
            !(loaded with { Collected = false }).MatchesTelemetrySetting(true) &&
            !global.MatchesTelemetrySetting(true), "启用需核验模式、开关、规则和残留连接");
        Check(good.MatchesTelemetrySetting(false) && !residual.MatchesTelemetrySetting(false) &&
            residual.TelemetryState.Contains("仍有") && !Audit([], enabled, [rule, reject]).MatchesTelemetrySetting(true),
            "非首条的精确拒绝规则不能当作已移除或置顶生效");
        var disabledRule = JsonSerializer.SerializeToElement(new[]
        {
            new { type = "Domain", payload = LiveRouteAudit.DesktopIngest, proxy = "REJECT", extra = new { disabled = true } }
        });
        Check(ClaudeRouting.ReadRules(disabledRule).Count == 0, "忽略内核中已禁用的拒绝规则");
        var root = Directory.CreateTempSubdirectory("claude-damn-live-");
        try
        {
            var store = new ClaudeDamnConfigStore(Path.Combine(root.FullName, "config.json"));
            store.Save(enabled);
            Check(store.Load().BlockDesktopTelemetry, "开关持久化");
            var script = Path.Combine(root.FullName, "profiles", "Script.js");
            var trigger = $"DOMAIN,{LiveRouteAudit.DesktopIngest},REJECT";
            Check(ClashInspector.WriteGlobalTelemetry(root.FullName, true).Success &&
                ClashInspector.WriteGlobalTelemetry(root.FullName, false).Success && !File.Exists(script),
                "原先没有扩展脚本时，关闭后恢复到无脚本状态");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            const string original = "function main(config) { config.rules = ['DOMAIN,custom.example,DIRECT']; return config; }";
            File.WriteAllText(script, original);
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName,
                blockDesktopTelemetry: true).Success && File.ReadAllText(script).Contains($"const __cdgPinned = [\"{trigger}\""),
                "首条写入拒绝规则");
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName,
                blockDesktopTelemetry: true) is { Success: true, Changed: false }, "重复启用不需要重启");
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName).Success &&
                !File.ReadAllText(script).Contains(trigger) && File.ReadAllText(script).StartsWith(original),
                "关闭后移除托管拒绝规则并保留用户脚本");
            var before = File.ReadAllBytes(script);
            Check(ClashInspector.WriteGlobalTelemetry(root.FullName, true) is { Success: true, Changed: true } &&
                ClashInspector.HasGlobalTelemetry(root.FullName) &&
                ClashInspector.WriteGlobalTelemetry(root.FullName, true) is { Success: true, Changed: false },
                "全局 DNS 启用和重复启用");
            Check(ClashInspector.WriteGlobalTelemetry(root.FullName, false).Success &&
                before.SequenceEqual(File.ReadAllBytes(script)), "关闭后完整恢复原有置顶脚本");
            File.WriteAllText(script, original, new System.Text.UTF8Encoding(true));
            var bom = File.ReadAllBytes(script);
            Check(ClashInspector.WriteGlobalTelemetry(root.FullName, true).Success &&
                !File.ReadAllText(script).Contains("DST-PORT") && File.ReadAllText(script).Contains("rcode://refused") &&
                ClashInspector.WriteGlobalTelemetry(root.FullName, false).Success && bom.SequenceEqual(File.ReadAllBytes(script)),
                "独立全局脚本不修改 STUN 规则，保留 BOM");
            ClashInspector.WriteGlobalTelemetry(root.FullName, true);
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName,
                blockDesktopTelemetry: true).Success && !ClashInspector.HasGlobalTelemetry(root.FullName) &&
                ClashInspector.WriteGlobalTelemetry(root.FullName, false).Success && !File.ReadAllText(script).Contains(trigger),
                "切换模式后能清理另一模式的托管项");
            ClashInspector.WriteGlobalTelemetry(root.FullName, true);
            File.AppendAllText(script, "// user edit");
            Check(!ClashInspector.WriteGlobalTelemetry(root.FullName, false).Success &&
                File.ReadAllText(script).EndsWith("// user edit"), "托管块被修改时保留用户编辑");
            var logger = new ClaudeDamnLogger(Path.Combine(root.FullName, "audit.log"));
            logger.LogRouteAudit(good, false);
            Check(!File.Exists(logger.LogPath), "日志关闭");
            logger.LogRouteAudit(good with { Issue = "private.node.example" }, true);
            var log = logger.ReadSanitizedTail().Single();
            Check(log.Contains("telemetry-enabled=skip") && log.Contains("desktop-ingest=1") && !log.Contains("private") && !log.Contains("198.18") &&
                !log.Contains("sentry.io"), "仅保存分类计数");
        }
        finally { root.Delete(true); }
        var response = Convert.FromHexString("0101000c2112a442000102030405060708090a0b0001000800011234c0000201");
        var transaction = response[8..20];
        Check(WindowsEnvironmentProbe.ParseMappedAddress(response, transaction) == "192.0.2.1", "有效 STUN 响应");
        foreach (var offset in new[] { 0, 2, 4, 8 })
        {
            var bad = response.ToArray();
            bad[offset] ^= 1;
            Check(WindowsEnvironmentProbe.ParseMappedAddress(bad, transaction) is null, $"拒绝错误 STUN 字段 {offset}");
        }
        Check((await DisconnectTest.RunAsync(default)).Success, "断线模拟");
    }
}
