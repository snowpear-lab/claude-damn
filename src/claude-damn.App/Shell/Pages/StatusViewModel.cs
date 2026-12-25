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

    public static StatusView Compose(
        ClaudeDamnReport? report,
        MonitorSnapshot? monitor,
        BlockNotice? trip,
        bool ignoreWebRtc,
        string statusLine,
        bool pendingExit = false)
    {
        var metrics = MonitorSnapshot.Metrics(monitor)
            .Select(metric => new StatusMetric(metric.Title, metric.Value, metric.Caption, Tones.FromKey(metric.ToneKey)))
            .ToArray();

        if (report is null || monitor is null)
        {
            return new StatusView(
                trip is null ? "正在检查" : TripTitle(trip),
                trip?.Summary ?? (string.IsNullOrWhiteSpace(statusLine) ? "首次检查完成后显示结论" : statusLine),
                trip is null ? Tone.Neutral : TripTone(trip),
                trip is null ? StatusAction.Check : StatusAction.Recover,
                trip is null ? "完整检查" : "检查并解除阻断",
                "—", "—", "—", "等待检查",
                Array.Empty<StatusIssue>(), string.Empty, metrics, trip?.Reason);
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
                CheckLabels.Status(row.Check),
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
            trip?.Reason);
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

    private IEnumerable<string> ReputationIds => State.Config.IpReputation is null
        ? [] : ClaudeDamnCheckIds.IpReputationIds.Where(id => !State.Config.IsCheckDisabled(id));

    /// <summary>False when the user cleared the data source or turned every reputation check off.</summary>
    public bool OffersIpQuality => ReputationIds.Any();

    /// <summary>The only place on this page that sends the exit IP to the reputation sources.</summary>
    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task CheckIpQualityAsync()
    {
        if (ReputationIds.FirstOrDefault() is not { } id || !await _coordinator.RetestAsync(id)) return;
        var issue = State.Monitor?.Rows.FirstOrDefault(row => row.IsIssue && ReputationIds.Contains(row.Check.Id));
        _openCheck(issue?.Check.Id ?? id);
    }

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
        OnPropertyChanged(nameof(OffersIpQuality));
    }

    private StatusView ComposeNow()
    {
        var state = _coordinator.State;
        return StatusView.Compose(state.Presented, state.Monitor, state.Trip, state.IgnoreWebRtc, state.StatusLine,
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
                CheckIpQualityCommand.NotifyCanExecuteChanged();
                FullCheckCommand.NotifyCanExecuteChanged();
                RetestCommand.NotifyCanExecuteChanged();
                break;
        }
    }
}
