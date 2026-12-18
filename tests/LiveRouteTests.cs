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
        var enabled = config with { BlockDesktopTelemetry = true };
        Check(Audit([], enabled).MustBlock && Audit([], enabled, [rule, reject]).MustBlock, "缺失或被遮蔽的拒绝规则");
        Check(Audit([], enabled, [reject, rule]) is { MustBlock: false, RejectVerified: true }, "首条精确规则生效");
        Check(Audit([Flow("node")], enabled, [reject, rule]).MustBlock, "旧遥测连接仍存活");
        Check(!LiveRouteAudit.RejectLoaded([reject with { Type = "DomainSuffix" }]), "不得混用广域阻断");
        var root = Directory.CreateTempSubdirectory("claude-damn-live-");
        try
        {
            var store = new ClaudeDamnConfigStore(Path.Combine(root.FullName, "config.json"));
            store.Save(enabled);
            Check(store.Load().BlockDesktopTelemetry, "开关持久化");
            var script = Path.Combine(root.FullName, "profiles", "Script.js");
            var trigger = $"DOMAIN,{LiveRouteAudit.DesktopIngest},REJECT";
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName,
                blockDesktopTelemetry: true).Success && File.ReadAllText(script).Contains(trigger), "写入拒绝规则");
            Check(ClashInspector.WriteClashVergePinnedRules("group", clashDirOverride: root.FullName).Success &&
                !File.ReadAllText(script).Contains(trigger), "关闭后移除托管拒绝规则");
            var logger = new ClaudeDamnLogger(Path.Combine(root.FullName, "audit.log"));
            logger.LogRouteAudit(good, false);
            Check(!File.Exists(logger.LogPath), "日志关闭");
            logger.LogRouteAudit(good with { Issue = "private.node.example" }, true);
            var log = logger.ReadSanitizedTail().Single();
            Check(log.Contains("desktop-ingest=1") && !log.Contains("private") && !log.Contains("198.18") &&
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
