namespace ClaudeDamn.Core;

public sealed record IpSourceReading(string Name, double? Score, bool? Proxy, bool? Vpn, bool? Tor, bool? Hosting,
    string? Asn = null, string? NetworkType = null, bool? Abuse = null)
{
    /// <summary>The hosting flag and the network type are separate fields and can disagree.</summary>
    public bool MarksHosting() => Hosting == true || string.Equals(NetworkType, "hosting", StringComparison.OrdinalIgnoreCase);

    /// <summary>Needs a residential label that no source contradicts. An ISP label alone proves nothing.</summary>
    public static bool ConfirmResidential(IReadOnlyList<IpSourceReading> sources)
    {
        var types = sources.Select(s => s.NetworkType?.ToLowerInvariant()).OfType<string>().ToArray();
        return types.Contains("residential") && types.All(t => t is "residential" or "isp") && !sources.Any(s => s.MarksHosting());
    }
}

public sealed record DropReading(bool? Listed, DateTimeOffset? Published = null, string? Copyright = null, string? Error = null);
public sealed record IscReading(long? Count, DateOnly? LastSeen = null, string? Error = null);

internal static class IpReputationComparison
{
    public static void Annotate(List<CheckResult> checks, IReadOnlyList<IpSourceReading> sources, ClaudeDamnConfig config,
        IpReputationRecord record)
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
            : conflicts.Count == 0 ? $"{compared} 项风险判断一致"
            : $"{string.Join("、", conflicts.Values.SelectMany(labels => labels))}有分歧");
        if (primary is null) summary += " · 主源不可用";
        var evidence = new Dictionary<string, string> { ["cross_check"] = summary };
        if (record.Drop is { } drop)
            evidence["Spamhaus DROP"] = $"IPv4 · {(drop.Listed == true ? "命中" : drop.Listed == false ? "未命中" : drop.Error)}" +
                (drop.Published is { } at ? $" · {at:yyyy-MM-dd} UTC · {drop.Copyright}" : "");
        if (record.Isc is { } isc)
            evidence["SANS ISC"] = isc.Count is { } count
                ? $"历史报告 {count} 条" + (isc.LastSeen is { } last ? $" · 最近 {last:yyyy-MM-dd}" : "")
                : isc.Error ?? "未知";
        static string Flag(bool? value) => value switch { true => "是", false => "否", _ => "未知" };
        foreach (var name in new[] { "IPQuery", "ProxyCheck", "IPLocate" })
        {
            var source = sources.FirstOrDefault(s => s.Name == name);
            if (source is null)
            {
                evidence[name] = record.SourceErrors?.GetValueOrDefault(name) ?? "无有效响应";
                continue;
            }
            var parts = new List<string>();
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepScore))
                parts.Add($"风险分 {source.Score?.ToString("0.#") ?? "未知"}");
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepProxy))
                parts.Add($"代理 {Flag(source.Proxy)} · VPN {Flag(source.Vpn)} · Tor {Flag(source.Tor)}");
            if (!config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepHosting))
                parts.Add($"机房 {Flag(source.Hosting)}");
            if (source.Asn is { } asn) parts.Add(asn.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ? asn : "AS" + asn);
            if (source.NetworkType is { } type) parts.Add($"网络类型 {type}");
            if (source.Abuse is { } hit) parts.Add((name == "ProxyCheck" ? "失陷标记 " : "滥用标记 ") + Flag(hit));
            evidence[name] = string.Join(" · ", parts);
        }
        var types = sources.Select(s => s.NetworkType?.ToLowerInvariant()).OfType<string>().Distinct().ToArray();
        var residential = types.Contains("residential");
        var hosting = sources.Any(s => s.MarksHosting());
        evidence["住宅属性"] = IpSourceReading.ConfirmResidential(sources)
            ? "有住宅网络标记，无法证明是家庭独享线路"
            : residential ? "来源分歧，住宅属性未确认"
            : hosting ? "有机房标记，住宅属性未确认"
            : "未确认，ISP 或非机房标记不足以证明住宅属性";
        if (types.Length > 1) evidence["住宅属性"] += " · 网络分类有差异";
        evidence["可信度"] = conflicts.Count > 0 ? "有分歧" : types.Length > 1 ? "分类有差异" :
            sources.Count < 2 || compared < 3 ? "有限" :
            sources.Count == 3 && compared == 5 && record.Drop?.Listed != null ? "较高" : "部分核实";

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
