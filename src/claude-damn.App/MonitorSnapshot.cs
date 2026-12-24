using ClaudeDamn.Core;

namespace ClaudeDamn.App;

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

internal sealed record IpQualitySnapshot(
    bool HasResult,
    string Address,
    string Status,
    string Risk,
    string Proxy,
    string Hosting,
    string Blacklist,
    string Description,
    string ToneKey,
    double? QualityScore = null,
    double? ReputationQuality = null,
    double? ProxyQuality = null,
    double? HostingQuality = null,
    double? BlacklistQuality = null,
    double? AbuseQuality = null,
    double? StabilityQuality = null,
    string Abuse = "—",
    string Stability = "—",
    string CapNotice = "")
{
    public const int RiskWeight = 30, ProxyWeight = 20, HostingWeight = 10, BlacklistWeight = 15,
        AbuseWeight = 15, StabilityWeight = 10;

    /// <summary>The most a score can reach after a hit, on a hosting address, or without a confirmed residential line.</summary>
    public const int HitCap = 20, HostingCap = 50, UnconfirmedCap = 80;
}

internal sealed record IpQualityScorePoint(DateTimeOffset ObservedAt, string Address, double Score,
    (bool Reputation, bool Proxy, bool Hosting, bool Blacklist, bool Abuse, bool Stability) Coverage);

internal sealed class MonitorSnapshot
{
    private readonly NetworkSnapshot _network;
    private readonly IReadOnlyList<DnsLookup> _dnsOfClaude;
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
    public IpQualitySnapshot IpQuality { get; }
    public IpQualityScorePoint? IpQualityPoint { get; }
    public string FirewallRules => Available(ClaudeDamnCheckIds.FirewallReadiness) && _network.FirewallApiOk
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

    public MonitorSnapshot(ClaudeDamnReport report, ClaudeDamnConfig config)
    {
        _network = report.Network;
        _dnsOfClaude = _network.IndependentGateway?.Dns?.OfClaude(config) ?? [];
        var all = report.AllChecks;
        _checks = all.ToDictionary(check => check.Id, StringComparer.OrdinalIgnoreCase);
        Passed = all.Count(check => check.Status == CheckStatus.Ok);
        Skipped = all.Count(check => check.Status == CheckStatus.Skip);
        if (Available(ClaudeDamnCheckIds.ActiveConnections))
        {
            TcpCount = _network.ActiveConnections.Count;
            UdpCount = _network.UdpEndpoints?.Count;
        }
        if (!_network.ProxyPathSkipped && Available(ClaudeDamnCheckIds.IpConsistency) &&
            _network.IpDriftCount48h > 0 && !string.IsNullOrWhiteSpace(_network.ExitIp))
            UniqueIps = _network.IpDriftCount48h;
        if (!_network.ProxyPathSkipped && Available(ClaudeDamnCheckIds.WebRtc))
        {
            StunTotal = _network.StunResults.Count;
            StunOk = _network.StunResults.Count(result => result.Status == "ok");
        }
        IpQuality = BuildIpQuality();
        // A new report can reuse the same reputation lookup for days.
        IpQualityPoint = IpQuality.QualityScore is { } score && _network.IpReputation is { } record
            ? new(record.CheckedAt, _network.ExitIp, score,
                (IpQuality.ReputationQuality.HasValue, IpQuality.ProxyQuality.HasValue,
                 IpQuality.HostingQuality.HasValue, IpQuality.BlacklistQuality.HasValue,
                 IpQuality.AbuseQuality.HasValue, IpQuality.StabilityQuality.HasValue))
            : null;
        Rows = all.Select(check => new MonitorRow(check, Reading(check, report, config), Source(check), Value(check, report))).ToArray();
    }

    private IpQualitySnapshot BuildIpQuality()
    {
        var checks = ClaudeDamnCheckIds.IpReputationIds
            .Select(id => _checks.TryGetValue(id, out var check) ? check : null)
            .Where(check => check is not null)
            .Cast<CheckResult>()
            .ToArray();
        if (checks.Length == 0 && _network.ProxyPathSkipped)
            return new(false, "出口未核验", "等待出口", "—", "—", "—", "—",
                _network.IndependentGateway is null ? "代理路径未就绪，暂时无法评分" : "独立网关出口未通过核验，恢复后自动查询信誉",
                "StatusUnknownBrush");
        if (checks.Length == 0 || checks.All(check => check.Status == CheckStatus.Skip && !NotProvided(check)))
        {
            return new(false,
                string.IsNullOrWhiteSpace(_network.ExitIp) ? "未启用" : _network.ExitIp,
                checks.Length == 0 ? "待检测" : "已跳过", "—", "—", "—", "—",
                checks.Length == 0 ? "完整检查后显示 IP 信誉与风险指标" : "IP 质量检测已关闭",
                checks.Length == 0 ? "StatusUnknownBrush" : "StatusSkipBrush");
        }

        var unconfigured = checks.Any(check => check.Evidence.GetValueOrDefault("configured") == "false");
        var stale = checks.Any(IsStale) || ExpiredFor(ClaudeDamnCheckIds.EgressIp);
        var record = !stale && !_network.ProxyPathSkipped && !string.IsNullOrWhiteSpace(_network.ExitIp) &&
                     string.IsNullOrWhiteSpace(_network.IpReputationError) && !unconfigured
            ? _network.IpReputation : null;
        bool Usable(string id) => Available(id) && _checks[id].Status != CheckStatus.Unknown;
        string Missing(string id) => _checks.TryGetValue(id, out var check) ? State(check) ?? "未知" : "未采集";
        var risk = Usable(ClaudeDamnCheckIds.IpRepScore) && record?.Score is >= 0 and <= 100 ? record.Score : null;
        var proxy = Usable(ClaudeDamnCheckIds.IpRepProxy) ? record : null;
        var hosting = Usable(ClaudeDamnCheckIds.IpRepHosting) ? record?.IsHosting : null;
        var blacklist = Usable(ClaudeDamnCheckIds.IpRepBlacklist) && record?.BlacklistCount is >= 0 and <= double.MaxValue
            ? record.BlacklistCount : null;
        // The dashboard is conservative. Keep the configured primary's enforcement policy separate.
        var sources = record?.Sources ?? [];
        if (risk.HasValue)
            risk = sources.Select(s => s.Score).Where(n => n is >= 0 and <= 100).Append(risk).Max();
        if (proxy != null && sources.Any(s => s.Proxy == true || s.Vpn == true || s.Tor == true))
            proxy = proxy with
            {
                IsProxy = sources.Any(s => s.Proxy == true) ? true : proxy.IsProxy,
                IsVpn = sources.Any(s => s.Vpn == true) ? true : proxy.IsVpn,
                IsTor = sources.Any(s => s.Tor == true) ? true : proxy.IsTor
            };
        if (Usable(ClaudeDamnCheckIds.IpRepHosting) && sources.Any(s => s.MarksHosting())) hosting = true;
        var reputationQuality = 100d - risk;
        var proxyQuality = ProxyQualityScore(proxy);
        var hostingQuality = BinaryQuality(hosting);
        var blacklistQuality = BinaryQuality(blacklist.HasValue ? blacklist.Value >= 1 : null);
        var abuseFlags = sources.Where(s => s.Abuse.HasValue).ToArray();
        var reported = record?.Isc?.Count > 0;
        var abuseHit = abuseFlags.Any(s => s.Abuse == true);
        double? abuseQuality = abuseHit ? 0 : reported ? 50 : abuseFlags.Length >= 2 ? 100 : null;
        // One observation cannot establish stability. Require an earlier exit within the same window.
        var count48 = record != null && Usable(ClaudeDamnCheckIds.IpConsistency) && _network.IpDriftCount48h > 0 &&
            !string.IsNullOrEmpty(_network.PreviousExitIp)
            ? _network.IpDriftCount48h : (int?)null;
        // A second exit counts at once. Staying on one exit needs a full day of samples.
        double? stabilityQuality = count48 switch
        {
            null => null,
            1 => _network.ExitSampleSpan >= TimeSpan.FromDays(1) ? 100 : null,
            2 => 50,
            _ => 0
        };
        double? score = null;
        if (new[] { reputationQuality, proxyQuality, hostingQuality, blacklistQuality, abuseQuality }.Any(x => x.HasValue))
            score = Math.Round(((reputationQuality ?? 0) * IpQualitySnapshot.RiskWeight +
                (proxyQuality ?? 0) * IpQualitySnapshot.ProxyWeight +
                (hostingQuality ?? 0) * IpQualitySnapshot.HostingWeight +
                (blacklistQuality ?? 0) * IpQualitySnapshot.BlacklistWeight +
                (abuseQuality ?? 0) * IpQualitySnapshot.AbuseWeight +
                (stabilityQuality ?? 0) * IpQualitySnapshot.StabilityWeight) / 100d, 1);
        // Clean items must not outweigh a serious finding, so the worst one limits the total.
        var hits = new List<string>();
        if (proxy?.IsProxy == true) hits.Add("代理");
        if (proxy?.IsVpn == true) hits.Add("VPN");
        if (proxy?.IsTor == true) hits.Add("Tor");
        if (blacklistQuality == 0) hits.Add("黑名单");
        if (abuseHit) hits.Add("失陷或滥用标记");
        var (cap, reason) = hits.Count > 0 ? (IpQualitySnapshot.HitCap, $"命中风险项（{string.Join("、", hits)}）")
            : hosting == true ? (IpQualitySnapshot.HostingCap, "有机房标记")
            : IpSourceReading.ConfirmResidential(sources) ? (100, "")
            : (IpQualitySnapshot.UnconfirmedCap, "住宅属性未确认");
        var capNotice = score > cap ? $"{reason}，最高 {cap} 分（分项合计 {score:0.#}）" : "";
        if (score > cap) score = cap;
        var hasFail = checks.Any(check => check.Status == CheckStatus.Fail);
        var hasWarn = checks.Any(check => check.Status == CheckStatus.Warn) || sources.Any(s => s.Abuse == true) ||
            record?.Isc?.Count > 0 || record?.SourceErrors?.Count > 0 || cap <= IpQualitySnapshot.HostingCap;
        var hasUnknown = score is null || abuseQuality == null || stabilityQuality == null || checks.Any(check => check.Status == CheckStatus.Unknown) ||
                         checks.Any(check => State(check) is not null and not "已跳过");
        var status = stale ? "已过期" : hasFail ? "高风险" : score is null ? "未验证" : hasWarn ? "需要关注"
            : checks.Any(NotProvided) || abuseQuality == null || stabilityQuality == null ? "部分验证"
            : hasUnknown ? "未验证" : "未发现风险";
        var tone = stale ? "StatusUnknownBrush" : hasFail ? "StatusErrorBrush" : hasWarn ? "StatusWarnBrush"
            : hasUnknown ? "StatusUnknownBrush" : "StatusOkBrush";
        var address = string.IsNullOrWhiteSpace(_network.ExitIp) ? "出口 IP 未取得" : _network.ExitIp;
        if (!string.IsNullOrWhiteSpace(_network.ExitCountry)) address += $" · {_network.ExitCountry}";
        var description = unconfigured ? "未配置 IP 信誉数据源，请在设置中填写接口地址"
            : stale ? "出口或信誉数据已过期，请复检"
            : !string.IsNullOrWhiteSpace(_network.IpReputationError) ? _network.IpReputationError
            : checks.All(check => check.Status == CheckStatus.Skip) ? checks.First(NotProvided).Detail
            : checks.FirstOrDefault(check => check.Status != CheckStatus.Skip && State(check) != null) is { } unavailable
            ? $"{State(unavailable)}，请复检"
            : record is null
            ? checks.FirstOrDefault(check => check.Status is CheckStatus.Fail or CheckStatus.Warn or CheckStatus.Unknown)?.Detail
              ?? "信誉数据未返回"
            : score is null ? "暂无可计分的信誉数据"
            : checks.Any(NotProvided) ? "黑名单未核实，保留 15 分待确认"
            : "质量分越高越好，风险分越低越好";
        return new(
            true,
            address,
            status,
            risk is { } value ? $"{value:0.#}/100" : Missing(ClaudeDamnCheckIds.IpRepScore),
            proxy is null ? Missing(ClaudeDamnCheckIds.IpRepProxy) : FlagValue(proxy),
            hosting is { } isHosting ? (isHosting ? "是" : "否") : Missing(ClaudeDamnCheckIds.IpRepHosting),
            blacklist is { } count ? record?.Drop != null ? count > 0 ? "命中" : "未命中" : $"{count:0.#} 项" :
                record?.Drop?.Error != null ? "未核验" : Missing(ClaudeDamnCheckIds.IpRepBlacklist),
            description,
            tone,
            score,
            reputationQuality,
            proxyQuality,
            hostingQuality,
            blacklistQuality, abuseQuality, stabilityQuality,
            abuseHit ? "有标记" : reported ? "有报告" : abuseQuality.HasValue ? "未命中" : "待核实",
            count48 is not { } n ? "待采样" : stabilityQuality is null ? $"{(int)_network.ExitSampleSpan.TotalHours}/24 小时" : $"{n} 个出口",
            capNotice);
    }

    private static double? BinaryQuality(bool? value) => value is { } flag ? (flag ? 0d : 100d) : null;

    private static double? ProxyQualityScore(IpReputationRecord? record)
    {
        if (record is null) return null;
        var flags = new[] { record.IsProxy, record.IsVpn, record.IsTor };
        return flags.Any(flag => flag == true) ? 0d
            : flags.All(flag => flag == false) ? 100d
            : null;
    }

    private static string FlagValue(IpReputationRecord record)
    {
        var flags = new[] { record.IsProxy, record.IsVpn, record.IsTor };
        var unknown = flags.Count(flag => flag is null);
        var hits = flags.Count(flag => flag == true);
        return hits == 0 && unknown == 0 ? "未命中" : hits > 0 ? $"命中 {hits}" : $"未知 {unknown}";
    }

    private static string Number(int? value) => value?.ToString() ?? "—";
    private static string Percent(int count, int total) => total == 0 ? "—" : $"{100d * count / total:0.#}%";
    private static bool IsStale(CheckResult check) => check.Evidence.GetValueOrDefault("stale") == "true";
    private static bool NotProvided(CheckResult check) => check.Evidence.GetValueOrDefault("collection_state") == "not-provided";
    private static string? State(CheckResult check) => NotProvided(check) ? "未提供"
        : check.Status == CheckStatus.Skip ? "已跳过"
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

    private bool WebRtcByGateway => _checks.TryGetValue(ClaudeDamnCheckIds.WebRtc, out var check) && ByGateway(check);
    private static bool ByGateway(CheckResult check) => check.Evidence.GetValueOrDefault("udp_source") == "gateway-wfp";

    /// <summary>STUN and ICE lines exist only when the probes ran, never when the gateway rules decide.</summary>
    public bool HasWebRtcData => Available(ClaudeDamnCheckIds.WebRtc) && !_network.ProxyPathSkipped && !WebRtcByGateway;
    public string WebRtcSummary => HasWebRtcData || WebRtcByGateway
        ? Rows.First(row => string.Equals(row.Check.Id, ClaudeDamnCheckIds.WebRtc, StringComparison.OrdinalIgnoreCase)).Reading
        : ExpiredFor(ClaudeDamnCheckIds.WebRtc) ? "WebRTC 数据已过期，请复检" : "本轮没有可用的 STUN 和 ICE 结果";

    public (string Text, string ToneKey) ProtectionStatus(string id)
    {
        if (!_checks.TryGetValue(id, out var check)) return ("未采集", "StatusUnknownBrush");
        var status = CheckFilter.Options.First(option => option.Status == check.Status);
        if (check.Status == CheckStatus.Skip)
            return (id == ClaudeDamnCheckIds.TcpOnlyPolicy ? "未开启" : State(check)!, status.ToneKey);
        if (State(check) is { } state)
            return (check.Status == CheckStatus.Fail ? $"失败 · {state}" : state,
                check.Status == CheckStatus.Fail ? status.ToneKey : "StatusUnknownBrush");
        var label = (id, check.Status) switch
        {
            (ClaudeDamnCheckIds.TcpOnlyPolicy, CheckStatus.Ok) =>
                ByGateway(check) ? "网关已限制 UDP" : "规则已核验",
            (ClaudeDamnCheckIds.WebRtc, CheckStatus.Ok) when ByGateway(check) => "已由网关阻断",
            (ClaudeDamnCheckIds.WebRtc, CheckStatus.Fail) => "确认泄露",
            _ => status.Title
        };
        return (Caption(id, label), status.ToneKey);
    }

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
            new(ClaudeDamnCheckIds.ActiveConnections, "活动 TCP", Number(snapshot?.TcpCount), snapshot?.Caption(ClaudeDamnCheckIds.ActiveConnections, "已建立连接") ?? waiting,
                "Claude 进程的已建立 TCP 连接数量"),
            new(ClaudeDamnCheckIds.ActiveConnections, "UDP 绑定端点", Number(snapshot?.UdpCount), snapshot?.Caption(ClaudeDamnCheckIds.ActiveConnections, snapshot.UdpCount.HasValue ? "本地绑定" : "未采集") ?? waiting,
                "本地绑定端点数量，无法据此判断实际发包量"),
            new(ClaudeDamnCheckIds.WebRtc, "STUN 可达率", snapshot?.StunRate ?? "—",
                snapshot?.Caption(ClaudeDamnCheckIds.WebRtc, snapshot.WebRtcByGateway ? "网关模式不探测" : snapshot.StunTotal == 0 ? "暂无结果" : $"{snapshot.StunOk}/{snapshot.StunTotal}") ?? waiting,
                "成功的 STUN 探测占本轮 STUN 结果的比例", snapshot?.StunOk < snapshot?.StunTotal ? "StatusWarnBrush" : "TextBrush"),
            new(ClaudeDamnCheckIds.IpRepScore, "IP 质量", snapshot?.IpQuality.QualityScore is { } score ? $"{score:0.#}/100" : "—",
                snapshot is null ? waiting : $"{snapshot.IpQuality.Status} · {snapshot.IpQuality.Proxy}",
                snapshot?.IpQuality.Description ?? "当前出口 IP 的风险分、代理标记、机房属性和黑名单结果",
                snapshot?.IpQuality.ToneKey ?? "StatusUnknownBrush")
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

    private string Value(CheckResult check, ClaudeDamnReport report)
    {
        if (check.Status == CheckStatus.Skip) return "";
        if (!IsStale(check) && check.HttpsResults is { Count: > 0 } results)
        {
            if (results.Any(r => r.ExitMatches == false)) return "出口异常";
            var issue = results.Where(r => r.IsCore).MaxBy(result => result.Status);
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
            if (results.Any(r => r.ExitChecked)) return $"{results.Count(r => r.Responded)}/{results.Count}";
            if (check.Status == CheckStatus.Ok) return $"{results.Count}/{results.Count}";
        }
        if (State(check) is { } state) return state;
        return check.Id switch
        {
            ClaudeDamnCheckIds.ClaudeProcess => $"{report.ProtectedProcesses.Count} 个",
            ClaudeDamnCheckIds.CliProcess => $"{report.Cli?.ProtectedProcesses.Count} 个",
            ClaudeDamnCheckIds.CliConnections => $"TCP {report.Cli?.Network.ActiveConnections.Count}",
            ClaudeDamnCheckIds.ProxyClient => _network.ProxyClientAlive ? "运行中" : "未运行",
            ClaudeDamnCheckIds.VpnAdapter => _network.AdapterName,
            ClaudeDamnCheckIds.EgressIp => _network.ExitCountry,
            ClaudeDamnCheckIds.DefaultRoute when _network.DestinationRoutes is { Count: > 0 } routes =>
                $"{routes.Count(route => route.Matches)}/{routes.Count}",
            ClaudeDamnCheckIds.IpConsistency when UniqueIps.HasValue => $"{UniqueIps} 个",
            ClaudeDamnCheckIds.Timezone => TimezoneDifference(check.ObservedAt ?? report.ObservedAt),
            ClaudeDamnCheckIds.Locale => _network.CurrentLocale,
            ClaudeDamnCheckIds.ClientLanguage => _network.ClientLanguage,
            ClaudeDamnCheckIds.Asn => _network.AsnType == "Cable/DSL/ISP" ? "ISP" : _network.AsnType,
            ClaudeDamnCheckIds.Dns when check.Evidence.ContainsKey("domain_target") =>
                check.Status == CheckStatus.Ok ? "已连通" : "未验证",
            ClaudeDamnCheckIds.Dns => $"{_network.DnsServers.Count} 个",
            ClaudeDamnCheckIds.DnsLeak when _network.IndependentGateway?.Dns != null => check.Status switch
            {
                CheckStatus.Warn => $"{_dnsOfClaude.Count(lookup => !lookup.ByClash)} 个域名",
                CheckStatus.Ok => _dnsOfClaude.Count > 0 ? "由 Clash 处理" : "未发现",
                _ => "未验证"
            },
            ClaudeDamnCheckIds.Ipv6 when _network.PublicIpv6Routes is { } adapters => $"旁路 {adapters.Count}",
            ClaudeDamnCheckIds.LiveRoutes when _network.LiveRoutes is { Collected: true } audit =>
                !audit.MatchesTelemetrySetting(audit.TelemetryEnabled) ? "待核验" : audit.BlockingEnabled ? "遥测拦截已核验" : "仅审计",
            ClaudeDamnCheckIds.ActiveConnections when TcpCount.HasValue => $"TCP {TcpCount}",
            ClaudeDamnCheckIds.HelperService => _network.HelperAlive ? "在线" : "离线",
            ClaudeDamnCheckIds.WfpPolicy => PolicyState(_network.WfpPolicyState),
            ClaudeDamnCheckIds.TcpOnlyPolicy when check.Status == CheckStatus.Ok => "已核验",
            ClaudeDamnCheckIds.TcpOnlyPolicy when check.Status == CheckStatus.Fail => PolicyState(_network.TcpOnlyState),
            ClaudeDamnCheckIds.ClashRules when _network.ClashMode == "global" => "全局模式",
            ClaudeDamnCheckIds.ClashRules when _network.ClashRulesLoaded is { } loaded => loaded ? "已加载" : "未加载",
            ClaudeDamnCheckIds.ClaudeRouting when _network.ClaudeEgress?.Routes is { Count: > 0 } routes =>
                $"{routes.Count(route => route.Status == CheckStatus.Ok)}/{routes.Count}",
            ClaudeDamnCheckIds.FirewallReadiness when _network.FirewallApiOk => $"{_network.FirewallActiveRuleCount} 条",
            ClaudeDamnCheckIds.WebRtc when ByGateway(check) => check.Status == CheckStatus.Ok ? "已阻断" : "未验证",
            ClaudeDamnCheckIds.WebRtc when StunTotal > 0 => $"STUN {StunOk}/{StunTotal}",
            ClaudeDamnCheckIds.IpRepScore when _network.IpReputation?.Score is { } score => $"{score:0.#} 分",
            ClaudeDamnCheckIds.IpRepProxy when _network.IpReputation is { } reputation => FlagSummary(reputation, true),
            ClaudeDamnCheckIds.IpRepHosting when _network.IpReputation?.IsHosting is { } hosting => hosting ? "是" : "否",
            ClaudeDamnCheckIds.IpRepBlacklist when _network.IpReputation?.BlacklistCount is { } count => $"{count:0.#} 项",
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

    private string Reading(CheckResult check, ClaudeDamnReport report, ClaudeDamnConfig config)
    {
        if (check.Status == CheckStatus.Skip) return NotProvided(check) ? check.Detail : "已关闭";
        if (IsStale(check)) return check.Evidence.GetValueOrDefault("collection_state") == "timeout"
            ? "本轮超时，上次结果已过期，请复检" : "本轮采集失败，上次结果已过期，请复检";
        if (!Available(check.Id)) return check.Detail;
        if (check.Evidence.ContainsKey("cross_check")) return check.Detail;
        var reputation = _network.IpReputation;
        return check.Id switch
        {
            ClaudeDamnCheckIds.ClaudeProcess => $"{report.ProtectedProcesses.Count} 个进程",
            ClaudeDamnCheckIds.DefaultRoute when _network.DestinationRoutes is { Count: > 0 } routes =>
                $"匹配 {routes.Count(route => route.Matches)}/{routes.Count} · 未知 {routes.Count(route => !route.Succeeded)}",
            ClaudeDamnCheckIds.ClaudeRouting when _network.ClaudeEgress is { } egress =>
                $"通过路由 {egress.Routes.Count(route => route.Status == CheckStatus.Ok)}/{egress.Routes.Count} · 连接记录 {egress.Flows.Count} 条",
            ClaudeDamnCheckIds.Timezone => $"{TimezoneDifference(check.ObservedAt ?? report.ObservedAt)} · {check.Detail}",
            ClaudeDamnCheckIds.IpConsistency => check.Detail,
            ClaudeDamnCheckIds.Dns when check.Evidence.ContainsKey("domain_target") => check.Detail,
            ClaudeDamnCheckIds.Dns => $"{_network.DnsServers.Count} 个 DNS · 解析地址 {Number(_network.ResolvedClaudeIps?.Count)} 个",
            ClaudeDamnCheckIds.Ipv6 when _network.PublicIpv6Routes is { } adapters => $"旁路网卡 {adapters.Count} 个 · IPv6 {(_network.HasIpv6 ? "启用" : "未启用")}",
            ClaudeDamnCheckIds.ActiveConnections when check.Status == CheckStatus.Fail => check.Detail,
            ClaudeDamnCheckIds.ActiveConnections => Connections,
            ClaudeDamnCheckIds.CliConnections or ClaudeDamnCheckIds.CliProcess => check.Detail,
            ClaudeDamnCheckIds.FirewallReadiness => FirewallRules,
            ClaudeDamnCheckIds.WebRtc when check.Evidence.TryGetValue("udp_ice", out var summary) => summary,
            ClaudeDamnCheckIds.WebRtc when StunTotal > 0 =>
                $"STUN {StunOk}/{StunTotal} · ICE 候选 {Number(_network.BrowserWebRtc?.Candidates.Count)}",
            ClaudeDamnCheckIds.IpRepScore when reputation?.Score is { } score && config.IpReputation is { } settings =>
                $"风险分 {score:0.#} · " + (settings.Threshold > 0 ? $"阈值 {settings.Threshold:0.#}" : "阈值关闭"),
            ClaudeDamnCheckIds.IpRepProxy when reputation is not null => FlagSummary(reputation),
            ClaudeDamnCheckIds.IpRepBlacklist when reputation?.BlacklistCount is { } count => $"命中 {count:0.#} 项",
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
