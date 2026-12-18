using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

public static class RoutingPresentation
{
    public static async Task<string> PreviewAsync(ClaudeDamnConfig config, CancellationToken cancellationToken,
        bool draft = false)
    {
        var rows = config.ProxyClientMode is ProxyClientModes.WireGuard or ProxyClientModes.Other or ProxyClientModes.SingBox
            ? ClaudeRouting.TunnelRoutes(config)
            : await ClashInspector.InspectRoutingAsync(config, cancellationToken);
        var text = new StringBuilder(draft ? "只读预检 · 当前草稿" : "只读预检 · 已保存设置");
        text.AppendLine(" · 尚未验证实际公网出口");
        text.AppendLine($"分流规则 · 已解析 {rows.Count(row => row.Status == CheckStatus.Ok)}/{rows.Length} 项");
        text.Append(config.ClaudeRoutingEnabled ? "指定出口已选中，缺少证明会阻断启动和恢复" : "指定出口未启用");
        if (config.TcpOnlyEnabled) text.AppendLine().Append("仅 TCP 可能影响通话和实时功能");
        if (config.WfpStrictEnabled && !config.WfpAllowLoopback) text.AppendLine().Append("回环受限可能影响本地 MCP");
        var issues = ClaudeEgress.ConfigurationIssues(config);
        if (issues.Count > 0)
            text.AppendLine().Append("严格模式条件 · ").Append(string.Join("。", issues));
        else
        {
            var adapter = WindowsEnvironmentProbe.FindBestVpnAdapter(config).Adapter;
            var proof = await ClaudeEgress.QueryGatewayAsync(config, adapter?.Id ?? "", [],
                new SystemClaudeDamnClock(), cancellationToken, ClaudeEgress.PipeName, rows);
            text.AppendLine().Append("网关 · ").Append(proof.Error.Length > 0 ? proof.Error :
                proof.FixedIp == config.ExpectedExitIp ? "策略声明与目标一致，尚未核验业务连接" : "声明的出口与目标不符");
        }
        return text.AppendLine().Append(FormatRoutes(rows)).ToString();
    }

    internal static ClaudeRouteRow[] Simulate(ClaudeDamnConfig config, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var mode = root.GetProperty("mode").GetString()?.ToLowerInvariant() ?? "unknown";
        if (mode == "tunnel") return ClaudeRouting.TunnelRoutes(config);
        var rules = mode == "rule" ? ClaudeRouting.ReadRules(root.GetProperty("rules")) : Array.Empty<ClashRuleEntry>();
        root.TryGetProperty("proxies", out var proxies);
        return ClaudeRouting.Inspect(config, mode, rules, proxies);
    }

    internal static int PrintSimulation(TextWriter writer, ClaudeDamnConfig config, string current, string? proposed)
    {
        var before = Simulate(config, current);
        var after = proposed is null ? before : Simulate(config, proposed);
        writer.WriteLine("离线模拟 · 只判断规则与节点，不能用作出口证明或解除阻断");
        if (proposed is null) writer.WriteLine(FormatRoutes(after));
        else
        {
            var removed = before.Except(after).ToArray();
            var added = after.Except(before).ToArray();
            writer.WriteLine($"变更前 {removed.Length} 项，变更后 {added.Length} 项");
            if (removed.Length > 0) writer.WriteLine(FormatRoutes(removed));
            if (added.Length > 0) writer.WriteLine(FormatRoutes(added));
        }
        return after.Any(row => row.Status == CheckStatus.Fail) ? 1 :
            after.Any(row => row.Status != CheckStatus.Ok) ? 2 : 0;
    }

    public static string Coverage(ClaudeDamnConfig config, ClaudeDamnReport report, DateTimeOffset now)
    {
        var evidence = report.Network.ClaudeEgress;
        var check = report.Checks.FirstOrDefault(item => item.Id == ClaudeDamnCheckIds.ClaudeRouting);
        var current = config.ClaudeRoutingEnabled && check is not null &&
            !check.Evidence.ContainsKey("stale") && evidence is not null &&
            ClaudeEgress.Fresh(evidence.ObservedAt, now);
        if (current && check!.Status == CheckStatus.Ok)
            check = ClaudeEgress.Evaluate(config, report.Network, now);
        var verified = current && check!.Status == CheckStatus.Ok;
        var rules = current && evidence!.Routes.Count > 0 &&
            evidence.Routes.All(row => row.Status == CheckStatus.Ok && row.Rule != "tunnel") &&
            ClaudeDomainCatalog.Targets(config).All(host => evidence.Routes.Any(row => row.Domain == host));
        var level = !config.ClaudeRoutingEnabled ? "基础检查 · 指定出口未启用" :
            check?.Status == CheckStatus.Fail ? "指定出口检查失败" :
            verified ? "已核验固定出口约束" : rules ? "分流规则已核对 · 出口未验证" : "指定出口未验证";
        var text = new StringBuilder().AppendLine(level);
        if (verified)
            text.AppendLine(evidence!.Flows.Count == 0 ? "尚无实际连接，当前仅核验策略" :
                $"已核验 {evidence.Flows.Count} 条连接，其中 {evidence.Flows.Count(flow => string.IsNullOrEmpty(flow.Host))} 条无域名");
        else if (config.ClaudeRoutingEnabled)
            text.AppendLine(!current && evidence is not null ? "证据已失效，请重新检查" : check?.Detail ?? "等待本轮检查");
        var ids = report.ProtectedProcesses.Select(process => process.ProcessId).ToHashSet();
        var children = report.ProtectedProcesses.Count(process => ids.Contains(process.ParentProcessId));
        text.AppendLine($"本轮识别 · 根进程 {ids.Count - children} 个，子进程 {children} 个");
        var stale = report.Checks.Any(item => item.Id == ClaudeDamnCheckIds.WfpPolicy && item.Evidence.ContainsKey("stale"));
        text.AppendLine($"Windows 出站锁 · {(stale ? "旧状态已失效" : report.Network.WfpPolicyState)}，MSIX 独立身份未单独核验");
        text.AppendLine("独立更新器、外部浏览器、本地 MCP、Cowork 虚拟机与系统 DNS 代查均未单独验证");
        text.Append("云端 MCP · 本机保护范围之外");
        return text.ToString();
    }

    public static string Details(ClaudeEgressEvidence evidence, string? target)
    {
        var text = new StringBuilder();
        text.AppendLine($"目标出口 {target ?? "未配置"} · 采集于 {evidence.ObservedAt.ToLocalTime():HH:mm:ss}");
        if (evidence.Error.Length > 0) text.AppendLine(evidence.Error);
        text.AppendLine(FormatRoutes(evidence.Routes));
        if (evidence.Flows.Count == 0) text.Append("未观测到可核验的实际连接");
        foreach (var flow in evidence.Flows)
        {
            var host = ClaudeDomainCatalog.Normalize(flow.Host);
            text.AppendLine($"PID {flow.ProcessId} · {flow.Protocol} · {(host.Length > 0 ? host : "未知域名")} · 实际出口 {flow.SourceIp}");
        }
        return text.ToString();
    }

    private static string FormatRoutes(IReadOnlyList<ClaudeRouteRow> rows)
    {
        static string Display(string value) => string.IsNullOrWhiteSpace(value)
            ? "—" : new string(value.Where(character => !char.IsControl(character)).ToArray());
        return string.Join(Environment.NewLine, rows.OrderByDescending(row => row.Status == CheckStatus.Fail)
            .Select(row => $"{Display(row.Domain)} · {Display(row.Rule)} · {Display(row.Policy)} → {Display(row.Node)} · {row.Reason}"));
    }
}
