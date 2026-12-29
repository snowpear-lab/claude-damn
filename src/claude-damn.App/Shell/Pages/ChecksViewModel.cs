using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell.Pages;

internal sealed record CheckFilterOption(CheckFilter Filter, string Title, int? Count, Tone Tone, bool IsSelected)
{
    public string CountText => Count?.ToString() ?? string.Empty;
}

internal sealed partial class CheckItem(string id, string title, string status, string reading, Tone tone, bool blocking, string group)
    : ObservableObject
{
    public string Id { get; } = id;
    public string Group { get; } = group;
    [ObservableProperty] private string _title = title;
    [ObservableProperty] private string _status = status;
    [ObservableProperty] private string _reading = reading;
    [ObservableProperty] private Tone _tone = tone;
    [ObservableProperty] private bool _blocking = blocking;

    public void UpdateFrom(CheckItem next)
    {
        Title = next.Title;
        Status = next.Status;
        Reading = next.Reading;
        Tone = next.Tone;
        Blocking = next.Blocking;
    }
}

internal sealed record CheckFact(string Label, string Value);

internal sealed record CheckDetail(
    string Id,
    string Title,
    string Status,
    Tone Tone,
    bool Blocking,
    string Reading,
    string Source,
    string Evidence,
    IReadOnlyList<CheckFact> Facts,
    string Advice,
    string RetestText)
{
    public bool HasAdvice => Advice.Length != 0;
    public bool HasFacts => Facts.Count != 0;
    public string ClipboardText => $"{Title} · {Status}\n{Reading}\n{Source}\n\n{Evidence}";
}

internal sealed record SegmentOption(string Key, string Title, bool IsSelected);

internal sealed record LiveEvidence(
    string Wfp,
    string Coverage,
    string UdpStatus,
    Tone UdpTone,
    string WebRtcStatus,
    Tone WebRtcTone,
    string WebRtcSummary,
    string WebRtcLines,
    string Connections,
    string Timezone,
    string TimezoneStatus,
    Tone TimezoneTone,
    string Locale)
{
    public bool HasWebRtcLines => WebRtcLines.Length > 0;

    public static LiveEvidence Empty { get; } = new(
        "等待首轮检查", "等待首轮检查", "未采集", Tone.Neutral, "未采集", Tone.Neutral,
        "等待 STUN 和 ICE 检测", string.Empty, "未采集", "出口时区检测中", "系统时区检测中", Tone.Neutral, "地区格式检测中");
}

/// <summary>What the Checks page shows. Pure functions over a report, so they can be tested without WPF.</summary>
internal static class ChecksComposer
{
    public const string OtherGroup = "其他";

    public static IReadOnlyList<CheckFilterOption> Filters(MonitorSnapshot? monitor, CheckFilter selected) =>
        CheckFilter.Options
            .Select(filter => new CheckFilterOption(
                filter,
                filter == CheckFilter.Issues ? "需处理" : filter.Title,
                monitor is null ? null : filter == CheckFilter.All ? monitor.Rows.Count : monitor.Rows.Count(filter.Matches),
                filter.Status is { } status ? CheckLabels.Tone(status) : Tone.Default,
                filter == selected))
            .Where(option => option.Filter.Status != CheckStatus.Skip || option.Count > 0 || option.IsSelected)
            .ToArray();

    /// <summary>Visible rows in catalog order, grouped by layer, plus the row to select.</summary>
    public static (IReadOnlyList<CheckItem> Items, string? SelectedId, string Summary, string Empty) Items(
        MonitorSnapshot? monitor, CheckFilter filter, string? selectedId, string emptyMessage)
    {
        if (monitor is null) return (Array.Empty<CheckItem>(), null, "等待首轮检查", emptyMessage);
        var (rows, selected, summary, empty) = monitor.SelectRows(filter, selectedId);
        var order = CheckCatalog.Sections
            .SelectMany((section, sectionIndex) => section.Checks.Select((check, index) => (check.Id, section.Title, Rank: sectionIndex * 100 + index)))
            .ToDictionary(entry => entry.Id, entry => (entry.Title, entry.Rank), StringComparer.OrdinalIgnoreCase);
        order[ClaudeDamnCheckIds.LiveRoutes] = ("应用与防护", 149);
        order[ClaudeDamnCheckIds.CliProcess] = ("T3 Code · Claude CLI", 150);
        order[ClaudeDamnCheckIds.CliConnections] = ("T3 Code · Claude CLI", 151);
        var items = rows
            .Select((row, index) => order.TryGetValue(row.Check.Id, out var place)
                ? (Row: row, Group: place.Title, Rank: place.Rank)
                : (Row: row, Group: OtherGroup, Rank: 10_000 + index))
            .OrderBy(entry => entry.Rank)
            .Select(entry => new CheckItem(
                entry.Row.Check.Id,
                entry.Row.Check.Title,
                CheckLabels.Status(entry.Row.Check),
                entry.Row.Reading,
                CheckLabels.Tone(entry.Row.Check.Status),
                entry.Row.Check.Blocking,
                entry.Group))
            .ToArray();
        return (items, selected?.Check.Id, summary, empty);
    }

    public static CheckDetail? Detail(MonitorSnapshot? monitor, ClaudeDamnReport? report, ClaudeDamnConfig config, string? id)
    {
        if (monitor is null || id is null) return null;
        var row = monitor.Rows.FirstOrDefault(candidate => string.Equals(candidate.Check.Id, id, StringComparison.OrdinalIgnoreCase));
        if (row is null) return null;
        var evidence = UiPresentationState.FormatCheckEvidence(row.Check);
        if (row.Check.Id == ClaudeDamnCheckIds.ClaudeRouting && report?.Network.ClaudeEgress is { } egress &&
            !row.Check.Evidence.ContainsKey("stale"))
            evidence += "\n\n" + RoutingPresentation.Details(egress, config.ExpectedExitIp);
        return new CheckDetail(
            row.Check.Id,
            row.Check.Title,
            CheckLabels.Status(row.Check),
            CheckLabels.Tone(row.Check.Status),
            row.Check.Blocking,
            row.Reading,
            row.Source,
            evidence,
            Facts(row.Check, config, report?.Network.IndependentGateway?.Dns),
            Advice(row.Check),
            row.Check.NotQueried ? "检测" : "复检");
    }

    private static IReadOnlyList<CheckFact> Facts(CheckResult check, ClaudeDamnConfig config, DnsWatch? dns)
    {
        if (check.Status == CheckStatus.Skip || check.Evidence.ContainsKey("stale") ||
            check.Evidence.ContainsKey("blocked_by")) return [];

        var facts = new List<CheckFact>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) facts.Add(new(label, value));
        }
        void Field(string key, string label)
        {
            var value = check.Evidence.GetValueOrDefault(key);
            Add(label, value switch { "true" or "True" => "是", "false" or "False" => "否", "unknown" => "未知", _ => value });
        }

        if (check.Id == ClaudeDamnCheckIds.EgressIp)
        {
            Field("ip", "当前出口");
            Add("指定出口", config.ExpectedExitIp);
            Field("exit_allowlist", "出口白名单");
            Field("country", "当前地区");
            Add("目标地区", config.ExpectedExitCountry);
            Field("source", "查询来源");
        }
        else if (check.Id == ClaudeDamnCheckIds.IpConsistency)
        {
            Field("ip", "当前出口");
            Field("previous_ip", "上次使用");
            Field("drift_48h", "48 小时出口数");
            Add("统计范围", "仅在 Claude 运行时记录");
        }
        else if (check.Id == ClaudeDamnCheckIds.LiveRoutes)
        {
            Add("核验来源", check.Evidence.GetValueOrDefault("controller_mode") switch
            {
                "gateway" => "独立网关", "rule" => "Mihomo 规则模式", "global" => "Mihomo 全局模式", _ => null
            });
            Field("telemetry_enabled", "阻断桌面上报");
            Field("analytics_enabled", "阻断分析服务");
            Field("analytics_blocked", "分析服务拦截次数");
            Field("code_active", "Desktop 内 Claude Code 遥测连接");
            Field("code_blocked", "Desktop 内 Claude Code 遥测拦截次数");
            Field("cli_active", "独立 CLI 遥测连接");
            Field("cli_blocked", "独立 CLI 遥测拦截次数");
            Field("gateway_blocked", "本次会话拦截次数");
            Field("sentry", "Sentry 连接");
            Field("desktop_ingest", "其中桌面上报域名");
            Field("analytics", "分析服务连接");
            Field("datadog", "Datadog");
            Field("segment", "Segment");
            Field("statsig", "Statsig");
        }
        else if (check.Id == ClaudeDamnCheckIds.DnsLeak)
        {
            foreach (var group in (dns?.Lookups ?? []).GroupBy(lookup => DnsWatch.IsClaude(config, lookup.Host)).OrderByDescending(g => g.Key))
            {
                if (!group.Key) Field("dns_others", "关于其他域名");
                foreach (var lookup in group) Add(group.Key ? "Claude 域名" : "其他域名", $"{lookup.Name}\n{lookup.Describe()}");
            }
            Field("dns_since", "监听开始");
            Field("dns_scope", "统计范围");
        }
        else if (check.Id == ClaudeDamnCheckIds.TcpOnlyPolicy)
        {
            var gateway = check.Evidence.GetValueOrDefault("udp_source") == "gateway-wfp";
            Add("核验来源", gateway ? "独立网关 WFP 规则" : "Windows 防火墙 UDP 阻断规则");
            Field("enabled", "启用额外规则");
            Field("verification", "核验范围");
        }
        else if (check.Id == ClaudeDamnCheckIds.WebRtc && check.Evidence.GetValueOrDefault("udp_source") == "gateway-wfp")
        {
            Add("核验来源", "独立网关 WFP 规则");
            Field("verification", "核验范围");
        }
        else if (ClaudeDamnCheckIds.IpReputationIds.Contains(check.Id))
        {
            Field("cross_check", "交叉验证");
            foreach (var provider in new[] { "可信度", "住宅属性", "IPQuery", "ProxyCheck", "IPLocate", "Spamhaus DROP", "SANS ISC" })
                Field(provider, provider);
            if (check.Id == ClaudeDamnCheckIds.IpRepScore && config.IpReputation is { Threshold: > 0 })
                Field("threshold", "风险阈值");
        }
        else
        {
            if (ClaudeDamnCheckIds.IsCli(check.Id)) Add("防护范围", "Claude CLI（含 T3 Code）");
            else if (config.ProtectCli && ClaudeDamnReport.IsCliOwn(check)) Add("防护范围", "Claude Desktop 及内置 Code");
            Field("count", "进程数量");
            Field("total", "TCP 连接数");
            Field("internal_pairs", "已核实的内部连接");
            Field("unexpected_count", "异常连接数");
            Field("client", "代理客户端");
            Field("adapter", "网络适配器");
            Field("gateway", "默认网关");
            Field("gateway_ready", "网关就绪");
            Field("servers", "DNS 服务器");
            Field("domain_target", "探测域名");
            Field("domain_path", "连接方式");
            Field("domain_response", "网站响应");
            Field("dns_scope", "核验范围");
            Field("exit_ipv6", "IPv6 出口");
            Field("current_win", "系统时区");
            Field("exit_win", "出口时区");
            Field("current", "当前区域");
            Field("expected", "预期区域");
            Field("org", "网络运营商");
            Field("language", "客户端语言");
            Field("active_rules", "生效规则数");
            Field("udp_bound_endpoints", "UDP 绑定数");
            Field("statuses", "域名响应");
        }
        return facts;
    }

    private static string Advice(CheckResult check)
    {
        if (check.Status is CheckStatus.Skip or CheckStatus.Ok) return "";
        if (check.Evidence.ContainsKey("stale")) return "上次结果已过期，请重新执行完整检查。";
        if (check.Evidence.ContainsKey("blocked_by")) return "先处理未通过的前置检查，再执行完整检查。";
        if (check.Evidence.TryGetValue("next_step", out var hint) && !string.IsNullOrWhiteSpace(hint)) return hint;
        if (ClaudeDamnCheckIds.IpReputationIds.Contains(check.Id))
            return check.Evidence.GetValueOrDefault("cross_check")?.Contains("有分歧") == true
                ? "各来源的判断有分歧，请对照下方读数自行判断。结果仅作提示，不影响防护和启动。"
                : "结果仅作提示，不影响防护和启动。查询失败或缺少读数时，请核对设置中的 IP 信誉数据源。";
        return check.Id switch
        {
            ClaudeDamnCheckIds.IpConsistency => "请核对运行期间使用的节点。如需限定可用出口，可在设置的「出口与地区」中启用出口 IP 白名单。",
            ClaudeDamnCheckIds.CliProcess => "请确认管理员助手已更新，T3 Code 使用的 Claude CLI 安装在受支持的位置。",
            ClaudeDamnCheckIds.CliConnections => "请核对 T3 Code 的 Claude 代理变量，并关闭连接其他本机端口的工具。复检后在首页恢复 CLI。",
            ClaudeDamnCheckIds.EgressIp => "请核对代理节点与设置中的目标地区、指定出口 IP。确认连接后重新检查。",
            ClaudeDamnCheckIds.ProxyClient or ClaudeDamnCheckIds.VpnAdapter => "请确认代理客户端正在运行，并核对当前代理模式和网卡设置。",
            ClaudeDamnCheckIds.DefaultRoute or ClaudeDamnCheckIds.ClaudeRouting => "请核对流量路径和出口配置。使用独立网关时，可在首页运行完整检查。",
            ClaudeDamnCheckIds.Dns or ClaudeDamnCheckIds.ClaudeDomains => "请检查 DNS 解析与代理分流规则，确认目标域名可达后复检。",
            ClaudeDamnCheckIds.Timezone or ClaudeDamnCheckIds.Locale => "请对照出口地区与系统区域设置。地区格式可在「设置 → 出口与地区」中同步。",
            ClaudeDamnCheckIds.HelperService or ClaudeDamnCheckIds.WfpPolicy => "请确认管理员助手已连接，再运行完整检查以核验防护策略。",
            _ => "请根据检测结果核对当前环境，调整后点击复检。"
        };
    }

    public static LiveEvidence Live(AppState state, DateTimeOffset now)
    {
        if (state.Presented is not { } report || state.Monitor is not { } monitor) return LiveEvidence.Empty;
        var network = report.Network;

        var wfpState = monitor.ExpiredFor(ClaudeDamnCheckIds.WfpPolicy) ? "stale" : network.WfpPolicyState;
        var wfp = string.IsNullOrWhiteSpace(network.WfpPolicyDetail)
            ? $"WFP 状态：{wfpState} · {monitor.FirewallRules}"
            : $"{network.WfpPolicyDetail} · {monitor.FirewallRules}";

        var coverage = RoutingPresentation.Coverage(state.Config, report, now);
        if (!state.RouteNotificationsActive) coverage += "\n路由监听不可用，使用定时巡检";

        var udp = monitor.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy);
        var webRtc = monitor.ProtectionStatus(ClaudeDamnCheckIds.WebRtc);

        var connections = monitor.TcpCount is null
            ? monitor.Caption(ClaudeDamnCheckIds.ActiveConnections, "未采集")
            : string.Join(Environment.NewLine, network.ActiveConnections.Prepend(monitor.Connections));
        if (report.Cli is { } cli)
        {
            var cliConnections = monitor.ExpiredFor(ClaudeDamnCheckIds.CliConnections) ||
                cli.Network.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.ActiveConnections)?.Succeeded != true
                ? "未核验" : string.Join(Environment.NewLine, cli.Network.ActiveConnections.Prepend(
                    $"TCP {cli.Network.ActiveConnections.Count} 条 · UDP 绑定 {cli.Network.UdpEndpoints?.Count ?? 0} 个"));
            connections = $"Desktop  ·  {connections}\n\nClaude CLI  ·  {cliConnections}";
        }
        var audit = SettingsService.CurrentTelemetryAudit(report);
        if (audit?.MatchesTelemetryMode(state.Config) == true)
            connections = audit.Summary + Environment.NewLine + connections;

        var timezone = state.Config.IndependentGatewayEnabled && !state.Config.SyncExitTimezone
            ? "独立网关时区同步已关闭"
            : string.IsNullOrWhiteSpace(network.ExitWindowsTimezone)
                ? "未取得出口时区"
                : $"{network.ExitTimezone} → {network.ExitWindowsTimezone}";
        var (timezoneStatus, timezoneTone) = state.TimezoneStatus is { } explicitStatus
            ? (explicitStatus, Tone.Neutral)
            : string.IsNullOrWhiteSpace(state.TimezoneError)
                ? ($"系统：{network.CurrentWindowsTimezone}", Tone.Neutral)
                : (state.TimezoneError, Tone.Warn);
        var locale = string.IsNullOrWhiteSpace(network.CurrentLocale)
            ? "地区格式：未读取"
            : $"系统 Locale：{network.CurrentLocale}" +
              (string.IsNullOrWhiteSpace(network.ExpectedLocale) ? string.Empty : $"（目标 {network.ExpectedLocale}）");

        return new LiveEvidence(
            wfp,
            coverage,
            udp.Text,
            Tones.FromKey(udp.ToneKey),
            webRtc.Text,
            Tones.FromKey(webRtc.ToneKey),
            monitor.WebRtcSummary,
            monitor.HasWebRtcData ? string.Join(Environment.NewLine, EvidenceText.WebRtcLines(report)) : string.Empty,
            connections,
            timezone,
            timezoneStatus,
            timezoneTone,
            locale);
    }
}

internal sealed partial class ChecksViewModel : ObservableObject, IDisposable
{
    private static readonly (int Days, string Title)[] HistoryRangeOptions = [(1, "24 小时"), (7, "7 天"), (30, "30 天")];

    private readonly ProtectionCoordinator _coordinator;
    private readonly ObservableCollection<CheckItem> _items = new();
    private CheckFilter _filter = CheckFilter.All;
    private string? _selectedId;
    private bool _updating;
    private int _historyDays = 1;

    [ObservableProperty] private IReadOnlyList<CheckFilterOption> _filters = Array.Empty<CheckFilterOption>();
    [ObservableProperty] private CheckItem? _selectedItem;
    [ObservableProperty] private CheckDetail? _detail;
    [ObservableProperty] private string _summary = string.Empty;
    [ObservableProperty] private string _emptyMessage = string.Empty;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _isLiveTab;
    [ObservableProperty] private IReadOnlyList<SegmentOption> _evidenceTabs = Array.Empty<SegmentOption>();
    [ObservableProperty] private LiveEvidence _live = LiveEvidence.Empty;
    [ObservableProperty] private IReadOnlyList<SegmentOption> _historyRanges = Array.Empty<SegmentOption>();
    [ObservableProperty] private string _historySummary = string.Empty;
    [ObservableProperty] private string _historyText = string.Empty;
    [ObservableProperty] private string _copyHint = string.Empty;

    public ChecksViewModel(ProtectionCoordinator coordinator)
    {
        _coordinator = coordinator;
        var view = new ListCollectionView(_items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CheckItem.Group)));
        Items = view;
        RebuildList();
        RefreshLive();
        RefreshHistory();
        RefreshTabs();
        coordinator.State.PropertyChanged += State_PropertyChanged;
    }

    public ICollectionView Items { get; }
    public event Action<CheckItem>? RevealSelection;

    public bool HasDetail => Detail is not null;

    public bool IgnoreWebRtc
    {
        get => _coordinator.State.IgnoreWebRtc;
        set
        {
            if (value == _coordinator.State.IgnoreWebRtc) return;
            _ = _coordinator.SetIgnoreWebRtcAsync(value);
        }
    }

    public bool Idle => !_coordinator.State.IsBusy && !_coordinator.State.Exiting;

    /// <summary>Shows one check: switches to 全部 when the current filter hides it.</summary>
    public void Select(string id)
    {
        _selectedId = id;
        if (_coordinator.State.Monitor is { } monitor &&
            !monitor.SelectRows(_filter, id).Rows.Any(row => string.Equals(row.Check.Id, id, StringComparison.OrdinalIgnoreCase)))
            _filter = CheckFilter.All;
        IsLiveTab = false;
        RebuildList(revealSelection: true);
    }

    [RelayCommand]
    private void SelectFilter(CheckFilterOption? option)
    {
        if (option is null || option.Filter == _filter) return;
        _filter = option.Filter;
        RebuildList(revealSelection: true);
    }

    [RelayCommand]
    private void SelectTab(SegmentOption? option)
    {
        if (option is not null) IsLiveTab = option.Key == "live";
    }

    [RelayCommand]
    private void SelectHistoryRange(SegmentOption? option)
    {
        if (option is null || !int.TryParse(option.Key, out var days) || days == _historyDays) return;
        _historyDays = days;
        RefreshHistory();
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task FullCheckAsync() => _coordinator.FullCheckAsync();

    [RelayCommand(CanExecute = nameof(CanRetest))]
    private Task RetestAsync() => Detail is { } detail ? _coordinator.RetestAsync(detail.Id) : Task.CompletedTask;

    private bool CanRetest() => Idle && Detail is not null;

    [RelayCommand]
    private void Copy()
    {
        if (Detail is null) return;
        try
        {
            System.Windows.Clipboard.SetText(UiText.Show(Detail.ClipboardText));
            CopyHint = $"已复制 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            CopyHint = $"复制失败：{ex.Message}";
        }
    }

    public void Dispose() => _coordinator.State.PropertyChanged -= State_PropertyChanged;

    partial void OnSelectedItemChanged(CheckItem? value)
    {
        if (_updating || value is null) return;
        _selectedId = value.Id;
        RefreshDetail();
    }

    partial void OnDetailChanged(CheckDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        RetestCommand.NotifyCanExecuteChanged();
        CopyHint = string.Empty;
    }

    partial void OnIsLiveTabChanged(bool value) => RefreshTabs();

    private void RebuildList(bool revealSelection = false)
    {
        var state = _coordinator.State;
        var (items, selectedId, summary, empty) = ChecksComposer.Items(state.Monitor, _filter, _selectedId, state.EmptyChecksMessage);
        _updating = true;
        try
        {
            // Keep the list containers and keyboard focus while readings change.
            if (_items.Count == items.Count && _items.Zip(items).All(pair =>
                    pair.First.Id == pair.Second.Id && pair.First.Group == pair.Second.Group))
            {
                for (var i = 0; i < items.Count; i++) _items[i].UpdateFrom(items[i]);
            }
            else
            {
                _items.Clear();
                foreach (var item in items) _items.Add(item);
            }
            _selectedId = selectedId ?? _selectedId;
            SelectedItem = _items.FirstOrDefault(item => item.Id == selectedId);
        }
        finally
        {
            _updating = false;
        }

        Filters = ChecksComposer.Filters(state.Monitor, _filter);
        Summary = summary;
        EmptyMessage = empty;
        IsEmpty = items.Count == 0;
        RefreshDetail();
        if (revealSelection && SelectedItem is { } selected) RevealSelection?.Invoke(selected);
    }

    private void RefreshDetail()
    {
        var state = _coordinator.State;
        Detail = SelectedItem is null ? null : ChecksComposer.Detail(state.Monitor, state.Presented, state.Config, _selectedId);
    }

    private void RefreshLive() => Live = ChecksComposer.Live(_coordinator.State, DateTimeOffset.UtcNow);

    private void RefreshHistory()
    {
        var (events, summary) = _coordinator.NetworkHistoryFor(_historyDays);
        HistorySummary = summary;
        HistoryText = events.Count == 0 ? "暂无网络事件" : string.Join(Environment.NewLine, events.Take(100));
        HistoryRanges = HistoryRangeOptions
            .Select(range => new SegmentOption(range.Days.ToString(), range.Title, range.Days == _historyDays))
            .ToArray();
    }

    private void RefreshTabs() => EvidenceTabs =
    [
        new SegmentOption("detail", "判定依据", !IsLiveTab),
        new SegmentOption("live", "实时证据", IsLiveTab)
    ];

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.RenderRevision):
                RebuildList();
                RefreshLive();
                break;
            case nameof(AppState.EmptyChecksMessage) when _coordinator.State.Monitor is null:
                RebuildList();
                break;
            case nameof(AppState.TimezoneStatus):
            case nameof(AppState.TimezoneError):
            case nameof(AppState.RouteNotificationsActive):
            case nameof(AppState.Config):
                RefreshLive();
                break;
            case nameof(AppState.NetworkEventRevision):
                RefreshHistory();
                break;
            case nameof(AppState.IgnoreWebRtc):
                OnPropertyChanged(nameof(IgnoreWebRtc));
                break;
            case nameof(AppState.IsBusy):
            case nameof(AppState.Exiting):
                OnPropertyChanged(nameof(Idle));
                FullCheckCommand.NotifyCanExecuteChanged();
                RetestCommand.NotifyCanExecuteChanged();
                break;
        }
    }
}
