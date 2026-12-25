using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public static class ClaudeDomainCatalog
{
    private static readonly string[] ExternalSuffixes =
    [
        "challenges.cloudflare.com", "datadoghq.com", "segment.io", "stripe.com",
        "stripe.network", "stripecdn.com", "intercom.io", "intercomcdn.com", "intercomassets.com"
    ];

    internal static IReadOnlyList<string> LegacySuffixes { get; } = Array.AsReadOnly(
        new[] { "claude.ai", "claude.com", "anthropic.com", "claudeusercontent.com" }
            .Concat(ExternalSuffixes).ToArray());

    public static IReadOnlyList<string> Suffixes { get; } = Array.AsReadOnly(
        LegacySuffixes.Concat(["claude.app", "claudemcpcontent.com", "hcaptcha.com"]).ToArray());

    private static readonly string[] ArtifactHosts =
    [
        "fonts.googleapis.com", "fonts.gstatic.com", "cdnjs.cloudflare.com", "cdn.jsdelivr.net",
        "cdn.tailwindcss.com", "code.jquery.com", "unpkg.com", "cdn.plot.ly"
    ];

    private static readonly string[] DesktopHosts =
    [
        "s-cdn.anthropic.com", "assets-proxy.anthropic.com", "a.claude.ai", "assets.claude.ai",
        "downloads.claude.ai", "sso.claude.com", "bridge.claudeusercontent.com", "mcp-proxy.anthropic.com"
    ];

    public static IReadOnlyList<string> ProbeHosts { get; } = Array.AsReadOnly(new[]
    {
        "api.anthropic.com", "platform.claude.com", "claude.ai", "claude.com", "anthropic.com"
    });

    public sealed record DomainRule(string Host, bool IsSuffix)
    {
        public string Pattern => IsSuffix ? "*." + Host : Host;
        public string Type => IsSuffix ? "DOMAIN-SUFFIX" : "DOMAIN";
        internal bool Matches(string name) => IsSuffix ? BelongsTo(name, Host) : Host == name;
    }

    internal static string Normalize(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        try
        {
            var name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host.Trim()).TrimEnd('.').ToLowerInvariant();
            return name.Contains('.') && Uri.CheckHostName(name) == UriHostNameType.Dns ? name : "";
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    internal static bool BelongsTo(string host, string suffix) =>
        suffix.Length > 0 && (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal));

    internal static DomainRule? ParseConfigured(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var isSuffix = text.StartsWith("*.", StringComparison.Ordinal) || text.StartsWith(".", StringComparison.Ordinal);
        var host = Normalize(isSuffix ? text[(text[0] == '*' ? 2 : 1)..] : text);
        return host.Length == 0 ? null : new DomainRule(host, isSuffix);
    }

    internal static IReadOnlyList<DomainRule> Rules(ClaudeDamnConfig config, bool preview = false)
    {
        var expanded = preview || config.ClaudeRoutingEnabled;
        var extras = (config.ClaudeDomains ?? []).Select(ParseConfigured).OfType<DomainRule>().Distinct().ToArray();
        var suffixes = (expanded ? Suffixes : LegacySuffixes).Select(host => new DomainRule(host, true))
            .Concat(extras.Where(rule => rule.IsSuffix)).Distinct().ToArray();
        var exact = extras.Where(rule => !rule.IsSuffix);
        if (expanded) exact = ArtifactHosts.Select(host => new DomainRule(host, false)).Concat(exact);
        return suffixes.Concat(exact.Distinct().Where(rule => !suffixes.Any(suffix => suffix.Matches(rule.Host)))).ToArray();
    }

    internal static IReadOnlyList<string> ProbeHostsFor(ClaudeDamnConfig config) =>
        ProbeHosts.Concat((config.ClaudeDomains ?? Array.Empty<string>())
            .Select(ParseConfigured)
            .Where(rule => rule is not null && !rule.IsSuffix)
            .Select(rule => rule!.Host))
            .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Claude's own hosts. Everything Claude does with an account goes there.</summary>
    internal static bool IsOwn(string host) => Suffixes.Any(suffix => !IsThirdParty(suffix) && BelongsTo(host, suffix));

    internal static bool IsThirdParty(string host) =>
        ArtifactHosts.Contains(host) || host == LiveRouteAudit.DesktopIngest ||
        ExternalSuffixes.Any(suffix => BelongsTo(host, suffix)) || BelongsTo(host, "hcaptcha.com");

    internal static string[] Targets(ClaudeDamnConfig config) =>
        Rules(config, preview: true).Select(rule => rule.Host).Concat(DesktopHosts).Concat(config.EffectiveClaudeDomains)
            .Distinct(StringComparer.Ordinal).ToArray();

    public static string Describe(ClaudeDamnConfig config)
    {
        var hosts = WindowsEnvironmentProbe.AuditTargets(config, []);
        return string.Join(Environment.NewLine,
            $"分流清单 v2 · 预检 {Rules(config, preview: true).Count} 条域名规则 · 当前设置修复时置顶 {Rules(config).Count} 条域名规则",
            "标准后缀 · " + string.Join("、", LegacySuffixes),
            "扩展后缀 · " + string.Join("、", Suffixes.Skip(LegacySuffixes.Count)),
            "共享资源（精确匹配） · " + string.Join("、", ArtifactHosts),
            "后缀内单列核对 · " + string.Join("、", DesktopHosts),
            "自定义 · " + (config.ClaudeDomains is { Count: > 0 } ? string.Join("、", config.ClaudeDomains) : "无"),
            $"HTTPS 探测 {hosts.Length} 个固定主机及动态匹配的子域名 · " + string.Join("、", hosts));
    }
}

public sealed record ClaudeRouteRow(string Domain, string Rule, string Policy, string Node, CheckStatus Status, string Reason);

internal static class ClaudeRouting
{
    // The UDP port rules the rule repair writes. Clash may list the parts by their type names, joined with "&&".
    private static readonly Regex PortPair = new(
        @"^(?<open>\()?\(NETWORK,(?<network>TCP|UDP)\)(?:,|&&)\(DST-?PORT,(?<ports>[^()]+)\)(?(open)\))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a TCP connection to this port meets a rule about destination ports. Null for every other rule, and when
    /// the ports cannot be read with certainty.
    /// </summary>
    internal static bool? PortRule(ClashRuleEntry rule, int port)
    {
        var type = rule.Type.Replace("-", "").ToLowerInvariant();
        if (type == "dstport") return HasPort(rule.Payload, port);
        if (type != "and" || PortPair.Match(rule.Payload.Replace(" ", "")) is not { Success: true } pair) return null;
        var listed = HasPort(pair.Groups["ports"].Value, port);
        return pair.Groups["network"].Value.Equals("udp", StringComparison.OrdinalIgnoreCase) && listed != null ? false : listed;
    }

    /// <param name="ports">Single ports and ranges, such as 80,443 or 100-200/8080.</param>
    private static bool? HasPort(string ports, int port)
    {
        var hit = false;
        foreach (var part in ports.Split(',', '/'))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !Port(ends[0], out var first) || !Port(ends[^1], out var last) || first > last) return null;
            hit |= port >= first && port <= last;
        }
        return hit;

        static bool Port(string text, out ushort value) =>
            ushort.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    internal static ClaudeRouteRow[] TunnelRoutes(ClaudeDamnConfig config) =>
        ClaudeDomainCatalog.Targets(config).Select(host =>
            new ClaudeRouteRow(host, "tunnel", "", "", CheckStatus.Unknown, "等待整条隧道的出口证明")).ToArray();

    internal static IReadOnlyList<ClashRuleEntry> ReadRules(JsonElement rules) => EnumerateRules(rules).ToArray();

    internal static IEnumerable<ClashRuleEntry> EnumerateRules(JsonElement rules)
    {
        foreach (var item in rules.EnumerateArray())
        {
            if (item.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object &&
                extra.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True) continue;
            var type = item.TryGetProperty("type", out var kind) ? kind.GetString() ?? "" : "";
            var payload = item.TryGetProperty("payload", out var value) ? value.GetString() ?? "" : "";
            var policy = item.TryGetProperty("proxy", out var target) ? target.GetString() ?? "" : "";
            yield return new(type, payload, policy);
        }
    }

    internal static ClaudeRouteRow[] Inspect(ClaudeDamnConfig config, string mode, IReadOnlyList<ClashRuleEntry> rules,
        JsonElement proxies)
    {
        var targets = ClaudeDomainCatalog.Targets(config).ToList();
        var catalog = ClaudeDomainCatalog.Rules(config, preview: true);
        var suffixes = catalog.Where(entry => entry.IsSuffix).Select(entry => entry.Host).ToHashSet(StringComparer.Ordinal);
        var entries = new List<ClashRuleEntry>();
        foreach (var rule in rules)
        {
            var type = rule.Type.Replace("-", "").Replace("_", "").ToLowerInvariant();
            if (type is "domain" or "domainsuffix")
            {
                var payload = ClaudeDomainCatalog.Normalize(rule.Payload);
                if (payload.Length == 0)
                {
                    entries.Add(new("unknown", "", ""));
                    continue;
                }
                if (catalog.Any(entry => entry.Matches(payload)))
                {
                    targets.Add(payload);
                    if (type == "domainsuffix" && catalog.Any(entry => entry.IsSuffix && entry.Matches(payload)))
                        suffixes.Add(payload);
                }
                entries.Add(new(type, payload, rule.Proxy.Trim()));
            }
            else
            {
                entries.Add(new(type, "", rule.Proxy.Trim()));
                if (type == "match") break;
            }
        }
        var groups = new Dictionary<string, Resolution>(StringComparer.Ordinal);
        Resolution ResolvePolicy(string policy)
        {
            var result = Resolve(policy, proxies, new(StringComparer.Ordinal), groups);
            if (mode == "rule" && config.ClashProxyGroup != "GLOBAL" && policy != config.ClashProxyGroup &&
                result.Status is CheckStatus.Ok or CheckStatus.Unknown)
                return new(CheckStatus.Fail, result.Node, "命中非目标代理组");
            return result;
        }
        return targets.Distinct(StringComparer.Ordinal).Select(host =>
        {
            var match = mode switch
            {
                "direct" => new ClashRuleEntry("direct", "", "DIRECT"),
                "global" => new ClashRuleEntry("global", "", "GLOBAL"),
                "rule" => entries.FirstOrDefault(rule => rule.Type switch
                {
                    "domain" => rule.Payload == host,
                    "domainsuffix" => ClaudeDomainCatalog.BelongsTo(host, rule.Payload),
                    _ => true
                }),
                _ => null
            };
            if (host.Length == 0 || match is null || match.Type is not ("domain" or "domainsuffix" or "match" or "global" or "direct"))
                return new ClaudeRouteRow(host, match?.Type ?? "", "", "", CheckStatus.Unknown, "缺少规则或前置条件无法判定");
            var policy = match.Proxy;
            var result = ResolvePolicy(policy);
            if (match.Type == "domain" && result.Status != CheckStatus.Fail && suffixes.Contains(host))
            {
                var fallback = entries.FirstOrDefault(rule => rule.Type != "domain" &&
                    (rule.Type != "domainsuffix" || ClaudeDomainCatalog.BelongsTo(host, rule.Payload)));
                if (fallback is { Type: "domainsuffix" or "match" } &&
                    ResolvePolicy(fallback.Proxy) is { Status: CheckStatus.Fail } conflict)
                    return new ClaudeRouteRow(host, fallback.Type, fallback.Proxy, conflict.Node,
                        CheckStatus.Fail, "子域分流冲突，" + conflict.Reason);
                if (result.Status == CheckStatus.Ok)
                    result = new(CheckStatus.Unknown, result.Node, "仅覆盖根域，子域未验证");
            }
            return new ClaudeRouteRow(host, match.Type, policy, result.Node, result.Status, result.Reason);
        }).ToArray();
    }

    internal static CheckStatus PolicyStatus(string name, JsonElement proxies) =>
        Resolve(name, proxies, new(StringComparer.Ordinal), new(StringComparer.Ordinal)).Status;

    // The relay needs every possible exit to be a proxy, but a load balancer
    // need not pick the same proxy every time.
    internal const string Balanced = "负载均衡会轮流使用多个节点";

    /// <summary>The node is the one in use now. An automatic group is accepted when none of its members connects directly.</summary>
    internal static (CheckStatus Status, string Reason, string Node) GatewayPolicy(string name, JsonElement proxies)
    {
        var result = Resolve(name, proxies, new(StringComparer.Ordinal), new(StringComparer.Ordinal), gateway: true);
        return (result.Status, result.Reason, result.Node);
    }

    private sealed record Resolution(CheckStatus Status, string Node, string Reason);

    private static Resolution Resolve(string name, JsonElement proxies, HashSet<string> path, Dictionary<string, Resolution> cache,
        bool gateway = false)
    {
        if (cache.TryGetValue(name, out var known)) return known;
        if (name.ToUpperInvariant() is "DIRECT" or "COMPATIBLE") return new(CheckStatus.Fail, name, "直连");
        if (name.StartsWith("REJECT", StringComparison.OrdinalIgnoreCase)) return new(CheckStatus.Warn, name, "已拒绝");
        if (path.Count >= 24 || !path.Add(name) || proxies.ValueKind != JsonValueKind.Object ||
            !proxies.TryGetProperty(name, out var node) || node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            return new(CheckStatus.Unknown, "", "代理组缺失、过深或循环");
        var kind = type.GetString()!.ToLowerInvariant();
        if (kind is "direct" or "compatible") return new(CheckStatus.Fail, name, "直连");
        if (kind.StartsWith("reject", StringComparison.Ordinal)) return new(CheckStatus.Warn, name, "已拒绝");
        if (gateway && kind is not ("selector" or "loadbalance" or "fallback" or "urltest" or "relay"))
            return kind is "shadowsocks" or "shadowsocksr" or "socks5" or "http" or "vmess" or "vless" or
                "trojan" or "hysteria" or "hysteria2" or "wireguard" or "tuic" or "snell" or "ssh" or
                "mieru" or "anytls" or "sudoku" or "masque" or "trusttunnel"
                ? new(CheckStatus.Ok, name, "代理节点") : new(CheckStatus.Unknown, "", "未识别的节点类型");
        if (!node.TryGetProperty("all", out var members) || members.ValueKind != JsonValueKind.Array)
            return kind is "selector" or "loadbalance" or "fallback" or "urltest" or "relay" or "pass" or "pass-rule" or ""
                ? new(CheckStatus.Unknown, "", "缺少代理组成员")
                : new(CheckStatus.Ok, name, "已解析节点，出口待验证");
        var selected = node.TryGetProperty("now", out var current) && current.ValueKind == JsonValueKind.String
            ? current.GetString() : null;
        var names = members.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : "").ToArray();
        if (names.Length == 0 && node.TryGetProperty("emptyFallback", out var fallback) &&
            fallback.ValueKind == JsonValueKind.String && fallback.GetString() is { Length: > 0 } emptyTarget)
            return Resolve(emptyTarget, proxies, path, cache, gateway);
        if (kind == "loadbalance" && names.Length > 0) selected = names[0];
        if (names.Length == 0 || string.IsNullOrEmpty(selected) || !names.Contains(selected))
            return new(CheckStatus.Unknown, "", "未确认当前节点");
        var active = Resolve(selected, proxies, new(path, StringComparer.Ordinal), cache, gateway);
        if (kind != "selector" && active.Status != CheckStatus.Fail)
        {
            foreach (var member in names)
            {
                var branch = Resolve(member, proxies, new(path, StringComparer.Ordinal), cache, gateway);
                if (branch.Status == CheckStatus.Fail) return new(CheckStatus.Fail, member, "回退路径可直连");
                if (gateway && kind == "loadbalance" && branch.Status == CheckStatus.Ok && branch.Node != active.Node)
                    active = new(CheckStatus.Unknown, "", Balanced);
                else if (branch.Status != CheckStatus.Ok || (!gateway && branch.Node != active.Node))
                    active = new(CheckStatus.Unknown, active.Node, "无法证明所有回退出口一致");
            }
        }
        return cache[name] = active;
    }
}
