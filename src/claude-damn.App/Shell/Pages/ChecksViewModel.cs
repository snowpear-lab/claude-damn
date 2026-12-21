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

internal sealed record CheckDetail(
    string Id,
    string Title,
    string Status,
    Tone Tone,
    bool Blocking,
    string Reading,
    string Source,
    string Evidence)
{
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
        var items = rows
            .Select((row, index) => order.TryGetValue(row.Check.Id, out var place)
                ? (Row: row, Group: place.Title, Rank: place.Rank)
                : (Row: row, Group: OtherGroup, Rank: 10_000 + index))
            .OrderBy(entry => entry.Rank)
            .Select(entry => new CheckItem(
                entry.Row.Check.Id,
                entry.Row.Check.Title,
                CheckLabels.Status(entry.Row.Check.Status),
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
            CheckLabels.Status(row.Check.Status),
            CheckLabels.Tone(row.Check.Status),
            row.Check.Blocking,
            row.Reading,
            row.Source,
            evidence);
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
        var audit = SettingsService.CurrentTelemetryAudit(report);
        if (audit is not null && audit.TelemetryEnabled == state.Config.BlockDesktopTelemetry)
            connections = audit.Summary + Environment.NewLine + connections;

        var timezone = string.IsNullOrWhiteSpace(network.ExitWindowsTimezone)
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
            System.Windows.Clipboard.SetText(Detail.ClipboardText);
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
