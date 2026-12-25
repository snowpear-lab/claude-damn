using System.Collections.ObjectModel;
using System.ComponentModel;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell.Pages;

internal enum StatusAction
{
    Check,
    Launch,
    Recover
}

internal sealed record StatusIssue(string Id, string Title, string Status, string Reading, string Source, Tone Tone, bool Blocking, bool First = false);

internal sealed record StatusMetric(string Title, string Value, string Caption, Tone Tone);

internal sealed record QualityRow(string Name, string Reading, double? Score, Tone Tone, int Weight)
{
    public string Points => Score is { } score ? $"{score * Weight / 100:0.#}/{Weight}" : $"—/{Weight}";
    public double Fraction => (Score ?? 0) / 100;
}

internal sealed class StatusIpQuality
{
    public static StatusIpQuality Waiting { get; } = new(null, null);
    public bool HasResult => Snapshot.HasResult;
    public string Address => Snapshot.Address;
    public string Status => Snapshot.Status;
    public string Risk => Snapshot.Risk;
    public Tone Tone => Tones.FromKey(Snapshot.ToneKey);
    public double? Score => Snapshot.QualityScore;
    public string Points => Score is { } score ? $"{score:0.#}" : "—";
    public string Caption => Score is null ? "暂无评分" : Coverage == 6 ? "综合分 / 100" : $"已核实 {Coverage}/6 项";
    /// <summary>Why the score is below the sum of the rows. Shown in front of the description.</summary>
    public string CapNotice => Snapshot.CapNotice;
    public string SourceDetails { get; }
    public string Confidence { get; }
    public string Description { get; }
    public string DetailCheckId { get; }
    public IReadOnlyList<QualityRow> Rows { get; }
    public IReadOnlyList<IpQualityScorePoint> History { get; }
    public bool HasTrend => History.Count > 1;
    public string TrendTitle => HasTrend ? $"最近 {History.Count} 次" : "分数趋势";
    public string Delta => HasTrend ? $"{History[^1].Score - History[^2].Score:+0.#;-0.#;0} 分" : "";
    public string TrendHint => History.Count == 0 ? "等待有效检测" : "下次采集后显示趋势";
    public string TrendDetails => string.Join(Environment.NewLine, History.Select(p => $"{p.ObservedAt.ToLocalTime():MM-dd HH:mm:ss}   {p.Score:0.#} 分"));
    private IpQualitySnapshot Snapshot { get; }
    private int Coverage => Rows.Count(row => row.Score.HasValue);

    public StatusIpQuality(MonitorSnapshot? monitor, IReadOnlyList<IpQualityScorePoint>? history)
    {
        Snapshot = monitor?.IpQuality ?? new(false, "等待出口 IP", "待检测", "—", "—", "—", "—",
            "完整检查后显示出口 IP 的质量分", "StatusUnknownBrush");
        QualityRow Row(string id, string name, string reading, double? score, int weight) =>
            new(name, reading, score, score is null ? Tone.Neutral : score == 0 ? Tone.Warn :
                Tones.FromKey(monitor!.ProtectionStatus(id).ToneKey), weight);
        Rows = [
            Row(ClaudeDamnCheckIds.IpRepScore, "最高风险分", Risk, Snapshot.ReputationQuality, IpQualitySnapshot.RiskWeight),
            Row(ClaudeDamnCheckIds.IpRepProxy, "代理 / VPN / Tor", Snapshot.Proxy, Snapshot.ProxyQuality, IpQualitySnapshot.ProxyWeight),
            Row(ClaudeDamnCheckIds.IpRepHosting, "机房地址", Snapshot.Hosting, Snapshot.HostingQuality, IpQualitySnapshot.HostingWeight),
            Row(ClaudeDamnCheckIds.IpRepBlacklist, "黑名单", Snapshot.Blacklist, Snapshot.BlacklistQuality, IpQualitySnapshot.BlacklistWeight),
            new("滥用与失陷", Snapshot.Abuse, Snapshot.AbuseQuality,
                Snapshot.AbuseQuality switch { null => Tone.Neutral, 100 => Tone.Ok, _ => Tone.Warn }, IpQualitySnapshot.AbuseWeight),
            new("48h 出口稳定性", Snapshot.Stability, Snapshot.StabilityQuality,
                Snapshot.StabilityQuality switch { null => Tone.Neutral, 100 => Tone.Ok, _ => Tone.Warn }, IpQualitySnapshot.StabilityWeight)
        ];
        var checks = monitor?.Rows.Select(row => row.Check).Where(check =>
            ClaudeDamnCheckIds.IpReputationIds.Contains(check.Id) && check.Status != CheckStatus.Skip).ToArray() ?? [];
        DetailCheckId = checks.FirstOrDefault()?.Id ?? monitor?.Rows.FirstOrDefault(row =>
            row.Check.Evidence.GetValueOrDefault("collection_state") == "not-provided" &&
            ClaudeDamnCheckIds.IpReputationIds.Contains(row.Check.Id))?.Check.Id ?? ClaudeDamnCheckIds.IpRepScore;
        var data = checks.Any(c => monitor!.ExpiredFor(c.Id)) || monitor?.ExpiredFor(ClaudeDamnCheckIds.EgressIp) == true
            ? null : checks.FirstOrDefault(c => c.Evidence.ContainsKey("cross_check"))?.Evidence;
        var comparison = data?.GetValueOrDefault("cross_check");
        Confidence = data?.GetValueOrDefault("可信度") ?? (Score == null ? "待核实" : "单源");
        var details = new List<string>();
        if (data != null)
            foreach (var key in new[] { "住宅属性", "IPQuery", "ProxyCheck", "IPLocate", "Spamhaus DROP", "SANS ISC" })
                if (data.TryGetValue(key, out var value)) details.Add($"{key}    {value}");
        if (data != null && !data.ContainsKey("SANS ISC")) details.Add("SANS ISC    历史报告未启用，可在设置中的「IP 信誉数据源」开启。");
        if (data == null) details.Add(Score == null ? Snapshot.Description : "单源查询，分项读数见上表。");
        if (Snapshot.StabilityQuality != null && monitor?.Rows.FirstOrDefault(r => r.Check.Id == ClaudeDamnCheckIds.IpConsistency)?.Check.ObservedAt is { } usageAt)
            details.Add($"本地出口采样    {usageAt.ToLocalTime():MM-dd HH:mm:ss} · 近 48 小时 {Snapshot.Stability}");
        details.Add("评分取最高有效风险分，代理和机房按任一来源命中计算。风险分越低越好。未核实项暂不得分。");
        details.Add($"分项合计后按最严重的问题封顶。代理、VPN、Tor、黑名单、失陷或滥用命中最高 {IpQualitySnapshot.HitCap} 分，机房地址最高 {IpQualitySnapshot.HostingCap} 分，住宅属性未确认最高 {IpQualitySnapshot.UnconfirmedCap} 分。");
        details.Add("失陷或滥用标记命中得 0 分，只有历史报告得 7.5 分，两项均未命中得 15 分。历史报告不代表确认滥用。");
        details.Add("近 48 小时只用一个出口且采样跨度满 24 小时得 10 分，未满时待核实。用过 2 个出口得 5 分，3 个及以上得 0 分。仅统计 Claude 运行时的采样。");
        SourceDetails = string.Join("\n", details);
        var prefix = (CapNotice.Length == 0 ? "" : "   ·   ") + (comparison is null ? "" : $"{comparison}   ·   ");
        if (monitor?.IpQualityPoint is not { } point)
        {
            History = [];
            Description = prefix + Snapshot.Description;
            return;
        }
        History = history?.LastOrDefault() == point ? history : [point];
        var cached = checks.Any(check => check.IsCached);
        var pending = Rows.Where(row => row.Score == null).Sum(row => row.Weight);
        Description = prefix + $"信誉{(cached ? "缓存" : "采集")} {point.ObservedAt.ToLocalTime():MM-dd HH:mm}" +
            (pending == 0 ? "   ·   6/6 项计分" : $"   ·   {pending} 分待核实");
    }
}

/// <summary>Everything the Status page shows, derived from one report. Pure, so it can be tested without WPF.</summary>
internal sealed record StatusView(
    string Title,
    string Detail,
    Tone Tone,
    StatusAction Action,
    string ActionText,
    string ExitCountry,
    string ExitIp,
    string ExitNetwork,
    string Freshness,
    IReadOnlyList<StatusIssue> Issues,
    string PassSummary,
    IReadOnlyList<StatusMetric> Metrics,
    string? TripReason)
{
    public Wpf.Ui.Controls.SymbolRegular Symbol => Tone switch
    {
        Tone.Ok => Wpf.Ui.Controls.SymbolRegular.ShieldCheckmark24,
        Tone.Error or Tone.Warn => Wpf.Ui.Controls.SymbolRegular.Warning24,
        _ => Wpf.Ui.Controls.SymbolRegular.Shield24
    };

    public string AddressLabel => ExitIp == "—" ? "等待获取出口" : ExitIp;
    public string NetworkLabel => string.Join("  ·  ", new[] { ExitCountry, ExitNetwork }.Where(value => value != "—"));
    public bool ShowFullCheck => Action != StatusAction.Check;
    public StatusIpQuality IpQuality { get; init; } = StatusIpQuality.Waiting;

    public static StatusView Compose(
        ClaudeDamnReport? report,
        MonitorSnapshot? monitor,
        BlockNotice? trip,
        bool ignoreWebRtc,
        string statusLine,
        IReadOnlyList<IpQualityScorePoint>? history = null,
        bool pendingExit = false)
    {
        var metrics = MonitorSnapshot.Metrics(monitor)
            .Select(metric => metric.Id == ClaudeDamnCheckIds.IpRepScore
                ? new StatusMetric("检查通过率", monitor?.PassRate ?? "—", monitor is null ? "等待检查" : $"通过 {monitor.Passed}/{monitor.Included} 项", Tone.Default)
                : new StatusMetric(metric.Title, metric.Value, metric.Caption, Tones.FromKey(metric.ToneKey)))
            .ToArray();
        var ipQuality = new StatusIpQuality(monitor, history);

        if (report is null || monitor is null)
        {
            return new StatusView(
                trip is null ? "正在检查" : TripTitle(trip),
                trip?.Summary ?? (string.IsNullOrWhiteSpace(statusLine) ? "首次检查完成后显示结论" : statusLine),
                trip is null ? Tone.Neutral : TripTone(trip),
                trip is null ? StatusAction.Check : StatusAction.Recover,
                trip is null ? "完整检查" : "检查并解除阻断",
                "—", "—", "—", "等待检查",
                Array.Empty<StatusIssue>(), string.Empty, metrics, trip?.Reason) { IpQuality = ipQuality };
        }

        var network = report.Network;
        var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(report, trip is not null, ignoreWebRtc);
        var issues = monitor.Rows
            .Where(row => row.IsIssue && !(ignoreWebRtc && row.Check.Id == ClaudeDamnCheckIds.WebRtc && row.Check.Status == CheckStatus.Unknown))
            .OrderByDescending(row => row.Check.Blocking)
            .ThenBy(row => row.Check.Status switch { CheckStatus.Fail => 0, CheckStatus.Unknown => 1, _ => 2 })
            .Select((row, index) => new StatusIssue(
                row.Check.Id,
                row.Check.Title,
                CheckLabels.Status(row.Check.Status),
                row.Reading,
                row.Source,
                row.Check.Status switch
                {
                    CheckStatus.Fail => Tone.Error,
                    CheckStatus.Warn => Tone.Warn,
                    _ => Tone.Neutral
                },
                row.Check.Blocking && row.Check.Status != CheckStatus.Warn,
                index == 0))
            .ToArray();

        string title;
        string detail;
        Tone tone;
        StatusAction action;
        if (trip is not null)
        {
            title = TripTitle(trip);
            detail = trip.Summary;
            tone = TripTone(trip);
            action = StatusAction.Recover;
        }
        else if (gate.Allowed)
        {
            var warnings = issues.Count(issue => !issue.Blocking);
            title = "可以启动 Claude";
            detail = warnings == 0 ? "所有阻断项均已通过" : $"阻断项均已通过，另有 {warnings} 项提示";
            tone = Tone.Ok;
            action = StatusAction.Launch;
        }
        else
        {
            var hasFail = ProtectionPolicyEvaluator.HasEffectiveUiStatus(report, CheckStatus.Fail, ignoreWebRtc);
            title = hasFail ? "存在风险，暂不能启动" : "尚未确认，暂不能启动";
            detail = gate.Reason.Replace("（Fail）", "未通过").Replace("（Unknown）", "未验证");
            tone = hasFail ? Tone.Error : Tone.Warn;
            action = StatusAction.Check;
        }

        var freshness = monitor.TimedOut
            ? $"上轮检查超时 · {report.ObservedAt.ToLocalTime():HH:mm:ss}"
            : $"{report.ObservedAt.ToLocalTime():HH:mm:ss} 检查 · 用时 {monitor.Duration}";
        if (monitor.Expired > 0) freshness += $" · {monitor.Expired} 项证据已过期";

        return new StatusView(
            title,
            detail,
            tone,
            action,
            action switch
            {
                StatusAction.Launch => "安全启动 Claude",
                StatusAction.Recover => "检查并解除阻断",
                _ => pendingExit ? "确认新出口" : "重新完整检查"
            },
            Blank(network.ExitCountry),
            Blank(network.ExitIp),
            string.Join(" · ", new[] { network.AsnOrg, network.AsnType }.Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } asn ? asn : "—",
            freshness,
            issues,
            $"{monitor.Passed}/{monitor.Included} 项通过",
            metrics,
            trip?.Reason) { IpQuality = ipQuality };
    }

    private static string TripTitle(BlockNotice trip) => trip.Unconfirmed ? "阻断未确认" : "已阻断";

    private static Tone TripTone(BlockNotice trip) => trip.Unconfirmed ? Tone.Error : Tone.Warn;

    private static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}

internal sealed partial class StatusViewModel : ObservableObject, IDisposable
{
    private readonly ProtectionCoordinator _coordinator;
    private readonly Action<string> _openCheck;

    [ObservableProperty]
    private StatusView _view;

    /// <param name="openCheck">Shows one check on the Checks page.</param>
    public StatusViewModel(ProtectionCoordinator coordinator, Action<string>? openCheck = null)
    {
        _coordinator = coordinator;
        _openCheck = openCheck ?? (_ => { });
        _view = ComposeNow();
        OnViewChanged(_view);
        coordinator.State.PropertyChanged += State_PropertyChanged;
    }

    public ObservableCollection<StatusIssue> Issues { get; } = new();

    internal ProtectionCoordinator Coordinator => _coordinator;
    public AppState State => _coordinator.State;
    public ProtectionOverview Overview { get; private set; } = null!;
    internal event Action? OpenCliSetup;

    public bool HasIssues => Issues.Count > 0;

    public string IssueCountText => Issues.Count > 0 ? $"  {Issues.Count}" : string.Empty;

    public bool AllPassed => View.Issues.Count == 0 && _coordinator.State.Presented is not null;

    public bool HasTrip => !string.IsNullOrWhiteSpace(View.TripReason);

    private bool Idle => !_coordinator.State.IsBusy && !_coordinator.State.Exiting;

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task PrimaryAsync() => View.Action switch
    {
        StatusAction.Launch => _coordinator.LaunchClaudeAsync(),
        StatusAction.Recover => _coordinator.RecoverAsync(),
        _ => _coordinator.FullCheckAsync()
    };

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task CliAsync()
    {
        if (State.CliBlocked) return _coordinator.RecoverCliAsync();
        if (Overview.Cli.CanLaunch) return _coordinator.LaunchT3CodeAsync();
        if (State.Config.ProtectCli) return _coordinator.FullCheckAsync();
        OpenCliSetup?.Invoke();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void OpenCheck(StatusIssue? issue)
    {
        if (issue is not null) _openCheck(issue.Id);
    }

    [RelayCommand(CanExecute = nameof(CanOpenIpQuality))]
    private void OpenIpQuality() => _openCheck(View.IpQuality.DetailCheckId);

    private bool CanOpenIpQuality() => View.IpQuality.HasResult;

    private bool CanRefreshIp() => Idle && State.Config.IpReputation != null &&
        ClaudeDamnCheckIds.IpReputationIds.Any(id => !State.Config.IsCheckDisabled(id));

    [RelayCommand(CanExecute = nameof(CanRefreshIp))]
    private Task RefreshIpAsync() => _coordinator.RetestAsync(ClaudeDamnCheckIds.IpReputationIds.First(id => !State.Config.IsCheckDisabled(id)));

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task FullCheckAsync() => _coordinator.FullCheckAsync();

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task RetestAsync(StatusIssue? issue) => issue is null ? Task.CompletedTask : _coordinator.RetestAsync(issue.Id);

    public void Dispose() => _coordinator.State.PropertyChanged -= State_PropertyChanged;

    partial void OnViewChanged(StatusView value)
    {
        Overview = ProtectionOverview.Compose(State, value);
        OnPropertyChanged(nameof(Overview));
        Issues.Clear();
        foreach (var issue in value.Issues) Issues.Add(issue);
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(IssueCountText));
        OnPropertyChanged(nameof(AllPassed));
        OnPropertyChanged(nameof(HasTrip));
        PrimaryCommand.NotifyCanExecuteChanged();
        OpenIpQualityCommand.NotifyCanExecuteChanged();
        RefreshIpCommand.NotifyCanExecuteChanged();
    }

    private StatusView ComposeNow()
    {
        var state = _coordinator.State;
        return StatusView.Compose(state.Presented, state.Monitor, state.Trip, state.IgnoreWebRtc, state.StatusLine, state.IpQualityHistory,
            ProtectionPolicyEvaluator.PendingExit(state.Config, state.Presented?.Network.IndependentGateway) is not null);
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.RenderRevision):
            case nameof(AppState.Trip):
            case nameof(AppState.CliTrip):
            case nameof(AppState.Config):
            case nameof(AppState.GatewayWaiting):
            case nameof(AppState.T3SignedOut):
            case nameof(AppState.IgnoreWebRtc):
                View = ComposeNow();
                break;
            case nameof(AppState.StatusLine) when _coordinator.State.Presented is null:
                View = ComposeNow();
                break;
            case nameof(AppState.IsBusy):
            case nameof(AppState.Exiting):
                PrimaryCommand.NotifyCanExecuteChanged();
                CliCommand.NotifyCanExecuteChanged();
                RefreshIpCommand.NotifyCanExecuteChanged();
                FullCheckCommand.NotifyCanExecuteChanged();
                RetestCommand.NotifyCanExecuteChanged();
                break;
        }
    }
}
