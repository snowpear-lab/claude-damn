using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClaudeDamn.App.Runtime;

/// <summary>
/// Observable application state published by <see cref="ProtectionCoordinator"/>.
/// Windows only read it; every mutation goes through the coordinator on the UI thread.
/// </summary>
internal sealed partial class AppState : ObservableObject
{
    [ObservableProperty] private ClaudeDamnConfig _config = ClaudeDamnConfig.CreateDefault();

    /// <summary>The report currently shown. Usually the last report, sometimes a stale-marked copy.</summary>
    [ObservableProperty] private ClaudeDamnReport? _presented;

    [ObservableProperty] private MonitorSnapshot? _monitor;

    [ObservableProperty] private BlockNotice? _trip;
    [ObservableProperty] private BlockNotice? _cliTrip;
    [ObservableProperty] private bool _gatewayWaiting;
    [ObservableProperty] private BrowserRouteState _browserRoute;

    /// <summary>True when a dedicated Claude account in T3 Code is signed out; null until the CLI was asked.</summary>
    [ObservableProperty] private bool? _t3SignedOut;

    [ObservableProperty] private ProtectionBadgeState _badge = new("检查中", "StatusUnknownBackgroundBrush", "StatusUnknownBrush");

    [ObservableProperty] private string _statusLine = "正在初始化…";

    /// <summary>Shown in the checks list when no report exists yet.</summary>
    [ObservableProperty] private string _emptyChecksMessage = "正在执行首次检查…";

    /// <summary>Timezone/helper problem from the last timezone operation; empty when fine.</summary>
    [ObservableProperty] private string _timezoneError = string.Empty;

    /// <summary>Explicit timezone status after a sync; null means derive it from the report.</summary>
    [ObservableProperty] private string? _timezoneStatus;

    [ObservableProperty] private string? _currentOperation;

    [ObservableProperty] private bool _ignoreWebRtc;

    [ObservableProperty] private bool _routeNotificationsActive = true;

    [ObservableProperty] private ClaudeDamnUpdate? _availableUpdate;

    [ObservableProperty] private string _updateStatus = string.Empty;

    [ObservableProperty] private bool _updateChecking;

    [ObservableProperty] private bool _updateInstalling;

    [ObservableProperty] private string? _downloadLabel;

    [ObservableProperty] private bool _exiting;

    [ObservableProperty] private int _networkEventRevision;

    /// <summary>Bumped every time a report is (re)presented; views re-render on it.</summary>
    [ObservableProperty] private int _renderRevision;

    /// <summary>Last WFP enable/refresh error shown next to the WFP control.</summary>
    [ObservableProperty] private string _wfpError = string.Empty;

    /// <summary>Comparable samples for this session, published together with RenderRevision.</summary>
    public IReadOnlyList<IpQualityScorePoint> IpQualityHistory { get; private set; } = [];

    public bool Blocked => Trip is not null;
    public bool CliBlocked => CliTrip is not null;

    public bool IsBusy => CurrentOperation is not null;

    internal void RecordIpQualityScore(MonitorSnapshot monitor)
    {
        if (monitor.IpQualityPoint is not { } point) return;
        var last = IpQualityHistory.LastOrDefault();
        if (last == point) return;
        if (last is null || last.Address != point.Address || last.Coverage != point.Coverage ||
            last.ObservedAt > point.ObservedAt)
            IpQualityHistory = [point];
        else
            IpQualityHistory = IpQualityHistory.Where(p => p.ObservedAt != point.ObservedAt)
                .Append(point).TakeLast(12).ToArray();
    }

    partial void OnTripChanged(BlockNotice? value) => OnPropertyChanged(nameof(Blocked));
    partial void OnCliTripChanged(BlockNotice? value) => OnPropertyChanged(nameof(CliBlocked));

    partial void OnCurrentOperationChanged(string? value) => OnPropertyChanged(nameof(IsBusy));
}
