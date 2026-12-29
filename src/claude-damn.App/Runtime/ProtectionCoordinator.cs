using System.Diagnostics;
using System.Windows.Threading;
using ClaudeDamn.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ClaudeDamn.App.Runtime;

/// <summary>
/// Owns the Fail-Closed protection loop: periodic checks, block / unblock decisions, Claude termination,
/// network-change invalidation, WFP auto-rebind, timezone sync and exit cleanup.
/// It never touches controls: it publishes <see cref="AppState"/> and raises events. All members run on the UI thread.
/// </summary>
internal sealed partial class ProtectionCoordinator : IDisposable
{
    private readonly IUserPrompt _prompt;
    private readonly Dispatcher _dispatcher;
    private readonly CoordinatorServices _services;
    private readonly IHelperChannel _helper;
    private readonly ICheckRunner _checks;
    private readonly WindowsClaudeProcessMonitor? _processMonitor;
    private readonly ClaudeDamnConfigStore _configStore;
    private readonly ClaudeDamnStateStore _stateStore;
    private readonly ClaudeDamnLogger _logger;
    private readonly AccountSlotManager _accountManager;
    private readonly ClashInspector _clashInspector = new();
    private readonly ClaudeDamnUpdateService _updateService;
    private readonly DispatcherTimer _updateTimer = new();
    private string? _notifiedUpdate;
    private string? _notifiedExit;
    private CancellationTokenSource? _downloadCancellation;
    private readonly TaskCompletionSource<bool> _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly DispatcherTimer _timer;
    private readonly NetworkChanges _networkChanges = new();
    private readonly DispatcherTimer _networkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _proofTimer = new(DispatcherPriority.Send);
    private readonly DispatcherTimer _gatewayHold = new(DispatcherPriority.Send);
    private readonly DispatcherTimer _browserTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim _browserGate = new(1, 1);
    private readonly BrowserRoute _browser;
    private long _gatewayHoldStarted;
    private bool _gatewayHoldExpired;
    private readonly Queue<NetworkEvent> _networkEvents = new();
    private readonly NetworkHistory _networkHistory;
    private CancellationTokenSource _checkCancellation = new();
    private CancellationTokenSource _networkCycle = new();
    private long _handledVersion;

    private string? _configFingerprint;
    private ClaudeDamnReport? _lastReport;
    private bool _allowExit;
    private bool _exiting;
    private bool _timezoneRecoveryReady;
    private DateTimeOffset _lastFullCheck = DateTimeOffset.MinValue;
    private bool _fullCheckPending = true;
    private string? _lastAutoWfpRefreshAdapterGuid;
    private DateTimeOffset _lastAutoWfpRefreshAtUtc = DateTimeOffset.MinValue;
    private long _nextTcpRefresh;
    private string? _lastLoggedAudit;
    private CheckStatus? _lastRoutingStatus;
    private bool? _helperOnline;
    private IReadOnlyList<ClaudeRouteRow>? _previousRoutes;
    private bool _disposed;

    public ProtectionCoordinator(WebView2 webRtcWebView, IUserPrompt prompt, Dispatcher dispatcher)
        : this(prompt, dispatcher, CoordinatorServices.Production(webRtcWebView))
    {
    }

    internal ProtectionCoordinator(IUserPrompt prompt, Dispatcher dispatcher, CoordinatorServices services)
    {
        _prompt = prompt;
        _dispatcher = dispatcher;
        _services = services;
        _helper = services.Helper;
        _configStore = services.ConfigStore;
        _stateStore = services.StateStore;
        _logger = services.Logger;
        _accountManager = services.Accounts;
        _updateService = services.Updates;
        _processMonitor = services.WatchSystem ? new WindowsClaudeProcessMonitor() : null;
        _browser = new BrowserRoute(services.SystemProxy);
        State = new AppState();
        if (services.WatchSystem) _ = ListenForPrivacyAsync(_privacyStop.Token);

        _config = _configStore.Load(out _configFingerprint);
        _networkHistory = new NetworkHistory(_logger);
        _checks = services.CreateCheckRunner(QueryHelperStatusAsync);

        var state = _stateStore.Load();
        State.Trip = BlockNotice.Restore(state);
        State.CliTrip = BlockNotice.RestoreCli(state);
        State.IgnoreWebRtc = state.IgnoreWebRtc;
        if (State.Blocked || State.CliBlocked) SetBlockedBadge();

        _timer = new DispatcherTimer { Interval = SettingsService.MonitorInterval(_config) };
        _timer.Tick += async (_, _) =>
        {
            if (_exiting || _networkTimer.IsEnabled || _checkGate.CurrentCount == 0)
            {
                return;
            }

            var full = _fullCheckPending || DateTimeOffset.UtcNow - _lastFullCheck >=
                       TimeSpan.FromMinutes(_config.FullIntervalMinutes);
            await RunCheckAsync(full);
            if (full && !State.IsBusy) await RefreshT3SignInAsync(); // A launch asks by itself.
        };
        // The regular interval can be a minute, so the deadline brings its own check.
        _gatewayHold.Interval = services.GatewayGrace;
        _gatewayHold.Tick += async (_, _) =>
        {
            _gatewayHold.Stop();
            _gatewayHoldExpired = true;
            await RunCheckAsync(false);
        };
        // Clash can switch the system proxy on or off at any time.
        _browserTimer.Tick += async (_, _) =>
        {
            if (!_exiting && !OperationInProgress) await SyncBrowserAsync();
        };
        _updateTimer.Tick += async (_, _) => await CheckUpdatesInBackgroundAsync();
    }

    public AppState State { get; }

    /// <summary>Tray balloon sink; set by the host once the tray icon exists.</summary>
    public INotifier? Notifier { get; set; }

    /// <summary>Maintenance output (replace or append).</summary>
    public event Action<ToolOutputEvent>? ToolOutput;

    /// <summary>Config changed on disk or by an operation. <c>force</c>: load it into the settings form even with unsaved edits.</summary>
    public event Action<ClaudeDamnConfig, bool>? ConfigLoaded;

    /// <summary>The network changed; previews built on the old network are void.</summary>
    public event Action? NetworkInvalidated;

    /// <summary>Exit cleanup finished; the host must close its window.</summary>
    public event Action? ExitApproved;

    public ClaudeDamnReport? LastReport => _lastReport;

    public bool ExitAllowed => _allowExit;

    public AccountSlotManager Accounts => _accountManager;

    public ClaudeDamnStateStore StateStore => _stateStore;

    public ClaudeDamnConfigStore ConfigStore => _configStore;

    private ClaudeDamnConfig _config
    {
        get => State.Config;
        set => State.Config = value;
    }

    private BlockNotice? _trip
    {
        get => State.Trip;
        set => State.Trip = value;
    }

    private bool _blocked => _trip is not null;

    private bool _ignoreWebRtc => State.IgnoreWebRtc;

    private bool OperationInProgress => State.IsBusy;

    private string _timezoneOperationError
    {
        get => State.TimezoneError;
        set => State.TimezoneError = value;
    }

    // ---------------------------------------------------------------- lifecycle

    /// <summary>Startup sequence, run once the main window has loaded.</summary>
    public async Task StartAsync()
    {
        await RecoverAccountSwitchAsync();
        // Covers a switch turned on by an older version, and settings that were rewritten since.
        if (_config.DisableCliTelemetry) SyncClaudeCode();
        var helper = await EnsureHelperAvailableAsync();
        var helperReady = helper.Success;
        // Before the process monitor and the first check: a session that is already open, for example after an update,
        // must not be judged while the gateway is merely not started yet.
        if (helperReady) await RestoreGatewayAsync(helper);
        await SyncSshAsync();
        if (_exiting || _allowExit)
        {
            return;
        }

        if (_processMonitor is not null)
        {
            _processMonitor.Changed += ClaudeProcessMonitor_Changed;
            _processMonitor.TryStart();
        }

        _timezoneRecoveryReady = helperReady && await RestoreStaleTimezoneAsync();
        if (helperReady) await ApplySavedTcpOnlyAsync();
        if (_exiting || _allowExit)
        {
            return;
        }

        StartNetworkEvents();
        _timer.Start();
        if (_services.WatchSystem) _browserTimer.Start();
        await RunCheckAsync(true);
        await RefreshT3SignInAsync();
    }

    public void StartBackgroundUpdateCheck()
    {
        if (_services.CheckUpdatesOnStart && !_exiting && !_allowExit)
        {
            _ = CheckUpdatesInBackgroundAsync();
        }
    }

    private async Task CheckUpdatesInBackgroundAsync()
    {
        _updateTimer.Stop();
        var answered = await CheckForUpdatesAsync(false);
        if (_disposed) return;
        _updateTimer.Interval = answered ? _services.UpdateInterval : _services.UpdateRetry;
        _updateTimer.Start();
        // The window is often hidden in the tray. One balloon per version is enough.
        if (State.AvailableUpdate is not { } update || State.UpdateInstalling || update.Version == _notifiedUpdate) return;
        _notifiedUpdate = update.Version;
        Notifier?.Notify($"发现新版本 v{update.Version}",
            (update.Summary.Length == 0 ? "" : update.Summary + "\n") + "点击这里打开主窗口，查看更新内容。", warning: false, timeoutMs: 8000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _privacyStop.Cancel();
        _privacyStop.Dispose();
        _closedSignal.TrySetResult(true);
        _timer.Stop();
        _networkTimer.Stop();
        _proofTimer.Stop();
        _gatewayHold.Stop();
        _browserTimer.Stop();
        _updateTimer.Stop();
        _networkChanges.Dispose();
        _networkCycle.Dispose();
        _processMonitor?.Dispose();
        _checkGate.Dispose();
        _checkCancellation.Dispose();
        _checks.Dispose();
    }

    private void ClaudeProcessMonitor_Changed(object? sender, EventArgs e)
    {
        _ = _dispatcher.InvokeAsync(async () =>
        {
            await RunCheckAsync(false);
        });
    }

    // ---------------------------------------------------------------- operation gate

    /// <summary>Runs <paramref name="body"/> as the single exclusive operation. Returns false when another one is running.</summary>
    private async Task<bool> RunExclusiveAsync(string statusHint, Func<Task> body)
    {
        if (OperationInProgress || _exiting || _allowExit)
        {
            return false;
        }

        State.CurrentOperation = statusHint;
        if (!string.IsNullOrWhiteSpace(statusHint))
        {
            State.StatusLine = statusHint;
        }

        try
        {
            await body();
        }
        finally
        {
            State.CurrentOperation = null;
        }

        return true;
    }

    private void EmitTool(string text, bool append) => ToolOutput?.Invoke(new ToolOutputEvent(text, append));

    private void AppendToolOutput(string line) => EmitTool(line, append: true);

    // ---------------------------------------------------------------- checks

    public IReadOnlyList<CheckResult> GetEffectiveBlockingFailures(ClaudeDamnReport report) =>
        ProtectionPolicyEvaluator.GetEffectiveBlockingFailures(report, _ignoreWebRtc);

    /// <summary>Full check started from a button.</summary>
    public Task<bool> FullCheckAsync() =>
        RunExclusiveAsync("正在执行完整环境检查…", async () =>
        {
            await ConfirmExitAsync(await RunCheckAsync(true));
            await RefreshT3SignInAsync();
        });

    public async Task<ClaudeDamnReport?> RunCheckAsync(bool full)
    {
        if (!await EnterCheckAsync())
        {
            return null;
        }

        try
        {
            var report = await RunCheckCoreAsync(full);
            // The computer slept during that check, so it says nothing about the network. Check again at once.
            while (_checkSpannedSleep) report = await RunCheckCoreAsync(full: true);
            if (report is not null) StartExitAllowlist(report);
            return report;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private async Task<bool> EnterCheckAsync()
    {
        if (_exiting || _allowExit)
        {
            return false;
        }

        try
        {
            await _checkGate.WaitAsync(_checkCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (_exiting || _allowExit)
        {
            _checkGate.Release();
            return false;
        }

        return true;
    }

    private bool _checkSpannedSleep;

    // The limits end a check that is awake within moments, so a much longer one was stopped by standby. Only with the
    // gateway: it pauses forwarding by itself until a new exit probe passes, whatever this check has found.
    internal static bool SpannedSleep(ClaudeDamnConfig config, TimeSpan duration, TimeSpan limit) =>
        config.IndependentGatewayEnabled && duration > limit + TimeSpan.FromSeconds(15);

    private async Task<ClaudeDamnReport?> RunCheckCoreAsync(bool full, bool refreshReputation = false)
    {
        _checkSpannedSleep = false;
        var version = _networkChanges.Version;
        if (!NetworkCurrent(version)) return null;
        full |= _fullCheckPending;
        if (SyncExternalConfigIfChanged())
        {
            full = true;
        }

        // The helper or proxy can become ready without a network change. Give the
        // first usable probe a full check's time budget so it can resolve the exit time zone.
        var scheduledFull = full;
        full |= !_config.IndependentGatewayEnabled && _lastReport?.Network.ProxyPathSkipped == true;
        var checkedConfig = _config;
        var sw = Stopwatch.StartNew();
        var steps = CheckSteps.Begin();
        try
        {
            State.StatusLine = full
                ? "正在执行完整检查（VPN / WFP / DNS / IPv6 / WebRTC / Clash / ASN）…"
                : "正在执行轻量网络与进程检查…";
            using var cycleTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            cycleTimeout.CancelAfter(TimeSpan.FromSeconds(full ? 45 : 20));
            // Restore before sampling Windows so a saved opt-out takes effect in this same report.
            if (full && _timezoneRecoveryReady && checkedConfig.IndependentGatewayEnabled && !checkedConfig.SyncExitTimezone)
            {
                _timezoneRecoveryReady = await RestoreTimezoneAsync();
                if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            }
            var previousNetwork = _lastReport?.Network;
            var request = refreshReputation ? _config with { RefreshReputation = true } : _config;
            var report = await _checks.RunAsync(request, full, cycleTimeout.Token);
            cycleTimeout.Token.ThrowIfCancellationRequested();
            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            // While still offline, keep the regular full-check schedule and log cadence.
            var effectiveFull = scheduledFull || report.Network.ContextChanged || (full && !report.Network.ProxyPathSkipped);
            if (effectiveFull)
            {
                _lastFullCheck = DateTimeOffset.UtcNow;
                _fullCheckPending = false;
            }
            report = WithCurrentCli(report);
            report = report with
            {
                Network = report.Network with
                {
                    LastCycleDurationMs = sw.ElapsedMilliseconds,
                    LastCycleTimedOut = false
                }
            };
            _lastReport = report;
            Present(report);
            await ApplyProtectionDecisionAsync(report);
            _logger.LogGatewayAudit(report.Network.IndependentGateway?.Audit, _config.LoggingEnabled);
            // The offending child can exit before the decision refreshes the process tree. Keep the observation
            // independently of whether a block was needed or confirmed.
            if (_config.LoggingEnabled && checkedConfig.LoggingEnabled && checkedConfig.IndependentGatewayEnabled)
            {
                void RecordTcp(ClaudeDamnReport? side, string action)
                {
                    var row = side?.Checks.FirstOrDefault(c => c.Id == ClaudeDamnCheckIds.ActiveConnections &&
                        c.Evidence.GetValueOrDefault("connection_state") == "established" &&
                        c.Evidence.GetValueOrDefault("stale") != "true" && !c.IsCached);
                    if (row != null) _logger.LogAction(action, "established", 0, [row]);
                }
                RecordTcp(report, "gateway-bypass");
                RecordTcp(report.Cli, "cli-gateway-bypass");
            }

            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            if (string.Equals(report.Network.WfpPolicyState, "active", StringComparison.OrdinalIgnoreCase))
            {
                _lastAutoWfpRefreshAdapterGuid = null;
            }
            else if (ProtectionPolicyEvaluator.ShouldAutoRefreshStaleWfp(_config, report) &&
                     (!string.Equals(_lastAutoWfpRefreshAdapterGuid, report.Network.AdapterGuid, StringComparison.OrdinalIgnoreCase) ||
                      DateTimeOffset.UtcNow - _lastAutoWfpRefreshAtUtc >= TimeSpan.FromSeconds(30)))
            {
                _lastAutoWfpRefreshAdapterGuid = report.Network.AdapterGuid;
                _lastAutoWfpRefreshAtUtc = DateTimeOffset.UtcNow;
                var wfpSw = Stopwatch.StartNew();
                var wfpRes = await SendHelperAsync(
                    "wfp-enable",
                    report,
                    adapterGuid: report.Network.AdapterGuid,
                    allowLoopback: _config.WfpAllowLoopback);
                wfpSw.Stop();
                _logger.LogAction("auto-wfp-refresh", wfpRes.Success ? "ok" : "fail", wfpSw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
                if (wfpRes.Success)
                {
                    report = await _checks.RunSingleCheckAsync(report, ClaudeDamnCheckIds.WfpPolicy, _config, cycleTimeout.Token);
                    if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
                    effectiveFull |= report.Network.ContextChanged;
                    _lastReport = report;
                    Present(report);
                    await ApplyProtectionDecisionAsync(report);
                    if (string.Equals(report.Network.WfpPolicyState, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastAutoWfpRefreshAdapterGuid = null;
                    }
                }
            }

            if (!_timezoneRecoveryReady && report.Network.HelperAlive)
            {
                // The scheduled helper can answer its first check after the startup handshake timed out.
                var previous = _stateStore.Load();
                _timezoneRecoveryReady = await RestoreStaleTimezoneAsync(previous);
                if (_timezoneRecoveryReady)
                {
                    _timezoneOperationError = string.Empty;
                    // Restoring a previous session invalidates the local time zone sampled above.
                    if (previous.TimezoneOverrideActive) _fullCheckPending = true;
                }
            }

            // A light check or another item's retest can see a new exit first. After a helper error
            // wait for the next full check or a different exit instead of retrying every few seconds.
            var gatewaySyncDue = checkedConfig.IndependentGatewayEnabled &&
                (previousNetwork?.ExitIp != report.Network.ExitIp ||
                 previousNetwork?.ExitWindowsTimezone != report.Network.ExitWindowsTimezone ||
                 previousNetwork?.IndependentGateway?.Session != report.Network.IndependentGateway?.Session ||
                 (_timezoneOperationError.Length == 0 && report.Network.CurrentWindowsTimezone != report.Network.ExitWindowsTimezone));
            var timezoneRefreshed = !checkedConfig.IndependentGatewayEnabled &&
                report.Network.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.Timezone)
                is { Succeeded: true, IsCached: false };
            if ((effectiveFull || gatewaySyncDue || timezoneRefreshed) && !_fullCheckPending && !_exiting &&
                NetworkCurrent(version) && ReferenceEquals(checkedConfig, _config) &&
                _timezoneRecoveryReady && ProtectionPolicyEvaluator.CanSyncTimezone(_config, report.Network))
            {
                await EnsureExitTimezoneAsync(report);
                if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
                report = _lastReport ?? report;
            }

            sw.Stop();
            if (effectiveFull)
            {
                _logger.LogAction(
                    "full-check",
                    report.CanRecover && report.Cli?.CanRecover != false ? "ok" : "warn",
                    sw.ElapsedMilliseconds,
                    report.AllChecks,
                    _config.LoggingEnabled);
            }

            return NetworkCurrent(version) && ReferenceEquals(checkedConfig, _config) ? _lastReport : null;
        }
        catch (OperationCanceledException) when (_exiting || !NetworkCurrent(version))
        {
            return null;
        }
        catch (OperationCanceledException) when (ReferenceEquals(checkedConfig, _config) &&
            SpannedSleep(checkedConfig, _services.CheckDuration(sw), TimeSpan.FromSeconds(full ? 45 : 20)))
        {
            _fullCheckPending = true;
            _checkSpannedSleep = true;
            State.StatusLine = "检查期间电脑进入过待机，正在重新检查…";
            _logger.LogAction("check-after-sleep", "retry", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            return null;
        }
        catch (OperationCanceledException)
        {
            _fullCheckPending = true;
            sw.Stop();
            var stepTimes = steps.ToString();
            var timeoutMsg = $"监控循环超时（{(full ? "完整检查 >45s" : "轻量检查 >20s")}），已将旧证据标为未验证并执行安全评估";
            RecordNetworkEvent(NetworkEventKind.CheckTimeout);
            State.StatusLine = timeoutMsg;
            var processes = await ReadBothGroupsAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            var trigger = full ? "完整检查超时（45 秒），无法确认网络环境" : "轻量检查超时（20 秒），无法确认网络环境";
            if (_lastReport is not null)
            {
                _lastReport = WithProcesses(EvidenceFreshness.AfterTimeout(_lastReport, sw.ElapsedMilliseconds), processes);
                Present(_lastReport);
            }
            await ProtectAfterFailureAsync(processes, trigger);

            if (_blocked || State.CliBlocked)
            {
                SetBlockedBadge();
            }
            else if (_lastReport is null)
            {
                SetBadge("检查超时", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                State.EmptyChecksMessage = "首次检查超时，请重试完整检查";
            }

            _logger.LogAction(full ? "full-check-timeout" : "light-check-timeout", "timeout", sw.ElapsedMilliseconds,
                enabled: _config.LoggingEnabled, steps: stepTimes);
            return _lastReport;
        }
        catch (Exception exception)
        {
            _fullCheckPending = true;
            RecordNetworkEvent(NetworkEventKind.CheckFailed);
            var processes = await ReadBothGroupsAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            if (_lastReport is not null)
            {
                _lastReport = WithProcesses(EvidenceFreshness.AfterFailedCheck(_lastReport, sw.ElapsedMilliseconds, false), processes);
                Present(_lastReport);
            }
            var detail = $"后台检查失败：{exception.Message}";
            if (_lastReport is null)
            {
                State.StatusLine = "检查失败，请重试完整检查";
                State.EmptyChecksMessage = State.StatusLine;
            }
            await ProtectAfterFailureAsync(processes, detail);
            if (_blocked || State.CliBlocked)
            {
                SetBlockedBadge();
            }
            else
            {
                SetBadge("检查错误", "StatusErrorBackgroundBrush", "StatusErrorBrush");
            }

            State.StatusLine = detail;
            return null;
        }
    }

    private sealed record RunningGroups(IReadOnlyList<ProcessInfo> Desktop, IReadOnlyList<ProcessInfo> Cli);

    private async Task<IReadOnlyList<ProcessInfo>> ReadGroupAsync(bool cli)
    {
        try { return await Task.Run(cli ? _services.FindCliProcesses : _services.FindClaudeProcesses); }
        catch (Exception)
        {
            RecordNetworkEvent(cli ? NetworkEventKind.CliBlockUnconfirmed : NetworkEventKind.BlockUnconfirmed);
            return (cli ? _lastReport?.Cli : _lastReport)?.ProtectedProcesses ?? [];
        }
    }

    private async Task<RunningGroups> ReadBothGroupsAsync()
    {
        var desktop = ReadGroupAsync(false);
        var cli = _config.ProtectCli ? await ReadGroupAsync(true) : [];
        return new(await desktop, cli);
    }

    private static ClaudeDamnReport WithProcesses(ClaudeDamnReport report, RunningGroups groups) => report with
    {
        ProtectedProcesses = groups.Desktop,
        Cli = report.Cli is { } cli ? cli with { ProtectedProcesses = groups.Cli } : null
    };

    // Never treat a missing CLI sample as a successful check, or use Desktop endpoints in its place.
    private ClaudeDamnReport WithCurrentCli(ClaudeDamnReport report)
    {
        if (!_config.ProtectCli) return report.Cli is null ? report : report with { Cli = null };
        if (report.Cli is not null) return report;
        var missing = new CheckResult(ClaudeDamnCheckIds.ActiveConnections, "Claude CLI 连接", CheckStatus.Unknown,
            true, "未取得 Claude CLI 检查结果，请重新检查。", new Dictionary<string, string>());
        return report with
        {
            Cli = new(report.ObservedAt, [missing],
                report.Network with { ActiveConnections = [], TcpEndpoints = null, UdpEndpoints = null }, [])
        };
    }

    private async Task ProtectAfterFailureAsync(RunningGroups groups, string reason)
    {
        ResetGatewayWait(recovered: false);
        // The very first cycle may have failed. Do not publish a placeholder as a fresh observation.
        var report = _lastReport ?? new ClaudeDamnReport(DateTimeOffset.UtcNow, [],
            new NetworkSnapshot("", "", "", "", "", "", "", "", [], [], [], false,
                new Dictionary<string, string>(), ProxyPathSkipped: true), groups.Desktop);
        var cli = _config.ProtectCli && groups.Cli.Count != 0
            ? BlockCliAsync((report.Cli ?? report) with { ProtectedProcesses = groups.Cli, Cli = null }, [], reason)
            : Task.CompletedTask;
        if (groups.Desktop.Count != 0) await BlockAndNotifyAsync(report, [], reason);
        await cli;
    }

    /// <summary>Re-runs one check. Not an exclusive operation, but refused while one is running. True when a result was presented.</summary>
    public async Task<bool> RetestAsync(string checkId)
    {
        if (OperationInProgress || string.IsNullOrWhiteSpace(checkId))
        {
            return false;
        }

        if (!await EnterCheckAsync())
        {
            return false;
        }

        var sw = Stopwatch.StartNew();
        var version = _networkChanges.Version;
        var checkedConfig = _config;
        try
        {
            SyncExternalConfigIfChanged();
            checkedConfig = _config;
            // No usable baseline means this is a full cycle, with the same
            // deadline, stale evidence handling and protection decisions.
            if (_lastReport is null || _fullCheckPending ||
                (checkId == ClaudeDamnCheckIds.Timezone && _config.SyncExitTimezone))
                return await RunCheckCoreAsync(full: true, refreshReputation: _config.QueriesReputation(checkId)) is not null;
            var target = State.Monitor?.Rows.FirstOrDefault(row => row.Check.Id == checkId)?.Check;
            var title = target?.Title ?? checkId;
            State.StatusLine = target?.NotQueried == true ? $"正在检测「{title}」…" : $"正在复检「{title}」…";
            using var retestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            retestTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            var report = await _checks.RunSingleCheckAsync(_lastReport, checkId, _config, retestTimeout.Token);
            retestTimeout.Token.ThrowIfCancellationRequested();
            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return false;
            report = WithCurrentCli(report) with { Network = report.Network with { LastCycleDurationMs = sw.ElapsedMilliseconds, LastCycleTimedOut = false } };
            _lastReport = report;
            Present(report);
            await ApplyProtectionDecisionAsync(report);
            sw.Stop();
            var single = report.AllChecks.FirstOrDefault(c => string.Equals(c.Id, checkId, StringComparison.OrdinalIgnoreCase));
            _logger.LogAction(
                "retest-" + checkId,
                single?.Status.ToString().ToLowerInvariant() ?? "ok",
                sw.ElapsedMilliseconds,
                report.AllChecks,
                _config.LoggingEnabled);
            return true;
        }
        catch (OperationCanceledException) when (_exiting || !NetworkCurrent(version))
        {
            return false;
        }
        catch (Exception ex)
        {
            var timedOut = ex is OperationCanceledException or TimeoutException;
            _logger.LogAction("retest-" + checkId, timedOut ? "timeout" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            _fullCheckPending = true;
            var processes = await ReadBothGroupsAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return false;
            if (_lastReport is not null)
            {
                var previous = WithProcesses(_lastReport, processes);
                _lastReport = EvidenceFreshness.AfterSingleCheckFailure(previous, checkId, sw.ElapsedMilliseconds, timedOut);
                Present(_lastReport);
                var failed = _lastReport.AllChecks.FirstOrDefault(c => c.Id == checkId && c.Blocking && !c.Passed);
                await ApplyProtectionDecisionAsync(_lastReport, trigger: failed is null
                    ? null : $"{failed.Title}复检{(timedOut ? "超时" : "失败")}，上次结果已失效");
            }
            State.StatusLine = timedOut ? "单项复检超时，请重试" : $"单项复检失败：{ex.Message}";
            return _lastReport is not null;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public async Task SetIgnoreWebRtcAsync(bool ignore)
    {
        State.IgnoreWebRtc = ignore;
        var state = _stateStore.Load();
        _stateStore.Save(state with { IgnoreWebRtc = ignore });
        await RunCheckAsync(true);
    }

    /// <summary>Publishes a report to the UI.</summary>
    private void Present(ClaudeDamnReport report)
    {
        ScheduleProofExpiry(report);
        TrackNetworkStatus(report);
        var monitor = new MonitorSnapshot(report, _config);
        State.Monitor = monitor;
        State.Presented = report;
        if (report.Network.DesktopRelayBlocked && !_blocked)
        {
            _trip = BlockNotice.Restore(_stateStore.Load()) ??
                new BlockNotice("管理员助手仍在阻断 Claude Desktop，请检查并解除阻断。", null);
            SaveClaudeDamnState(report.ObservedAt);
        }
        if (_config.ProtectCli && report.Cli?.Network.CliRelayBlocked == true && !State.CliBlocked)
        {
            State.CliTrip = BlockNotice.RestoreCli(_stateStore.Load()) ??
                new BlockNotice("管理员助手仍在阻断 Claude CLI，请检查并恢复。", null);
            SaveCliState();
        }
        State.TimezoneStatus = null;
        State.StatusLine = monitor.Expired > 0
            ? $"{monitor.Expired} 项已过期，请复检 · 上次报告 {report.ObservedAt.ToLocalTime():HH:mm:ss}"
            : $"最近报告 {report.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {monitor.Duration}";
        if (_blocked || State.CliBlocked)
        {
            SetBlockedBadge();
        }
        else
        {
            SetReportProtectionState(report);
        }

        State.RenderRevision++;
    }

    // ---------------------------------------------------------------- confirmed exits

    // The first verified exit begins the list, so that any later one has to be confirmed. A fixed exit needs no list.
    private void StartExitAllowlist(ClaudeDamnReport report)
    {
        if (_config is not { IndependentGatewayEnabled: true, ExitIpAllowlistEnabled: false, ExitIpAllowlistStarted: false } ||
            _config.ExitIpAllowlist is { Count: > 0 } || !string.IsNullOrWhiteSpace(_config.ExpectedExitIp) ||
            report.Network.IndependentGateway is not { SupportsExitIpAllowlist: true } exit ||
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow) ||
            !_configStore.IsCurrent(_configFingerprint)) return;
        try
        {
            _configStore.Save(_config with { ExitIpAllowlistEnabled = true, ExitIpAllowlist = [exit.Ip] }, true);
            // This exit is the one just verified, so the report stays valid.
            if (!_configStore.TryReloadIfChanged(ref _configFingerprint, out var saved)) return;
            _config = saved;
            ConfigLoaded?.Invoke(_config, false);
            _logger.LogAction("exit-allowlist", "started", 0, enabled: _config.LoggingEnabled);
        }
        catch (Exception)
        {
            // The next check tries again.
            _logger.LogAction("exit-allowlist", "fail", 0, enabled: _config.LoggingEnabled);
        }
    }

    /// <summary>
    /// Asks about an exit that only waits for the user, and checks again after a yes.
    /// Null when the user declined or when there is no new result.
    /// </summary>
    private async Task<ClaudeDamnReport?> ConfirmExitAsync(ClaudeDamnReport? report)
    {
        while (report is not null && PendingExit(report) is { } exit)
            report = await AcceptExitAsync(exit) ? await RunCheckAsync(true) : null;
        return report;
    }

    private async Task<bool> AcceptExitAsync(GatewayHealth exit)
    {
        _prompt.ShowMainWindow();
        var known = _config.ExitIpAllowlist is { Count: > 0 } list ? string.Join("、", list.TakeLast(3)) : "无";
        if (!_prompt.Confirm("出口 IP 已变化",
            $"新出口：{exit.Ip}（{exit.Country}）\n已确认的出口：{known}\n\n" +
            "确认之前，Claude 保持断网。确认后会记住这个出口，以后不再询问。\n\n" +
            "如果不是你换的节点，请取消，并检查代理客户端。", action: "使用新出口"))
        {
            State.StatusLine = $"新出口 {exit.Ip} 尚未确认，Claude 保持断网";
            return false;
        }
        if (!await EnterCheckAsync()) return false;
        try
        {
            SyncExternalConfigIfChanged();
            _configStore.Save(_config with { ExitIpAllowlist = [.. _config.ExitIpAllowlist ?? [], exit.Ip] }, true);
            SyncExternalConfigIfChanged();
            _logger.LogAction("exit-allowlist", "confirmed", 0, enabled: _config.LoggingEnabled);
            return true;
        }
        catch (Exception ex)
        {
            _prompt.Alert("新出口未确认", $"无法保存出口 IP 白名单：{ex.Message}");
            return false;
        }
        finally { _checkGate.Release(); }
    }

    // ---------------------------------------------------------------- protection decisions

    private async Task TerminateLocallyAsync(ClaudeDamnReport report, bool cli)
    {
        // The fallback operates on the intersection of two snapshots. A child in another group is never included.
        var current = await ReadGroupAsync(cli);
        foreach (var process in current)
            if (report.ProtectedProcesses.Contains(process)) _services.TerminateOwned(process);
    }

    private async Task<HelperCallResult> SendProtectionAsync(string command, ClaudeDamnReport report)
    {
        try { return await SendHelperAsync(command, report); }
        catch (Exception ex) { return new(false, ex.Message, null); }
    }

    // Older helpers must reject this narrower command instead of applying their all-CLI block.
    private string CliBlockCommand => _config.GatewayT3Only ? "cli-block-t3" : "cli-block";

    private async Task BlockCliAsync(ClaudeDamnReport report, IReadOnlyList<CheckResult> failures, string? trigger)
    {
        var original = State.CliTrip;
        var at = DateTimeOffset.UtcNow;
        // The helper independently resolves identities and ends only CLI relay streams and processes.
        var result = await SendProtectionAsync(CliBlockCommand, report);
        if (!result.Success) await TerminateLocallyAsync(report, cli: true);
        State.CliTrip = original is null
            ? BlockNotice.Create(failures, trigger, result.Success ? null : result.Detail, at)
            : original with { Unconfirmed = !result.Success };
        SaveCliState();
        SetBlockedBadge();
        if (original is null) RecordNetworkEvent(NetworkEventKind.CliBlocked, BlockReason.Of(failures, trigger, gateway: true));
        if (!result.Success) RecordNetworkEvent(NetworkEventKind.CliBlockUnconfirmed);
        _logger.LogAction(original is null ? "cli-trip-block" : "cli-enforce-block",
            result.Success ? "blocked" : "unconfirmed", 0, report.Checks, _config.LoggingEnabled);
        if (original is null || original.Unconfirmed == result.Success)
            Notifier?.Notify(result.Success ? "Claude CLI 已阻断" : "Claude CLI 阻断未确认",
                original is null ? BlockNotice.Notification(failures, trigger) : "请在首页检查 Claude CLI 的阻断状态。",
                warning: true, timeoutMs: 8000);
    }

    private async Task BlockAndNotifyAsync(ClaudeDamnReport report, IReadOnlyList<CheckResult> failures, string? trigger)
    {
        var original = _trip;
        var relaunched = original is not null && report.ProtectedProcesses.Count > 0;
        var firewall = await SendProtectionAsync("apply-block", report);
        var at = DateTimeOffset.UtcNow;
        if (!(await SendProtectionAsync("terminate-tree", report)).Success)
            await TerminateLocallyAsync(report, cli: false);
        // A relaunch or a retry while locked must not replace the original cause with a
        // generic failure, especially when the new network checks are healthy.
        var error = firewall.Success ? null : firewall.Detail;
        _trip = original?.WithFirewall(error) ?? BlockNotice.Create(failures, trigger, error, at);
        SetBlockedBadge();

        SaveClaudeDamnState(report.ObservedAt);
        if (original is null) RecordNetworkEvent(NetworkEventKind.Blocked, BlockReason.Of(failures, trigger, _config.IndependentGatewayEnabled));
        _logger.LogAction(original is null ? "trip-block" : "enforce-block", firewall.Success ? "blocked" : "block-failed-terminated",
            0, report.Checks, _config.LoggingEnabled);
        // A retry repeats with every check until the helper confirms the block. Only its result is news.
        if (original is not null && !relaunched && original.Unconfirmed != firewall.Success) return;
        if (!firewall.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
        Notifier?.Notify(firewall.Success ? "已触发 Claude 保护阻断" : "已触发 Claude 保护，防火墙阻断未确认",
            original is null ? BlockNotice.Notification(failures, trigger)
                : relaunched ? "阻断尚未解除，已请求终止重新启动的 Claude。请先检查并解除阻断。"
                : "请在首页检查 Claude Desktop 的阻断状态。", warning: true, timeoutMs: 8000);
    }

    private void SetBlockedBadge()
    {
        var label = _blocked && State.CliBlocked ? "双端" : State.CliBlocked ? "CLI " : _config.ProtectCli ? "Desktop " : "";
        if (_trip is { Unconfirmed: true } || State.CliTrip is { Unconfirmed: true })
            SetBadge(label + "阻断未确认", "StatusErrorBackgroundBrush", "StatusErrorBrush");
        else
            SetBadge(label + "已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
    }

    private void SetBadge(string text, string backgroundKey, string foregroundKey) =>
        State.Badge = new ProtectionBadgeState(text, backgroundKey, foregroundKey);

    private void SetReportProtectionState(ClaudeDamnReport report)
    {
        if (_blocked || State.CliBlocked) SetBlockedBadge();
        else if (PendingExit(report) is not null) SetBadge("等待确认出口", "StatusWarnBackgroundBrush", "StatusWarnBrush");
        else if (State.GatewayWaiting) SetBadge("等待网关恢复", "StatusWarnBackgroundBrush", "StatusWarnBrush");
        else if (report.Cli is { } cli && GetEffectiveBlockingFailures(cli).Count > 0 &&
            GetEffectiveBlockingFailures(report).Count == 0)
            SetBadge("CLI 异常", "StatusErrorBackgroundBrush", "StatusErrorBrush");
        else State.Badge = UiPresentationState.ComputeBadge(report, blocked: false, _ignoreWebRtc);
    }

    private void SaveCliState()
    {
        var state = _stateStore.Load();
        _stateStore.Save(State.CliTrip?.ApplyCliTo(state) ?? state.WithoutCliBlock());
    }

    private void ClearTrip(DateTimeOffset? lastCheckedAt)
    {
        _trip = null;
        SaveClaudeDamnState(lastCheckedAt);
        // Present() restores a block it finds in the report, and a failed check presents this one again.
        if (_lastReport is { Network.DesktopRelayBlocked: true } last)
            _lastReport = last with { Network = last.Network with { DesktopRelayBlocked = false } };
    }

    private async Task ApplyProtectionDecisionAsync(ClaudeDamnReport report, string? trigger = null)
    {
        if (report.Network.LiveRoutes is { } audit && audit.LogKey != _lastLoggedAudit &&
            report.Checks.Any(c => c.Id == ClaudeDamnCheckIds.LiveRoutes && !c.IsCached))
        {
            _logger.LogRouteAudit(audit, _config.LoggingEnabled);
            _lastLoggedAudit = _config.LoggingEnabled ? audit.LogKey : null;
        }
        var cli = _config.ProtectCli ? report.Cli : null;
        var refreshDesktop = _blocked || GetEffectiveBlockingFailures(report).Count > 0;
        var refreshCli = cli is not null && (State.CliBlocked || GetEffectiveBlockingFailures(cli).Count > 0);
        if (trigger is null && (refreshDesktop || refreshCli))
        {
            // Keep sampled evidence intact for diagnostics. Only enforce against current identities.
            var version = _networkChanges.Version;
            var desktopRead = refreshDesktop ? ReadGroupAsync(false) : null;
            var cliProcesses = refreshCli ? await ReadGroupAsync(true) : null;
            var desktopProcesses = desktopRead is null ? null : await desktopRead;
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(report, _lastReport)) return;
            if (desktopProcesses is not null) report = report with { ProtectedProcesses = desktopProcesses };
            if (cliProcesses is not null) cli = cli! with { ProtectedProcesses = cliProcesses };
        }

        var desktopDecision = ProtectionPolicyEvaluator.Evaluate(report, _blocked, _ignoreWebRtc);
        var cliDecision = cli is null ? null : ProtectionPolicyEvaluator.Evaluate(cli, State.CliBlocked, false);
        var now = DateTimeOffset.UtcNow;
        bool CanWait(ClaudeDamnReport side, ProtectionDecision decision) =>
            decision.Action == ProtectionAction.ApplyBlockAndTerminate && trigger is null &&
            ProtectionPolicyEvaluator.CanWaitForGateway(_config, side, now);
        var waitDesktop = CanWait(report, desktopDecision);
        var waitCli = cli is not null && CanWait(cli, cliDecision!);
        // One paused upstream has one deadline. A healthy/idle side must never reset its peer's timer.
        var waiting = UpdateGatewayWait(waitDesktop || waitCli, report, desktopDecision.BlockingFailures.Count == 0 &&
            (cliDecision is null || cliDecision.BlockingFailures.Count == 0));
        static bool Cut(ProtectionDecision decision) => decision.Action is
            ProtectionAction.ApplyBlockAndTerminate or ProtectionAction.EnforceExistingBlockTerminateOnly;

        // Submit both commands before waiting for either response. The helper serializes firewall mutations.
        // A block the helper did not confirm is repeated, or the gateway could still serve a relaunched client.
        var cutCli = cli is not null && cliDecision is not null && !(waitCli && waiting) &&
            (Cut(cliDecision) || State.CliTrip is { Unconfirmed: true } && cli.Network.HelperAlive);
        var cliBlock = cutCli ? BlockCliAsync(cli!, cliDecision!.BlockingFailures, trigger) : Task.CompletedTask;
        if (!(waitDesktop && waiting) &&
            (Cut(desktopDecision) || _trip is { Unconfirmed: true } && report.Network.HelperAlive))
            await BlockAndNotifyAsync(report, desktopDecision.BlockingFailures, trigger);
        await cliBlock;
        NotifyPendingExit(report);
        SetReportProtectionState(report);
        SaveClaudeDamnState(report.ObservedAt);
    }

    private GatewayHealth? PendingExit(ClaudeDamnReport report) =>
        ProtectionPolicyEvaluator.PendingExit(_config, report.Network.IndependentGateway);

    // Also without a running Claude, because its web pages stay cut as well. One balloon per exit is enough.
    private void NotifyPendingExit(ClaudeDamnReport report)
    {
        if (report.Network.IndependentGateway is { Ready: true }) _notifiedExit = null;
        if (PendingExit(report) is not { } exit) return;
        State.StatusLine = $"出口 IP 已变为 {exit.Ip}（{exit.Country}），已暂停转发，确认后恢复";
        if (exit.Ip == _notifiedExit) return;
        _notifiedExit = exit.Ip;
        Notifier?.Notify("出口 IP 已变化", $"新出口 {exit.Ip}（{exit.Country}）。Claude 已断网，点击这里打开主窗口确认。",
            warning: true, timeoutMs: 8000);
    }

    private void ResetGatewayWait(bool recovered)
    {
        if (State.GatewayWaiting && recovered)
            _logger.LogAction("gateway-hold", "recovered",
                (long)Stopwatch.GetElapsedTime(_gatewayHoldStarted).TotalMilliseconds, enabled: _config.LoggingEnabled);
        _gatewayHold.Stop();
        State.GatewayWaiting = false;
        _gatewayHoldExpired = false;
    }

    private bool UpdateGatewayWait(bool eligible, ClaudeDamnReport report, bool recovered)
    {
        if (!eligible)
        {
            ResetGatewayWait(recovered);
            return false;
        }
        if (PendingExit(report) is not null)
        {
            // Only the user can end this one, so it has no deadline. A later outage gets the whole grace.
            _gatewayHold.Stop();
            _gatewayHoldExpired = false;
            if (!State.GatewayWaiting)
            {
                _gatewayHoldStarted = Stopwatch.GetTimestamp();
                _logger.LogAction("gateway-hold", "unconfirmed-exit", 0, report.AllChecks, _config.LoggingEnabled);
            }
            State.GatewayWaiting = true;
            return true;
        }
        if (_gatewayHoldExpired || _gatewayHold.IsEnabled && Stopwatch.GetElapsedTime(_gatewayHoldStarted) >= _gatewayHold.Interval)
        {
            _gatewayHold.Stop();
            _gatewayHoldExpired = true;
            State.GatewayWaiting = false;
            return false;
        }
        if (!_gatewayHold.IsEnabled)
        {
            _gatewayHoldStarted = Stopwatch.GetTimestamp();
            _gatewayHold.Start();
            State.GatewayWaiting = true;
            _logger.LogAction("gateway-hold", "waiting", 0, report.AllChecks, _config.LoggingEnabled);
        }
        State.StatusLine = $"独立网关已暂停转发，正在等待恢复（最多 {_gatewayHold.Interval.TotalSeconds:0} 秒），超时将断开受影响的会话";
        return true;
    }

    /// <summary>Each side needs its own manual, helper-confirmed recovery.</summary>
    public Task<bool> RecoverAsync() => RunExclusiveAsync("正在执行完整检查以确认解除阻断…", () => RecoverCoreAsync(cli: false));
    public Task<bool> RecoverCliAsync() => RunExclusiveAsync("正在检查并恢复 Claude CLI…", () => RecoverCoreAsync(cli: true));

    private async Task RecoverCoreAsync(bool cli)
    {
        var report = await RunCheckAsync(true);
        if (report is null)
        {
            return;
        }

        if (!report.Network.HelperAlive && (await EnsureHelperAvailableAsync()).Success)
        {
            if (!_timezoneRecoveryReady)
            {
                _timezoneRecoveryReady = await RestoreStaleTimezoneAsync();
            }

            report = await RunCheckAsync(true);
            if (report is null)
            {
                return;
            }
        }

        // The optional TCP-only refresh closes Desktop processes. Never run it on behalf of the CLI.
        var (refreshWfp, refreshTcpOnly) = cli ? (false, false) :
            ProtectionPolicyEvaluator.NeedsRecoveryPolicyRefresh(_config, report);
        var refreshedPolicy = false;
        if (refreshWfp)
        {
            var wfpRes = await SendHelperAsync(
                "wfp-enable",
                report,
                adapterGuid: report.Network.AdapterGuid,
                allowLoopback: _config.WfpAllowLoopback);
            _logger.LogAction("recover-wfp-refresh", wfpRes.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
            if (wfpRes.Success)
            {
                refreshedPolicy = true;
            }
        }

        if (refreshTcpOnly)
        {
            var tcpRes = await SendHelperAsync("tcp-only-enable", null);
            _logger.LogAction("recover-tcp-only-refresh", tcpRes.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
            if (tcpRes.Success)
            {
                refreshedPolicy = true;
            }
        }

        if (refreshedPolicy)
        {
            report = await RunCheckAsync(true);
            if (report is null)
            {
                return;
            }
        }

        report = await ConfirmExitAsync(report);
        if (report is null) return;

        var side = cli ? report.Cli : report;
        if (side is null || cli && !_config.ProtectCli)
        {
            _prompt.Alert("暂不可恢复 Claude CLI", "请先启用独立网关和 Claude CLI 防护，并完成检查。");
            return;
        }
        var decision = ProtectionPolicyEvaluator.Evaluate(side, cli ? State.CliBlocked : _blocked, _ignoreWebRtc, allowClearBlock: true);
        if (decision.BlockingFailures.Count > 0)
        {
            _prompt.Alert(cli ? "暂不可恢复 Claude CLI" : "暂不可解除阻断", $"仍有阻断项未通过，保持阻断状态：\n{decision.TripReason}");
            return;
        }

        if (!await EnterCheckAsync()) return;
        try
        {
            var version = _networkChanges.Version;
            bool Current() => !_fullCheckPending && NetworkCurrent(version) && ReferenceEquals(report, _lastReport) &&
                _configStore.IsCurrent(_configFingerprint) && (!cli || _config.ProtectCli) &&
                ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, side, DateTimeOffset.UtcNow);
            if (!Current())
            {
                State.StatusLine = "网络或配置变化，或出口证明过期，请重新检查后解除阻断";
                return;
            }

            var restoreCommand = cli ? CliBlockCommand : "apply-block";
            var helperResult = await SendProtectionAsync(cli ? "cli-clear-block" : "clear-block", side);
            if (!Current())
            {
                var restored = await SendProtectionAsync(restoreCommand, side);
                if (!restored.Success)
                    RecordNetworkEvent(cli ? NetworkEventKind.CliBlockUnconfirmed : NetworkEventKind.BlockUnconfirmed);
                State.StatusLine = restored.Success ? "解除阻断时网络或配置变化，已重新阻断" : "恢复过程中状态变化，未能确认防火墙阻断";
                var original = cli ? State.CliTrip : _trip;
                var notice = original is null ? new BlockNotice(State.StatusLine, DateTimeOffset.UtcNow, !restored.Success)
                    : original with { Unconfirmed = !restored.Success };
                if (cli) { State.CliTrip = notice; SaveCliState(); }
                else { _trip = notice; SaveClaudeDamnState(report.ObservedAt); }
                SetBlockedBadge();
                return;
            }
            if (!helperResult.Success)
            {
                State.StatusLine = $"解除阻断失败：{helperResult.Detail}";
                _prompt.Alert("恢复失败", $"无法解除{(cli ? " Claude CLI " : "防火墙")}阻断：{helperResult.Detail}");
                return;
            }

            if (cli) ClearCliTrip();
            else ClearTrip(report.ObservedAt);
            RecordNetworkEvent(cli ? NetworkEventKind.CliRecovered : NetworkEventKind.Recovered);
            Notifier?.Notify("Claude 网络守护", cli ? "已手动恢复 Claude CLI" : "已手动解除 Desktop 阻断", warning: false, timeoutMs: 3000);
            SetReportProtectionState(report);
            _logger.LogAction(cli ? "cli-recover" : "recover", "ok", 0, side.Checks, _config.LoggingEnabled);
        }
        finally { _checkGate.Release(); }
        await RunCheckAsync(false);
    }

    private void ClearCliTrip()
    {
        State.CliTrip = null;
        SaveCliState();
        // Present() restores a block it finds in the report, and a failed check presents this one again.
        if (_lastReport is { Cli: { } cli })
            _lastReport = _lastReport with { Cli = cli with { Network = cli.Network with { CliRelayBlocked = false } } };
    }

    /// <summary>Launches Claude only when the gate allows and nothing changed since the check.</summary>
    public Task<bool> LaunchClaudeAsync() => RunExclusiveAsync("正在执行安全启动前环境校验…", async () =>
    {
        var started = Stopwatch.StartNew();
        try
        {
            var version = _networkChanges.Version;
            var report = await RunCheckAsync(_lastReport is null || _fullCheckPending);
            // Desktop that is blocked needs its own recovery first, which asks by itself.
            if (report is not null && !_blocked && (report = await ConfirmExitAsync(report)) is null) return;
            var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(report, _blocked, _ignoreWebRtc);
            if (!gate.Allowed)
            {
                _prompt.ShowMainWindow();
                _prompt.Alert(
                    "禁止启动 Claude",
                    _trip is { } trip
                        ? $"{trip.Heading}\n{trip.Summary}\n\n排除异常后，请点击「检查并解除阻断」。"
                        : $"环境安全门禁已拦截 Claude 启动：\n{gate.Reason}");
                _logger.LogAction("safe-launch", "blocked", 0, report?.Checks, _config.LoggingEnabled);
                return;
            }

            var target = ClaudeInstallDiscovery.FindClaudeLaunchTarget();
            if (string.IsNullOrWhiteSpace(target))
            {
                _prompt.ShowMainWindow();
                _prompt.Alert("未找到 Claude", "未找到已安装的 Claude Desktop（传统 EXE 或 MSIX），请先安装 Claude Desktop。");
                return;
            }

            State.CurrentOperation = "正在等待 Claude 主窗口…";
            await Task.Run(() =>
            {
                if (!NetworkCurrent(version) || _blocked || !ReferenceEquals(report, _lastReport) ||
                    !_configStore.IsCurrent(_configFingerprint) ||
                    !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow))
                    throw new InvalidOperationException("网络、配置或检查结果发生变化，或出口证明过期，请重新执行安全启动");
                // While its data is still moved aside, Claude would start as if it had never been used.
                if (_accountManager.RecoverInterrupted() is { Success: false } missing)
                    throw new InvalidOperationException(missing.Message);
                ClaudeLauncher.Launch(target);
            });
            _logger.LogAction("safe-launch", "ok", started.ElapsedMilliseconds, report?.Checks, _config.LoggingEnabled);
            State.StatusLine = _config.IndependentGatewayEnabled ? "已通过安全门禁并启动 Claude · 独立网关"
                : $"已通过安全门禁并启动 Claude（绕过系统代理，由 TUN 接管；{DateTime.Now:HH:mm:ss}）";
        }
        catch (Exception ex)
        {
            _logger.LogAction("safe-launch", "failed", started.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            State.StatusLine = $"启动 Claude 失败：{ex.Message}";
            _prompt.ShowMainWindow();
            _prompt.Alert("启动失败", $"启动 Claude 失败：{ex.Message}");
        }
    });

    // ---------------------------------------------------------------- exit

    private bool ConfirmBlockedExit()
    {
        var who = _blocked && State.CliBlocked ? "Claude Desktop 和 Claude CLI" : _blocked ? "Claude Desktop" : "Claude CLI";
        _prompt.ShowMainWindow();
        return _prompt.Confirm("退出后仍保持阻断",
            $"{who} 正处于阻断状态，退出程序不会解除。\n\n" +
            $"在重新打开 claude-damn 并通过检查之前，{who} 无法联网。如需继续使用，请取消退出，先在首页检查并恢复。",
            action: "仍要退出");
    }

    /// <summary>
    /// Stops checks, ends Claude, restores timezone and network policy. A block stays: only a passed check lifts it.
    /// Raises <see cref="ExitApproved"/> on success.
    /// </summary>
    /// <param name="updating">The new version opens by itself, so there is nothing to ask.</param>
    public async Task ExitAsync(bool updating = false)
    {
        // Asked before the checks below, because other work can begin while the question is open.
        if (!updating && !_exiting && !_allowExit && (_blocked || State.CliBlocked) && !ConfirmBlockedExit())
        {
            return;
        }

        if (_exiting || _allowExit)
        {
            return;
        }

        if (OperationInProgress)
        {
            _prompt.ShowMainWindow();
            _prompt.Alert("暂不可退出", "当前正在执行账号切换、修复或策略更新，请等待当前操作完成后再退出。", warning: false);
            return;
        }

        _exiting = true;
        CancelDownload();
        State.Exiting = true;
        _timer.Stop();
        _gatewayHold.Stop();
        _checkCancellation.Cancel();
        State.StatusLine = "正在关闭 Claude 并恢复时区与网络策略…";
        await _checkGate.WaitAsync();
        try
        {
            // First, so that Claude never runs with the protection already removed. The helper ends what is left,
            // such as an elevated session, once this process is gone.
            var remaining = await _services.StopAllClaude();
            _logger.LogAction("exit-stop-claude", remaining == 0 ? "ok" : "remaining", 0, enabled: _config.LoggingEnabled);

            if (!await RestoreTimezoneAsync())
            {
                _prompt.ShowMainWindow();
                _prompt.Alert("无法退出", $"时区恢复失败：{_timezoneOperationError}");
                return;
            }

            // A block keeps its rules, including the WFP lock. The next start restores it from the saved state,
            // and so does the gateway if the helper restarts before that.
            if (!_blocked)
            {
                await SendHelperAsync("clear-block", _lastReport);
                // The managed tunnel has an independent lifetime. Keep its persistent lock across UI exits.
                if (!_config.ManagedGatewayEnabled && !_config.IndependentGatewayEnabled) await SendHelperAsync("wfp-disable", null);
            }
            if (_config.TcpOnlyEnabled || _lastReport?.Network.TcpOnlyState is "active" or "stale" or "invalid")
            {
                var tcpOnly = await SendHelperAsync("tcp-only-disable", null);
                if (!tcpOnly.Success)
                {
                    _prompt.ShowMainWindow();
                    var confirmExit = _prompt.Confirm(
                        "TCP-only 规则清理未确认",
                        $"TCP-only 托管规则未能通过助手自动清理：{tcpOnly.Detail}\n\n" +
                        "可取消退出，重连管理员助手后再清理。若继续退出，已保存的开关会保留，下次启动时重新同步。",
                        action: "继续退出");
                    if (!confirmExit)
                    {
                        return;
                    }
                }
            }

            _allowExit = true;
        }
        catch (Exception ex)
        {
            _prompt.ShowMainWindow();
            _prompt.Alert("退出失败", $"退出恢复时发生错误：{ex.Message}");
        }
        finally
        {
            _checkGate.Release();
            if (!_allowExit)
            {
                _checkCancellation.Dispose();
                _checkCancellation = new CancellationTokenSource();
                _exiting = false;
                State.Exiting = false;
                _timer.Start();
            }
        }

        if (_allowExit)
        {
            await _networkHistory.FlushAsync();
            ExitApproved?.Invoke();
        }
    }

    // ---------------------------------------------------------------- helper, timezone, state

    internal static async Task<HelperCallResult> ReadHelperStatusAsync(IHelperChannel helper, string adapterGuid,
        bool allowLoopback, CancellationToken cancellationToken, bool independent = false)
    {
        // Other modes share a five-second budget. In independent mode only
        // the authenticated command that pauses the relay gets its own retry.
        async Task<HelperCallResult> Read(string command, int timeoutMs, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return await helper.SendAsync(command, null, adapterGuid: adapterGuid, allowLoopback: allowLoopback,
                    timeoutMs: timeoutMs, cancellationToken: token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(false, "管理员助手状态查询超时", null, TransportFailure: true);
            }
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(5_000);
        var first = await Read("status", 5_000, budget.Token);
        if (first.Success || !first.TransportFailure) return first;
        if (!independent) return await Read("status", 5_000, budget.Token);

        using var retry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        retry.CancelAfter(3_000);
        return await Read("gateway-status-retry", 3_000, retry.Token);
    }

    private async Task<HelperStatusSnapshot?> QueryHelperStatusAsync(
        string adapterGuid,
        bool allowLoopback,
        CancellationToken cancellationToken)
    {
        var result = await ReadHelperStatusAsync(_helper, adapterGuid, allowLoopback, cancellationToken,
            _config.IndependentGatewayEnabled);
        if (result.Success && result.TcpOnlyState == "active") _nextTcpRefresh = 0;
        if (result.Success && result.TcpOnlyState == "stale" && _config.TcpOnlyEnabled &&
            !_exiting && !_allowExit && Environment.TickCount64 >= _nextTcpRefresh)
        {
            _nextTcpRefresh = Environment.TickCount64 + 30_000;
            var refresh = await _helper.SendAsync("tcp-only-refresh", null, cancellationToken: cancellationToken);
            _logger.LogAction("auto-tcp-only-refresh", refresh.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
            if (refresh.Success)
                result = await ReadHelperStatusAsync(_helper, adapterGuid, allowLoopback, cancellationToken,
                    _config.IndependentGatewayEnabled);
        }
        if (!result.Success)
        {
            return new HelperStatusSnapshot(
                HelperAlive: false,
                HelperDetail: $"管理员助手离线或未响应：{result.Detail}",
                WfpState: null,
                WfpDetail: null,
                FirewallApiOk: false,
                FirewallActiveRuleCount: 0,
                FirewallDetail: "管理员助手离线，无法核验防火墙规则");
        }

        return new HelperStatusSnapshot(
            HelperAlive: true,
            HelperDetail: result.HelperDetail ?? "管理员助手受限命名管道在线",
            WfpState: result.WfpState,
            WfpDetail: result.WfpDetail,
            FirewallApiOk: result.FirewallApiOk ?? false,
            FirewallActiveRuleCount: result.FirewallActiveRuleCount ?? 0,
            FirewallDetail: result.FirewallDetail ?? string.Empty,
            FirewallPolicyEffective: result.FirewallPolicyEffective,
            TcpOnlyState: result.TcpOnlyState,
            TcpOnlyDetail: result.TcpOnlyDetail ?? string.Empty,
            GatewayReady: result.GatewayReady,
            CliProtectionIssue: result.CliIssue,
            CliRelayBlocked: result.CliRelayBlocked,
            T3OnlyBound: result.T3OnlyBound,
            DesktopRelayBlocked: result.DesktopRelayBlocked);
    }

    private async Task<HelperCallResult> ApplySavedTcpOnlyAsync()
    {
        var result = await SendHelperAsync(_config.TcpOnlyEnabled ? "tcp-only-enable" : "tcp-only-disable", null);
        if (!result.Success)
            AppendToolOutput("[警告] TCP-only 策略未确认：" + result.Detail);
        return result;
    }

    private async Task<bool> RestoreStaleTimezoneAsync(ClaudeDamnState? state = null)
    {
        state ??= _stateStore.Load();
        if (!state.TimezoneOverrideActive ||
            string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone))
        {
            return true;
        }

        var result = await SendHelperAsync(
            "restore-timezone",
            null,
            timezoneId: state.OriginalWindowsTimezone);
        if (!result.Success)
        {
            _timezoneOperationError = $"上次时区未恢复：{result.Detail}";
            return false;
        }

        _stateStore.Save(state with
        {
            TimezoneOverrideActive = false,
            OriginalWindowsTimezone = null,
            AppliedWindowsTimezone = null,
            TimezoneOverrideAt = null
        });
        return true;
    }

    private async Task<HelperCallResult> EnsureHelperAvailableAsync()
    {
        var status = await _helper.EnsureStartedAsync();
        if (!status.Success)
        {
            _timezoneOperationError = status.Detail;
        }

        return status;
    }

    /// <summary>
    /// Starts the enabled gateway again after an update or a restart of the helper. It forwards nothing before its own
    /// exit probe passes and keeps a saved block, so a failure here leaves the first check to end Claude as before.
    /// </summary>
    private Task RestoreGatewayAsync(HelperCallResult helper) =>
        !_config.IndependentGatewayEnabled || _config.ManagedGatewayEnabled || !helper.SupportsGatewayMonitoring ||
        _config.GatewayToolPaths is { Count: > 0 } && !helper.SupportsGatewayTools ||
        _config.ProtectCli && helper.CliIssue is not null || _config.GatewayT3Only && !helper.SupportsT3Only
            ? Task.CompletedTask
            : RunExclusiveAsync("正在恢复独立网关…", async () =>
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    if (Gateway.Read() is null || await ReadFlowAsync(_checkCancellation.Token) is not null) return;
                    if (!await EnterCheckAsync()) return;
                    HelperCallResult result;
                    try { result = await _helper.SendAsync("gateway-start-claude", null, timeoutMs: 20000); }
                    finally { _checkGate.Release(); }
                    _logger.LogAction("gateway-restore", result.Success ? "ok" : "fail", watch.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
                    if (!result.Success) AppendToolOutput("[警告] 独立网关未能自动恢复：" + result.Detail);
                }
                catch (OperationCanceledException) when (_exiting) { }
                catch (Exception ex)
                {
                    _logger.LogAction("gateway-restore", "fail", watch.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
                    AppendToolOutput("[警告] 独立网关未能自动恢复：" + ex.Message);
                }
            });

    private async Task EnsureExitTimezoneAsync(ClaudeDamnReport report)
    {
        var target = report.Network.ExitWindowsTimezone;
        if (string.IsNullOrWhiteSpace(target))
        {
            _timezoneOperationError = "无法取得出口 IP 对应的 Windows 时区，未修改系统时区";
            Present(report);
            return;
        }

        var current = report.Network.CurrentWindowsTimezone;
        if (string.IsNullOrWhiteSpace(current))
        {
            _timezoneOperationError = "无法读取当前 Windows 时区，未修改系统时区";
            Present(report);
            return;
        }

        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            _timezoneOperationError = string.Empty;
            State.TimezoneStatus = $"已匹配：{current}";
            return;
        }

        var state = _stateStore.Load();
        var originalTimezone = state.TimezoneOverrideActive && !string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone)
            ? state.OriginalWindowsTimezone
            : current;
        var updatedState = state with
        {
            TimezoneOverrideActive = true,
            OriginalWindowsTimezone = originalTimezone,
            AppliedWindowsTimezone = target,
            TimezoneOverrideAt = DateTimeOffset.UtcNow
        };
        _stateStore.Save(updatedState);

        var result = await SendHelperAsync("apply-timezone", report, timezoneId: target);
        if (!result.Success)
        {
            _timezoneOperationError = $"系统时区修改失败：{result.Detail}";
            if (!state.TimezoneOverrideActive)
            {
                _stateStore.Save(state with
                {
                    TimezoneOverrideActive = false,
                    OriginalWindowsTimezone = null,
                    AppliedWindowsTimezone = null,
                    TimezoneOverrideAt = null
                });
            }
            else
            {
                _stateStore.Save(state);
            }

            if (ReferenceEquals(_lastReport, report)) Present(report);
            return;
        }

        _timezoneOperationError = string.Empty;
        if (ReferenceEquals(_lastReport, report)) ApplyTimezoneResultToReport(report, target);
        State.TimezoneStatus = $"已临时切换：{target}，退出时恢复 {originalTimezone}";
    }

    private void ApplyTimezoneResultToReport(ClaudeDamnReport report, string target)
    {
        var checks = report.Checks
            .Select(check => check.Id == ClaudeDamnCheckIds.Timezone
                ? check with
                {
                    Status = CheckStatus.Ok,
                    Detail = $"系统时区 {target}，出口时区 {report.Network.ExitTimezone}",
                    Evidence = new Dictionary<string, string>(check.Evidence) { ["current_win"] = target }
                }
                : check)
            .ToArray();
        var updatedReport = report with
        {
            Checks = checks,
            Network = report.Network with
            {
                CurrentWindowsTimezone = target
            }
        };
        _lastReport = updatedReport;
        Present(updatedReport);
        SaveClaudeDamnState(updatedReport.ObservedAt);
    }

    private async Task<bool> RestoreTimezoneAsync()
    {
        var state = _stateStore.Load();
        if (!state.TimezoneOverrideActive ||
            string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone))
        {
            _timezoneOperationError = string.Empty;
            return true;
        }

        var result = await SendHelperAsync(
            "restore-timezone",
            null,
            timezoneId: state.OriginalWindowsTimezone);
        if (!result.Success)
        {
            _timezoneOperationError = result.Detail;
            return false;
        }

        _stateStore.Save(state with
        {
            TimezoneOverrideActive = false,
            OriginalWindowsTimezone = null,
            AppliedWindowsTimezone = null,
            TimezoneOverrideAt = null
        });
        _timezoneOperationError = string.Empty;
        return true;
    }

    private void SaveClaudeDamnState(DateTimeOffset? lastCheckedAt)
    {
        var state = _stateStore.Load() with { LastCheckedAt = lastCheckedAt };
        _stateStore.Save(_trip?.ApplyTo(state) ?? state with { Blocked = false, TripReason = string.Empty, BlockedAt = null });
    }

    private Task<HelperCallResult> SendHelperAsync(
        string command,
        ClaudeDamnReport? report,
        string? timezoneId = null,
        string? adapterGuid = null,
        bool allowLoopback = false,
        IReadOnlyList<string>? adapterNames = null) =>
        _helper.SendAsync(command, report, timezoneId, adapterGuid, allowLoopback, adapterNames);

    // ---------------------------------------------------------------- config

    /// <summary>Reloads config.json if another process changed it. Marks evidence stale and forces a full check.</summary>
    public bool SyncExternalConfigIfChanged()
    {
        if (!_configStore.TryReloadIfChanged(ref _configFingerprint, out var reloaded))
        {
            return false;
        }

        _config = reloaded;
        // A CLI command may have explicitly disabled the protection and removed its own block.
        State.CliTrip = BlockNotice.RestoreCli(_stateStore.Load());
        if (_lastReport is not null)
        {
            _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, 0, false);
            if (!_config.ProtectCli) _lastReport = _lastReport with { Cli = null };
            Present(_lastReport);
        }
        RecordNetworkEvent(NetworkEventKind.SettingsChanged);
        _timer.Interval = SettingsService.MonitorInterval(_config);
        ConfigLoaded?.Invoke(_config, false);
        _fullCheckPending = true;
        return true;
    }

    // ---------------------------------------------------------------- network events

    private void StartNetworkEvents()
    {
        _proofTimer.Tick += (_, _) =>
        {
            _proofTimer.Stop();
            if (_config.ClaudeRoutingEnabled && !_exiting && !_allowExit)
                _networkChanges.Invalidate(NetworkEventKind.Expired);
        };
        _networkTimer.Tick += async (_, _) =>
        {
            _networkTimer.Stop();
            if (!_exiting && !_allowExit && _fullCheckPending) await RunCheckAsync(true);
        };
        _networkChanges.Changed += (version, reason) =>
        {
            if (_dispatcher.HasShutdownStarted) return;
            _dispatcher.InvokeAsync(() =>
            {
                if (_exiting || _allowExit || version != _networkChanges.Version) return;
                _handledVersion = version;
                RecordNetworkEvent(reason);
                _networkCycle.Cancel();
                _networkCycle.Dispose();
                _networkCycle = new();
                _fullCheckPending = true;
                NetworkInvalidated?.Invoke();
                if (_lastReport is not null)
                {
                    _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, 0, false);
                    Present(_lastReport);
                }
                State.StatusLine = $"{new NetworkEvent(DateTimeOffset.UtcNow, reason).Description}，上轮结果已失效，等待重新检查";
                _networkTimer.Stop();
                _networkTimer.Start();
                if (_config.ClaudeRoutingEnabled && !_blocked && _lastReport is not null)
                    _ = ProtectDuringChangeAsync(version, _lastReport, reason);
            }, DispatcherPriority.Send);
        };
        if (_services.WatchSystem) _networkChanges.Start();
        State.RouteNotificationsActive = _networkChanges.RouteNotificationsActive;
        if (!_networkChanges.RouteNotificationsActive)
            RecordNetworkEvent(NetworkEventKind.ListenerUnavailable);
    }

    private async Task ProtectDuringChangeAsync(long version, ClaudeDamnReport stale, NetworkEventKind reason)
    {
        if (!await EnterCheckAsync()) return;
        try
        {
            if (_blocked || !NetworkCurrent(version) || !ReferenceEquals(stale, _lastReport)) return;
            var processes = await Task.Run(_services.FindClaudeProcesses);
            if (processes.Count > 0 && NetworkCurrent(version) && !_exiting && _config.ClaudeRoutingEnabled)
                await ApplyProtectionDecisionAsync(stale with { ProtectedProcesses = processes },
                    trigger: $"{new NetworkEvent(DateTimeOffset.UtcNow, reason).Description}，无法继续确认 Claude 使用指定出口");
        }
        catch (Exception)
        {
            RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private void ScheduleProofExpiry(ClaudeDamnReport report)
    {
        _proofTimer.Stop();
        if (!_config.ClaudeRoutingEnabled || report.Network.ClaudeEgress is not { } proof ||
            !report.Checks.Any(check => check.Id == ClaudeDamnCheckIds.ClaudeRouting && check.Status == CheckStatus.Ok))
            return;
        var remaining = ProtectionPolicyEvaluator.RoutingValidity - (DateTimeOffset.UtcNow - proof.ObservedAt);
        _proofTimer.Interval = remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
        _proofTimer.Start();
    }

    /// <summary>Raises a network change as the OS listener would. For tests.</summary>
    internal void SimulateNetworkChange(NetworkEventKind kind) => _networkChanges.Invalidate(kind);

    private bool NetworkCurrent(long version) => _networkChanges.Current(version, Interlocked.Read(ref _handledVersion));

    private void RecordNetworkEvent(NetworkEventKind kind, BlockReason? reason = null)
    {
        if (_networkEvents.Count >= 30) _networkEvents.Dequeue();
        _networkEvents.Enqueue(new(DateTimeOffset.UtcNow, kind, reason));
        _networkHistory.Record(kind, _config.LoggingEnabled, reason);
        State.NetworkEventRevision++;
    }

    /// <summary>Network events for the history view: persisted history when logging is on, otherwise this run only.</summary>
    public (IReadOnlyList<NetworkEvent> Events, string Summary) NetworkHistoryFor(int days)
    {
        var events = _config.LoggingEnabled ? _networkHistory.Recent(days) : _networkEvents.Reverse().ToArray();
        var prefix = !_config.LoggingEnabled ? "本次运行 · 未写入磁盘" :
            _networkHistory.StorageUnavailable ? "历史文件不可用" : $"近 {days} 天";
        return (events, $"{prefix} · {events.Count} 条 · 阻断 {events.Count(item => item.Kind is NetworkEventKind.Blocked or NetworkEventKind.CliBlocked)} 次");
    }

    public async Task ShowPrivacyAuditAsync()
    {
        EmitTool("正在本机分析工具记录…", append: false);
        try
        {
            var report = await Task.Run(() => PrivacyTranscriptReader.Read(1));
            EmitTool(report.Text, append: false);
        }
        catch (Exception)
        {
            EmitTool("[失败] 无法完成本地隐私审计，请检查会话目录的读取权限。", append: false);
        }
    }

    /// <summary>Past blocks with their cause, for the tools page. Read-only, so not exclusive.</summary>
    public async Task ShowBlockHistoryAsync()
    {
        const int days = 7;
        try
        {
            var (events, _) = NetworkHistoryFor(days);
            var period = !_config.LoggingEnabled ? "本次运行（日志已关闭）" :
                _networkHistory.StorageUnavailable ? "历史文件不可用，本次运行" : $"近 {days} 天";
            EmitTool(await Task.Run(() => BlockHistory.Report(BlockHistory.Read(events, _logger.ReadBlocks()), period, limit: 20)), append: false);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] 读取阻断记录失败：{ex.Message}", append: false);
        }
    }

    private void TrackNetworkStatus(ClaudeDamnReport report)
    {
        var routing = report.Checks.FirstOrDefault(check => check.Id == ClaudeDamnCheckIds.ClaudeRouting);
        if (routing?.Status != _lastRoutingStatus)
        {
            _lastRoutingStatus = routing?.Status;
            RecordNetworkEvent(routing?.Status switch
            {
                null => NetworkEventKind.RoutingOff,
                CheckStatus.Ok => NetworkEventKind.RoutingOk,
                CheckStatus.Fail => NetworkEventKind.RoutingFailed,
                _ => NetworkEventKind.RoutingUnknown
            });
        }
        if (report.Checks.Any(check => check.Evidence.ContainsKey("stale"))) return;
        if (_helperOnline != report.Network.HelperAlive)
        {
            if (_helperOnline is not null || !report.Network.HelperAlive)
                RecordNetworkEvent(report.Network.HelperAlive ? NetworkEventKind.HelperOnline : NetworkEventKind.HelperOffline);
            _helperOnline = report.Network.HelperAlive;
        }
        var routes = report.Network.ClaudeEgress?.Routes;
        if (_previousRoutes is not null && routes is not null && !_previousRoutes.SequenceEqual(routes))
            RecordNetworkEvent(NetworkEventKind.PathChanged);
        _previousRoutes = routes;
    }
}
