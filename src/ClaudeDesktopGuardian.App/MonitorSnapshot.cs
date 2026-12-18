using ClaudeDesktopGuardian.Core;

namespace ClaudeDesktopGuardian.App;

internal sealed record MonitorRow(CheckResult Check, string Reading, string Source, string Value)
{
    public bool IsIssue => Check.Status is CheckStatus.Fail or CheckStatus.Warn or CheckStatus.Unknown;
    public override string ToString() => $"{Check.Title}，{Check.StatusLabel}，{Reading}，{Source}";
}

internal sealed record CheckFilter(string Title, CheckStatus? Status = null, string ToneKey = "TextBrush")
{
    public static CheckFilter All { get; } = new("全部");
    public static CheckFilter Issues { get; } = new("异常");
    public static IReadOnlyList<CheckFilter> Options { get; } =
    [
        All, Issues,
        new("通过", CheckStatus.Ok, "StatusOkBrush"),
        new("警告", CheckStatus.Warn, "StatusWarnBrush"),
        new("失败", CheckStatus.Fail, "StatusErrorBrush"),
        new("未验证", CheckStatus.Unknown, "StatusUnknownBrush"),
        new("跳过", CheckStatus.Skip, "StatusSkipBrush")
    ];

    public bool Matches(MonitorRow row) => Status is { } status ? row.Check.Status == status : this == All || row.IsIssue;
}

internal sealed record MonitorMetric(string Id, string Title, string Value, string Caption, string Description, string ToneKey = "TextBrush");

internal sealed class MonitorSnapshot
{
    private readonly NetworkSnapshot _network;
    private readonly IReadOnlyDictionary<string, CheckResult> _checks;
    public IReadOnlyList<MonitorRow> Rows { get; }
    public int Passed { get; }
    public int Skipped { get; }
    public int Included => Rows.Count - Skipped;
    public int Expired => Rows.Count(row => IsStale(row.Check));
    public int Cached => Rows.Count(row => row.Check.Status != CheckStatus.Skip && row.Check.IsCached && !IsStale(row.Check));
    public string PassRate => Percent(Passed, Included);
    public int? TcpCount { get; }
    public int? UdpCount { get; }
    public int? UniqueIps { get; }
    public int StunTotal { get; }
    public int StunOk { get; }
    public string StunRate => Percent(StunOk, StunTotal);
    public string Connections => $"TCP {Number(TcpCount)} 条 · UDP 绑定 {Number(UdpCount)} 个";
    public string FirewallRules => Available(GuardianCheckIds.FirewallReadiness) && _network.FirewallApiOk
        ? $"防火墙规则 {_network.FirewallActiveRuleCount} 条" : "防火墙规则数未知";

    public (IReadOnlyList<MonitorRow> Rows, MonitorRow? Selected, string Summary, string EmptyMessage) SelectRows(CheckFilter filter, string? id)
    {
        var visible = filter == CheckFilter.All ? Rows : Rows.Where(filter.Matches).ToArray();
        var selected = visible.FirstOrDefault(row => row.Check.Id == id)
            ?? visible.FirstOrDefault(row => row.Check.Status == CheckStatus.Fail)
            ?? visible.FirstOrDefault(row => row.IsIssue)
            ?? visible.FirstOrDefault();
        var summary = filter == CheckFilter.All
            ? $"共 {Rows.Count} 项 · 通过 {Passed} 项 · 缓存 {Cached} 项"
            : $"{filter.Title} {visible.Count} / {Rows.Count} 项";
        var empty = Rows.Count == 0 ? "暂无检测结果，请执行完整检查"
            : filter == CheckFilter.Issues ? "没有警告、失败或未验证项"
            : $"没有「{filter.Title}」项，选择「全部」查看其他结果";
        return (visible, selected, summary, empty);
    }

    public MonitorSnapshot(GuardianReport report, GuardianConfig config)
    {
        _network = report.Network;
        _checks = report.Checks.ToDictionary(check => check.Id, StringComparer.OrdinalIgnoreCase);
        Passed = report.Checks.Count(check => check.Status == CheckStatus.Ok);
        Skipped = report.Checks.Count(check => check.Status == CheckStatus.Skip);
        if (Available(GuardianCheckIds.ActiveConnections))
        {
            TcpCount = _network.ActiveConnections.Count;
            UdpCount = _network.UdpEndpoints?.Count;
        }
        if (!_network.ProxyPathSkipped && Available(GuardianCheckIds.IpConsistency) &&
            _network.IpDriftCount48h > 0 && !string.IsNullOrWhiteSpace(_network.ExitIp))
            UniqueIps = _network.IpDriftCount48h;
        if (!_network.ProxyPathSkipped && Available(GuardianCheckIds.WebRtc))
        {
            StunTotal = _network.StunResults.Count;
            StunOk = _network.StunResults.Count(result => result.Status == "ok");
        }
        Rows = report.Checks.Select(check => new MonitorRow(check, Reading(check, report, config), Source(check), Value(check, report))).ToArray();
    }

    private static string Number(int? value) => value?.ToString() ?? "—";
    private static string Percent(int count, int total) => total == 0 ? "—" : $"{100d * count / total:0.#}%";
    private static bool IsStale(CheckResult check) => check.Evidence.GetValueOrDefault("stale") == "true";
    private static string? State(CheckResult check) => check.Status == CheckStatus.Skip ? "已跳过"
        : IsStale(check) ? "已过期"
        : check.Evidence.ContainsKey("blocked_by") ? "未发起"
        : check.Evidence.GetValueOrDefault("collection_state") switch
        {
            "failed" => "采集失败",
            "timeout" => "已超时",
            "not-collected" => "未采集",
            _ => null
        };

    private bool Available(string id) => _checks.TryGetValue(id, out var check) && State(check) is null;
    public bool ExpiredFor(string id) => _checks.TryGetValue(id, out var check) && IsStale(check);

    public string Caption(string id, string fallback) => _checks.TryGetValue(id, out var check)
        ? State(check) ?? (check.IsCached ? "缓存 · " : "") + fallback : "未采集";

    public string Duration => _network.LastCycleDurationMs >= 1000
        ? $"{_network.LastCycleDurationMs / 1000d:0.##} s" : $"{_network.LastCycleDurationMs} ms";
    public bool TimedOut => _network.LastCycleTimedOut;

    public static IReadOnlyList<MonitorMetric> Metrics(MonitorSnapshot? snapshot)
    {
        const string waiting = "等待检查";
        return new MonitorMetric[]
        {
            new(GuardianCheckIds.ActiveConnections, "活动 TCP", Number(snapshot?.TcpCount), snapshot?.Caption(GuardianCheckIds.ActiveConnections, "已建立连接") ?? waiting,
                "Claude 进程的已建立 TCP 连接数量"),
            new(GuardianCheckIds.ActiveConnections, "UDP 绑定端点", Number(snapshot?.UdpCount), snapshot?.Caption(GuardianCheckIds.ActiveConnections, snapshot.UdpCount.HasValue ? "本地绑定" : "未采集") ?? waiting,
                "本地绑定端点数量，无法据此判断实际发包量"),
            new(GuardianCheckIds.WebRtc, "STUN 可达率", snapshot?.StunRate ?? "—",
                snapshot?.Caption(GuardianCheckIds.WebRtc, snapshot.StunTotal == 0 ? "暂无结果" : $"{snapshot.StunOk}/{snapshot.StunTotal}") ?? waiting,
                "成功的 STUN 探测占本轮 STUN 结果的比例", snapshot?.StunOk < snapshot?.StunTotal ? "StatusWarnBrush" : "TextBrush"),
            new(GuardianCheckIds.IpConsistency, "48h 出口 IP", Number(snapshot?.UniqueIps), snapshot?.Caption(GuardianCheckIds.IpConsistency, snapshot.UniqueIps.HasValue ? "不同地址" : "暂无记录") ?? waiting,
                "过去 48 小时记录的不同出口 IP 数量")
        };
    }

    private static string Source(CheckResult check)
    {
        var label = State(check) ?? (check.IsCached ? "缓存" : "采集");
        if (check.IsCached && label == "采集失败") label = "缓存 · 采集失败";
        return check.ObservedAt is { } time && check.Status != CheckStatus.Skip
            ? $"{label} · {time.ToLocalTime():HH:mm:ss}"
            : State(check) ?? (check.IsCached ? "缓存 · 无采集时间" : "无采集时间");
    }

    private string Value(CheckResult check, GuardianReport report)
    {
        if (check.Status == CheckStatus.Skip) return "";
        if (!IsStale(check) && check.HttpsResults is { Count: > 0 } results)
        {
            if (results.Any(r => r.ExitMatches == false)) return "出口异常";
            if (results.Any(r => r.ExitChecked))
                return $"{results.Count(r => r.Responded)}/{results.Count}";
            var issue = results.MaxBy(result => result.Status);
            if (issue?.Status is CheckStatus.Warn or CheckStatus.Unknown)
                return issue.Code switch
                {
                    "timeout" => "超时",
                    "cooldown" => "冷却中",
                    "route" => "路由异常",
                    "dns" => "DNS 失败",
                    "tls" => "TLS 失败",
                    "proxy" => "代理失败",
                    "connect" => "连接失败",
                    "transport" => "传输失败",
                    "missing" => "缺结果",
                    "invalid" => "响应无效",
                    _ => issue.Code
                };
            if (check.Status == CheckStatus.Ok) return $"{results.Count}/{results.Count}";
        }
        if (State(check) is { } state) return state;
        return check.Id switch
        {
            GuardianCheckIds.ClaudeProcess => $"{report.ProtectedProcesses.Count} 个",
            GuardianCheckIds.ProxyClient => _network.ProxyClientAlive ? "运行中" : "未运行",
            GuardianCheckIds.VpnAdapter => _network.AdapterName,
            GuardianCheckIds.EgressIp => _network.ExitCountry,
            GuardianCheckIds.DefaultRoute when _network.DestinationRoutes is { Count: > 0 } routes =>
                $"{routes.Count(route => route.Matches)}/{routes.Count}",
            GuardianCheckIds.IpConsistency when UniqueIps.HasValue => $"{UniqueIps} 个",
            GuardianCheckIds.Timezone => TimezoneDifference(check.ObservedAt ?? report.ObservedAt),
            GuardianCheckIds.Locale => _network.CurrentLocale,
            GuardianCheckIds.ClientLanguage => _network.ClientLanguage,
            GuardianCheckIds.Asn => _network.AsnType == "Cable/DSL/ISP" ? "ISP" : _network.AsnType,
            GuardianCheckIds.Dns => $"{_network.DnsServers.Count} 个",
            GuardianCheckIds.Ipv6 when _network.PublicIpv6Routes is { } adapters => $"旁路 {adapters.Count}",
            GuardianCheckIds.ActiveConnections when TcpCount.HasValue => $"TCP {TcpCount}",
            GuardianCheckIds.HelperService => _network.HelperAlive ? "在线" : "离线",
            GuardianCheckIds.WfpPolicy => PolicyState(_network.WfpPolicyState),
            GuardianCheckIds.TcpOnlyPolicy => PolicyState(_network.TcpOnlyState),
            GuardianCheckIds.ClashRules when _network.ClashRulesLoaded is { } loaded => loaded ? "已加载" : "未加载",
            GuardianCheckIds.ClaudeRouting when _network.ClaudeEgress?.Routes is { Count: > 0 } routes =>
                $"{routes.Count(route => route.Status == CheckStatus.Ok)}/{routes.Count}",
            GuardianCheckIds.FirewallReadiness when _network.FirewallApiOk => $"{_network.FirewallActiveRuleCount} 条",
            GuardianCheckIds.WebRtc when StunTotal > 0 => $"{StunOk}/{StunTotal}",
            GuardianCheckIds.IpRepScore when _network.IpReputation?.Score is { } score => $"{score:0.#} 分",
            GuardianCheckIds.IpRepProxy when _network.IpReputation is { } reputation => FlagSummary(reputation, true),
            GuardianCheckIds.IpRepHosting when _network.IpReputation?.IsHosting is { } hosting => hosting ? "是" : "否",
            GuardianCheckIds.IpRepBlacklist when _network.IpReputation?.BlacklistCount is { } count => $"{count:0.#} 项",
            _ => "—"
        };
    }

    private static string PolicyState(string? state) => state switch
    {
        "active" => "已启用",
        "off" => "未启用",
        "stale" => "已过期",
        "invalid" => "无效",
        _ => "—"
    };

    private string TimezoneDifference(DateTimeOffset observedAt)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(_network.CurrentWindowsTimezone, out var current) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(_network.ExitWindowsTimezone, out var exit)) return "—";
        var delta = (current.GetUtcOffset(observedAt) - exit.GetUtcOffset(observedAt)).Duration();
        return $"相差 {delta.TotalHours:0.##} h";
    }

    private string Reading(CheckResult check, GuardianReport report, GuardianConfig config)
    {
        if (check.Status == CheckStatus.Skip) return "已关闭";
        if (IsStale(check)) return check.Evidence.GetValueOrDefault("collection_state") == "timeout"
            ? "本轮超时，上次结果已过期，请复检" : "本轮采集失败，上次结果已过期，请复检";
        if (!Available(check.Id)) return check.Detail;
        var reputation = _network.IpReputation;
        return check.Id switch
        {
            GuardianCheckIds.ClaudeProcess => $"{report.ProtectedProcesses.Count} 个进程",
            GuardianCheckIds.DefaultRoute when _network.DestinationRoutes is { Count: > 0 } routes =>
                $"匹配 {routes.Count(route => route.Matches)}/{routes.Count} · 未知 {routes.Count(route => !route.Succeeded)}",
            GuardianCheckIds.ClaudeRouting when _network.ClaudeEgress is { } egress =>
                $"通过路由 {egress.Routes.Count(route => route.Status == CheckStatus.Ok)}/{egress.Routes.Count} · 连接记录 {egress.Flows.Count} 条",
            GuardianCheckIds.Timezone => $"{TimezoneDifference(check.ObservedAt ?? report.ObservedAt)} · {check.Detail}",
            GuardianCheckIds.IpConsistency when UniqueIps.HasValue => $"48 小时内 {UniqueIps} 个不同出口 IP",
            GuardianCheckIds.Dns => $"{_network.DnsServers.Count} 个 DNS · 解析地址 {Number(_network.ResolvedClaudeIps?.Count)} 个",
            GuardianCheckIds.Ipv6 when _network.PublicIpv6Routes is { } adapters => $"旁路网卡 {adapters.Count} 个 · IPv6 {(_network.HasIpv6 ? "启用" : "未启用")}",
            GuardianCheckIds.ActiveConnections => Connections,
            GuardianCheckIds.FirewallReadiness => FirewallRules,
            GuardianCheckIds.WebRtc when StunTotal > 0 =>
                $"STUN {StunOk}/{StunTotal} · ICE 候选 {Number(_network.BrowserWebRtc?.Candidates.Count)}",
            GuardianCheckIds.IpRepScore when reputation?.Score is { } score && config.IpReputation is { } settings =>
                $"风险分 {score:0.#} · " + (settings.Threshold > 0 ? $"阈值 {settings.Threshold:0.#}" : "阈值关闭"),
            GuardianCheckIds.IpRepProxy when reputation is not null => FlagSummary(reputation),
            GuardianCheckIds.IpRepBlacklist when reputation?.BlacklistCount is { } count => $"命中 {count:0.#} 项",
            _ => check.Detail
        };
    }

    private static string FlagSummary(IpReputationRecord reputation, bool compact = false)
    {
        var flags = new[] { reputation.IsProxy, reputation.IsVpn, reputation.IsTor };
        var unknown = flags.Count(flag => flag is null);
        if (unknown == flags.Length) return "未取得";
        var hits = flags.Count(flag => flag == true);
        if (compact) return unknown == 0 ? $"命中 {hits}" : $"未知 {unknown}";
        return $"命中 {hits} 项 · 未知 {unknown} 项";
    }
}
