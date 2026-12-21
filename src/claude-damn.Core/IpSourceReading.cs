namespace ClaudeDamn.Core;

public sealed record IpSourceReading(string Name, double? Score, bool? Proxy, bool? Vpn, bool? Tor, bool? Hosting);

internal static class IpReputationComparison
{
    public static void Annotate(List<CheckResult> checks, IReadOnlyList<IpSourceReading> sources, ClaudeDamnConfig config)
    {
        var primary = sources.FirstOrDefault(s => s.Name == "IPQuery");
        var threshold = config.IpReputation!.Threshold;
        var conflicts = new Dictionary<string, List<string>>();
        var compared = 0;
        void Compare(string id, string label, Func<IpSourceReading, bool?> selector)
        {
            if (config.IsCheckDisabled(id)) return;
            var votes = sources.Select(selector).OfType<bool>().ToArray();
            if (votes.Length < 2) return;
            compared++;
            if (!votes.Any(v => v != votes[0])) return;
            if (!conflicts.ContainsKey(id)) conflicts[id] = [];
            conflicts[id].Add(label);
        }
        // Risk models use different scales. Compare threshold decisions, never average vendor scores.
        if (threshold > 0)
            Compare(ClaudeDamnCheckIds.IpRepScore, "风险阈值", s => s.Score is { } n ? n >= threshold : null);
        Compare(ClaudeDamnCheckIds.IpRepProxy, "代理", s => s.Proxy);
        Compare(ClaudeDamnCheckIds.IpRepProxy, "VPN", s => s.Vpn);
        Compare(ClaudeDamnCheckIds.IpRepProxy, "Tor", s => s.Tor);
        Compare(ClaudeDamnCheckIds.IpRepHosting, "机房", s => s.Hosting);

        var summary = $"{sources.Count}/3 源返回 · " + (compared == 0 ? "暂无可交叉验证项"
            : conflicts.Count == 0 ? $"{compared} 项一致"
            : $"{string.Join("、", conflicts.Values.SelectMany(labels => labels))}有分歧");
        if (primary is null) summary += " · 主源不可用";
        var evidence = new Dictionary<string, string> { ["cross_check"] = summary };
        static string Flag(bool? value) => value switch { true => "是", false => "否", _ => "未知" };
        foreach (var name in new[] { "IPQuery", "ProxyCheck", "IPLocate" })
        {
            var source = sources.FirstOrDefault(s => s.Name == name);
            if (source is null)
            {
                evidence[name] = "无有效响应";
                continue;
            }
            var parts = new List<string>();
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepScore))
                parts.Add($"风险分 {source.Score?.ToString("0.#") ?? "未知"}");
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepProxy))
                parts.Add($"代理 {Flag(source.Proxy)} · VPN {Flag(source.Vpn)} · Tor {Flag(source.Tor)}");
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepHosting))
                parts.Add($"机房 {Flag(source.Hosting)}");
            evidence[name] = string.Join(" · ", parts);
        }

        for (var i = 0; i < checks.Count; i++)
        {
            var check = checks[i];
            if (check.Status == CheckStatus.Skip) continue;
            var fallback = check.Id switch
            {
                ClaudeDamnCheckIds.IpRepScore => primary?.Score is null,
                ClaudeDamnCheckIds.IpRepProxy => primary?.Proxy != true && primary?.Vpn != true && primary?.Tor != true &&
                    (primary?.Proxy is null || primary.Vpn is null || primary.Tor is null),
                ClaudeDamnCheckIds.IpRepHosting => primary?.Hosting is null,
                _ => false
            };
            // An auxiliary-only hit is advisory. Never suppress a primary hit on disagreement.
            if (fallback || (conflicts.ContainsKey(check.Id) && check.Status == CheckStatus.Ok))
                check = check with { Status = CheckStatus.Warn, Blocking = false };
            var note = conflicts.TryGetValue(check.Id, out var fields) ? $" · {string.Join("、", fields)}有分歧" : "";
            checks[i] = check with { Evidence = evidence, Detail = check.Detail + note + (fallback ? " · 主源数据不完整" : "") };
        }
    }
}
