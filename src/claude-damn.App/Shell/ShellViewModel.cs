using System.Collections.ObjectModel;
using System.ComponentModel;
using ClaudeDamn.App.Runtime;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell;

/// <summary>Title-bar status pill and the activity log drawer.</summary>
internal sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private const int MaxActivityLines = 500;
    private readonly ProtectionCoordinator _coordinator;
    private string _lastStatusLine = string.Empty;

    [ObservableProperty]
    private string _pillText = "检查中";

    [ObservableProperty]
    private Tone _pillTone = Tone.Neutral;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = string.Empty;

    [ObservableProperty]
    private bool _isActivityOpen;

    [ObservableProperty]
    private string _exitSummary = "等待检查";

    public ShellViewModel(ProtectionCoordinator coordinator)
    {
        _coordinator = coordinator;
        coordinator.State.PropertyChanged += State_PropertyChanged;
        coordinator.ToolOutput += Coordinator_ToolOutput;
        Refresh();
        RefreshUpdate();
    }

    // ---------------------------------------------------------------- updates

    private readonly string _installedVersion = $"v{ProtectionCoordinator.GetInstalledVersion()}";

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private bool _downloading;

    [RelayCommand]
    private void CancelDownload() => _coordinator.CancelDownload();

    [ObservableProperty]
    private string _updateStatus = string.Empty;

    [ObservableProperty]
    private string _updateActionText = "检查更新";

    [ObservableProperty]
    private bool _hasUpdate;

    [ObservableProperty]
    private bool _updateWorking;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateCommand))]
    private bool _canUpdate;

    /// <summary>Checks GitHub, or offers to install an update already found. The coordinator asks before installing.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private Task UpdateAsync() => _coordinator.UpdateActionAsync();

    /// <summary>The bar above the page. "Later" hides it for this version until the next start.</summary>
    [ObservableProperty]
    private bool _showUpdateNotice;

    [ObservableProperty]
    private string _updateNoticeTitle = string.Empty;

    [ObservableProperty]
    private string _updateNoticeSummary = string.Empty;

    public string UpdateNoticeText { get; } =
        $"当前版本 v{ProtectionCoordinator.GetInstalledVersion()}。更新时会关闭所有 Claude，请先保存工作。";

    private string? _postponedUpdate;

    [RelayCommand]
    private void PostponeUpdate()
    {
        _postponedUpdate = _coordinator.State.AvailableUpdate?.Version;
        RefreshUpdate();
    }

    private void RefreshUpdate()
    {
        var state = _coordinator.State;
        UpdateWorking = state.UpdateChecking || state.UpdateInstalling;
        HasUpdate = state.AvailableUpdate is not null;
        if (state.AvailableUpdate is { } found)
        {
            UpdateNoticeTitle = $"发现新版本 v{found.Version}";
            UpdateNoticeSummary = found.Summary;
        }
        ShowUpdateNotice = HasUpdate && !state.UpdateInstalling && state.AvailableUpdate!.Version != _postponedUpdate;
        UpdateStatus = state.UpdateStatus;
        Downloading = state.DownloadLabel != null;
        VersionText = state.DownloadLabel ?? _installedVersion;
        UpdateActionText = state.UpdateChecking ? "检查中" : state.UpdateInstalling ? "安装中" :
            state.AvailableUpdate is { } update ? $"更新到 v{update.Version}" : "检查更新";
        CanUpdate = !UpdateWorking && !state.IsBusy && !state.Exiting && !_coordinator.ExitAllowed;
    }

    public ObservableCollection<string> Activity { get; } = new();

    [RelayCommand]
    private void ToggleActivity() => IsActivityOpen = !IsActivityOpen;

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();

    public void Dispose()
    {
        _coordinator.State.PropertyChanged -= State_PropertyChanged;
        _coordinator.ToolOutput -= Coordinator_ToolOutput;
    }

    private void Coordinator_ToolOutput(ToolOutputEvent output)
    {
        foreach (var line in output.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Log(line.TrimEnd('\r'));
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var state = _coordinator.State;
        switch (e.PropertyName)
        {
            case nameof(AppState.RenderRevision):
            case nameof(AppState.Badge):
            case nameof(AppState.IsBusy):
            case nameof(AppState.CurrentOperation):
                Refresh();
                RefreshUpdate();
                break;
            case nameof(AppState.AvailableUpdate):
            case nameof(AppState.UpdateStatus):
            case nameof(AppState.DownloadLabel):
            case nameof(AppState.UpdateChecking):
            case nameof(AppState.UpdateInstalling):
            case nameof(AppState.Exiting):
                RefreshUpdate();
                break;
            case nameof(AppState.StatusLine) when state.StatusLine != _lastStatusLine:
                _lastStatusLine = state.StatusLine;
                if (!string.IsNullOrWhiteSpace(state.StatusLine)) Log(state.StatusLine);
                break;
            case nameof(AppState.Trip) when state.Trip is { } trip:
                Log($"{trip.Heading}：{trip.Summary}");
                break;
            case nameof(AppState.CliTrip) when state.CliTrip is { } cli:
                Log($"Claude CLI · {cli.Summary}");
                break;
            case nameof(AppState.NetworkEventRevision):
                if (_coordinator.NetworkHistoryFor(1).Events.FirstOrDefault() is { } latest)
                    Log($"网络事件：{latest.Description}");
                break;
        }
    }

    private void Refresh()
    {
        var state = _coordinator.State;
        PillText = state.Badge?.Label ?? "检查中";
        var tone = Tones.FromKey(state.Badge?.ForegroundResourceKey);
        PillTone = tone == Tone.Default ? Tone.Neutral : tone;
        IsBusy = state.IsBusy;
        BusyText = state.CurrentOperation ?? string.Empty;
        ExitSummary = DescribeExit(state.Presented?.Network);
    }

    internal static string DescribeExit(ClaudeDamn.Core.NetworkSnapshot? network) => network is null ? "等待检查"
        : string.IsNullOrWhiteSpace(network.ExitIp) ? "出口未取得"
        : string.IsNullOrWhiteSpace(network.ExitCountry) ? network.ExitIp : $"{network.ExitIp} · {network.ExitCountry}";

    private void Log(string line)
    {
        Activity.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        while (Activity.Count > MaxActivityLines) Activity.RemoveAt(0);
    }
}
