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
    private readonly ClaudeDamnUpdateService _updateService = new();
    private CancellationTokenSource? _downloadCancellation;
    private readonly TaskCompletionSource<bool> _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly DispatcherTimer _timer;
    private readonly NetworkChanges _networkChanges = new();
    private readonly DispatcherTimer _networkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _proofTimer = new(DispatcherPriority.Send);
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
        _processMonitor = services.WatchSystem ? new WindowsClaudeProcessMonitor() : null;
        State = new AppState();

        _config = _configStore.Load(out _configFingerprint);
        _networkHistory = new NetworkHistory(_logger);
        _checks = services.CreateCheckRunner(QueryHelperStatusAsync);

        var state = _stateStore.Load();
        State.Trip = BlockNotice.Restore(state);
        State.IgnoreWebRtc = state.IgnoreWebRtc;
        if (State.Trip is not null) SetBlockedBadge();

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
        };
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

    /// <summary>Startup sequence formerly run on MainWindow.Loaded.</summary>
    public async Task StartAsync()
    {
        var helperReady = await EnsureHelperAvailableAsync();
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
        await RunCheckAsync(true);
    }

    public void StartBackgroundUpdateCheck()
    {
        if (_services.CheckUpdatesOnStart && !_exiting && !_allowExit)
        {
            _ = CheckForUpdatesAsync(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closedSignal.TrySetResult(true);
        _timer.Stop();
        _networkTimer.Stop();
        _proofTimer.Stop();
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
        RunExclusiveAsync("正在执行完整环境检查…", async () => await RunCheckAsync(true));

    public async Task<ClaudeDamnReport?> RunCheckAsync(bool full)
    {
        if (!await EnterCheckAsync())
        {
            return null;
        }

        try
        {
            return await RunCheckCoreAsync(full);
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

    private async Task<ClaudeDamnReport?> RunCheckCoreAsync(bool full)
    {
        var version = _networkChanges.Version;
        if (!NetworkCurrent(version)) return null;
        full |= _fullCheckPending;
        if (SyncExternalConfigIfChanged())
        {
            full = true;
        }

        var checkedConfig = _config;
        var sw = Stopwatch.StartNew();
        try
        {
            State.StatusLine = full
                ? "正在执行完整检查（VPN / WFP / DNS / IPv6 / WebRTC / Clash / ASN / 信誉）…"
                : "正在执行轻量网络与进程检查…";
            using var cycleTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            cycleTimeout.CancelAfter(TimeSpan.FromSeconds(full ? 45 : 20));
            var report = await _checks.RunAsync(_config, full, cycleTimeout.Token);
            cycleTimeout.Token.ThrowIfCancellationRequested();
            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            if (full || report.Network.ContextChanged)
            {
                _lastFullCheck = DateTimeOffset.UtcNow;
                _fullCheckPending = false;
            }
            report = report with
            {
                Network = report.Network with
                {
                    LastCycleDurationMs = sw.ElapsedMilliseconds,
                    LastCycleTimedOut = false
                }
            };
            var effectiveFull = full || report.Network.ContextChanged;
            _lastReport = report;
            Present(report);
            await ApplyProtectionDecisionAsync(report, allowClearBlock: false);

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
                    _lastReport = report;
                    Present(report);
                    await ApplyProtectionDecisionAsync(report, allowClearBlock: false);
                    if (string.Equals(report.Network.WfpPolicyState, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastAutoWfpRefreshAdapterGuid = null;
                    }
                }
            }

            if (effectiveFull &&
                !_config.IndependentGatewayEnabled &&
                _timezoneRecoveryReady &&
                !report.Network.ProxyPathSkipped && !report.Network.LocalPolicyPending &&
                report.Network.HelperAlive &&
                !_config.IsCheckDisabled(ClaudeDamnCheckIds.Timezone))
            {
                await EnsureExitTimezoneAsync(report);
            }

            sw.Stop();
            if (effectiveFull)
            {
                _logger.LogAction(
                    "full-check",
                    report.CanRecover ? "ok" : "warn",
                    sw.ElapsedMilliseconds,
                    report.Checks,
                    _config.LoggingEnabled);
            }

            return NetworkCurrent(version) && ReferenceEquals(checkedConfig, _config) ? _lastReport : null;
        }
        catch (OperationCanceledException) when (_exiting || !NetworkCurrent(version))
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            _fullCheckPending = true;
            sw.Stop();
            var timeoutMsg = $"监控循环超时（{(full ? "完整检查 >45s" : "轻量检查 >20s")}），已将旧证据标为未验证并执行安全评估";
            RecordNetworkEvent(NetworkEventKind.CheckTimeout);
            State.StatusLine = timeoutMsg;
            var processes = await CurrentProcessesAfterFailureAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            var trigger = full ? "完整检查超时（45 秒），无法确认网络环境" : "轻量检查超时（20 秒），无法确认网络环境";
            if (_lastReport is not null)
            {
                _lastReport = EvidenceFreshness.AfterTimeout(_lastReport, sw.ElapsedMilliseconds) with { ProtectedProcesses = processes };
                Present(_lastReport);
            }
            await ProtectAfterFailureAsync(processes, trigger);

            if (_blocked)
            {
                SetBlockedBadge();
            }
            else if (_lastReport is null)
            {
                SetBadge("检查超时", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                State.EmptyChecksMessage = "首次检查超时，请重试完整检查";
            }

            _logger.LogAction(full ? "full-check-timeout" : "light-check-timeout", "timeout", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            return _lastReport;
        }
        catch (Exception exception)
        {
            _fullCheckPending = true;
            RecordNetworkEvent(NetworkEventKind.CheckFailed);
            var processes = await CurrentProcessesAfterFailureAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
            if (_lastReport is not null)
            {
                _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, sw.ElapsedMilliseconds, false) with { ProtectedProcesses = processes };
                Present(_lastReport);
            }
            var detail = $"后台检查失败：{exception.Message}";
            if (_lastReport is null)
            {
                State.StatusLine = "检查失败，请重试完整检查";
                State.EmptyChecksMessage = State.StatusLine;
            }
            await ProtectAfterFailureAsync(processes, detail);
            if (_blocked)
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

    private async Task<IReadOnlyList<ProcessInfo>> CurrentProcessesAfterFailureAsync()
    {
        try { return await Task.Run(_services.FindClaudeProcesses); }
        catch (Exception)
        {
            RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
            return _lastReport?.ProtectedProcesses ?? [];
        }
    }

    private async Task ProtectAfterFailureAsync(IReadOnlyList<ProcessInfo> processes, string reason)
    {
        if (processes.Count == 0) return;
        // The helper needs current identities even when the very first check failed.
        // Never publish this placeholder as a completed network observation.
        var report = _lastReport ?? new ClaudeDamnReport(DateTimeOffset.UtcNow, [],
            new NetworkSnapshot("", "", "", "", "", "", "", "", [], [], [], false,
                new Dictionary<string, string>(), ProxyPathSkipped: true), processes);
        await BlockAndNotifyAsync(report, [], reason);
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
            if (_lastReport is null || _fullCheckPending)
                return await RunCheckCoreAsync(full: true) is not null;
            var title = State.Monitor?.Rows.FirstOrDefault(row => row.Check.Id == checkId)?.Check.Title ?? checkId;
            State.StatusLine = $"正在复检「{title}」…";
            using var retestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            retestTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            var report = await _checks.RunSingleCheckAsync(_lastReport, checkId, _config, retestTimeout.Token);
            retestTimeout.Token.ThrowIfCancellationRequested();
            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return false;
            report = report with { Network = report.Network with { LastCycleDurationMs = sw.ElapsedMilliseconds, LastCycleTimedOut = false } };
            _lastReport = report;
            Present(report);
            await ApplyProtectionDecisionAsync(report, allowClearBlock: false);
            sw.Stop();
            var single = report.Checks.FirstOrDefault(c => string.Equals(c.Id, checkId, StringComparison.OrdinalIgnoreCase));
            _logger.LogAction(
                "retest-" + checkId,
                single?.Status.ToString().ToLowerInvariant() ?? "ok",
                sw.ElapsedMilliseconds,
                report.Checks,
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
            var processes = await CurrentProcessesAfterFailureAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return false;
            if (_lastReport is not null)
            {
                var previous = _lastReport with { ProtectedProcesses = processes };
                _lastReport = EvidenceFreshness.AfterSingleCheckFailure(previous, checkId, sw.ElapsedMilliseconds, timedOut);
                Present(_lastReport);
                var failed = GetEffectiveBlockingFailures(_lastReport).FirstOrDefault(c => c.Id == checkId);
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

    /// <summary>Publishes a report to the UI (formerly MainWindow.Render's non-visual part).</summary>
    private void Present(ClaudeDamnReport report)
    {
        ScheduleProofExpiry(report);
        TrackNetworkStatus(report);
        var monitor = new MonitorSnapshot(report, _config);
        State.Monitor = monitor;
        State.RecordIpQualityScore(monitor);
        State.Presented = report;
        State.TimezoneStatus = null;
        State.StatusLine = monitor.Expired > 0
            ? $"{monitor.Expired} 项已过期，请复检 · 上次报告 {report.ObservedAt.ToLocalTime():HH:mm:ss}"
            : $"最近报告 {report.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {monitor.Duration}";
        if (_blocked)
        {
            SetBlockedBadge();
        }
        else
        {
            SetReportProtectionState(report);
        }

        State.RenderRevision++;
    }

    // ---------------------------------------------------------------- protection decisions

    private async Task TerminateClaudeWithLocalFallbackAsync(ClaudeDamnReport report)
    {
        var termResult = await SendHelperAsync("terminate-tree", report);
        if (termResult.Success)
        {
            return;
        }

        // Fail-Closed fallback: Claude Desktop runs under the current user token, so kill locally if Helper is unavailable
        IReadOnlyList<ProcessInfo> current;
        try { current = await Task.Run(_services.FindClaudeProcesses); }
        catch (Exception)
        {
            RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
            return;
        }
        foreach (var proc in current)
        {
            if (string.IsNullOrWhiteSpace(proc.Path) || string.IsNullOrWhiteSpace(proc.UserSid) ||
                !report.ProtectedProcesses.Contains(proc)) continue;
            try
            {
                using var process = Process.GetProcessById(proc.ProcessId);
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }

    private async Task BlockAndNotifyAsync(ClaudeDamnReport report, IReadOnlyList<CheckResult> failures, string? trigger)
    {
        var enforcing = _blocked;
        var firewall = await SendHelperAsync("apply-block", report);
        var at = DateTimeOffset.UtcNow;
        await TerminateClaudeWithLocalFallbackAsync(report);
        // A relaunch while locked must not replace the original cause with a
        // generic failure, especially when the new network checks are healthy.
        _trip = _trip is { } original && firewall.Success && !original.Unconfirmed
            ? original : BlockNotice.Create(failures, trigger, firewall.Success ? null : firewall.Detail, at);
        SetBlockedBadge();

        SaveClaudeDamnState(report.ObservedAt);
        if (!enforcing) RecordNetworkEvent(NetworkEventKind.Blocked);
        if (!firewall.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
        _logger.LogAction(enforcing ? "enforce-block" : "trip-block", firewall.Success ? "blocked" : "block-failed-terminated",
            0, report.Checks, _config.LoggingEnabled);
        Notifier?.Notify(firewall.Success ? "已触发 Claude 保护阻断" : "已触发 Claude 保护，防火墙阻断未确认",
            enforcing ? "阻断尚未解除，已请求终止重新启动的 Claude。请先检查并解除阻断。" :
                BlockNotice.Notification(failures, trigger), warning: true, timeoutMs: 8000);
    }

    private void SetBlockedBadge()
    {
        if (_trip is { Unconfirmed: true })
            SetBadge("阻断未确认", "StatusErrorBackgroundBrush", "StatusErrorBrush");
        else
            SetBadge("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
    }

    private void SetBadge(string text, string backgroundKey, string foregroundKey) =>
        State.Badge = new ProtectionBadgeState(text, backgroundKey, foregroundKey);

    private void SetReportProtectionState(ClaudeDamnReport report) =>
        State.Badge = UiPresentationState.ComputeBadge(report, blocked: false, _ignoreWebRtc);

    private void ClearTrip(DateTimeOffset? lastCheckedAt)
    {
        _trip = null;
        SaveClaudeDamnState(lastCheckedAt);
    }

    private async Task ApplyProtectionDecisionAsync(ClaudeDamnReport report, bool allowClearBlock = false, string? trigger = null)
    {
        if (report.Network.LiveRoutes is { } audit && audit.Summary != _lastLoggedAudit &&
            report.Checks.Any(c => c.Id == ClaudeDamnCheckIds.LiveRoutes && !c.IsCached))
        {
            _logger.LogRouteAudit(audit, _config.LoggingEnabled);
            _lastLoggedAudit = _config.LoggingEnabled ? audit.Summary : null;
        }
        if (trigger is null && (_blocked || GetEffectiveBlockingFailures(report).Count > 0))
        {
            // The initial PID list may be several probes old by the time a hard
            // failure is known. Keep the sampled report intact for diagnostics.
            var version = _networkChanges.Version;
            var current = await CurrentProcessesAfterFailureAsync();
            if (_exiting || !NetworkCurrent(version) || !ReferenceEquals(report, _lastReport)) return;
            report = report with { ProtectedProcesses = current };
        }
        var decision = ProtectionPolicyEvaluator.Evaluate(report, _blocked, _ignoreWebRtc, allowClearBlock);
        switch (decision.Action)
        {
            case ProtectionAction.ApplyBlockAndTerminate:
            case ProtectionAction.EnforceExistingBlockTerminateOnly:
                await BlockAndNotifyAsync(report, decision.BlockingFailures, trigger);
                break;
            case ProtectionAction.ClearBlock:
            {
                var helperResult = await SendHelperAsync("clear-block", report);
                if (helperResult.Success)
                {
                    ClearTrip(report.ObservedAt);
                    SetReportProtectionState(report);
                }
                else
                {
                    State.StatusLine = $"解除阻断失败：{helperResult.Detail}";
                }

                break;
            }
            case ProtectionAction.StayBlocked:
                SetBlockedBadge();
                SaveClaudeDamnState(report.ObservedAt);
                break;
            default:
                SetReportProtectionState(report);
                SaveClaudeDamnState(report.ObservedAt);
                break;
        }
    }

    /// <summary>Full check, policy refresh and helper-confirmed unblock.</summary>
    public Task<bool> RecoverAsync() => RunExclusiveAsync("正在执行完整检查以确认解除阻断…", RecoverCoreAsync);

    private async Task RecoverCoreAsync()
    {
        var report = await RunCheckAsync(true);
        if (report is null)
        {
            return;
        }

        if (!report.Network.HelperAlive && await EnsureHelperAvailableAsync())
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

        var (refreshWfp, refreshTcpOnly) = ProtectionPolicyEvaluator.NeedsRecoveryPolicyRefresh(_config, report);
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

        var decision = ProtectionPolicyEvaluator.Evaluate(report, _blocked, _ignoreWebRtc, allowClearBlock: true);
        if (decision.BlockingFailures.Count > 0)
        {
            _prompt.Alert("暂不可解除阻断", $"仍有阻断项未通过，保持阻断状态：\n{decision.TripReason}");
            return;
        }

        var recoveryVersion = _networkChanges.Version;
        if (!NetworkCurrent(recoveryVersion) || !ReferenceEquals(report, _lastReport) ||
            !_configStore.IsCurrent(_configFingerprint) ||
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow))
        {
            State.StatusLine = "网络或配置变化，或出口证明过期，请重新检查后解除阻断";
            return;
        }
        var helperResult = await SendHelperAsync("clear-block", report);
        if (!NetworkCurrent(recoveryVersion) ||
            !ReferenceEquals(report, _lastReport) ||
            !_configStore.IsCurrent(_configFingerprint) ||
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow))
        {
            var restored = await SendHelperAsync("apply-block", report);
            if (!restored.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
            State.StatusLine = restored.Success ? "解除阻断时网络或配置变化，已重新阻断" : "恢复过程中状态变化，未能确认防火墙阻断";
            _trip = _trip is null
                ? new BlockNotice(State.StatusLine, DateTimeOffset.UtcNow, !restored.Success)
                : _trip with { Unconfirmed = !restored.Success };
            SetBlockedBadge();
            SaveClaudeDamnState(report.ObservedAt);
            return;
        }
        if (!helperResult.Success)
        {
            State.StatusLine = $"解除阻断失败：{helperResult.Detail}";
            _prompt.Alert("恢复失败", $"无法解除防火墙阻断：{helperResult.Detail}");
            return;
        }

        ClearTrip(report.ObservedAt);
        RecordNetworkEvent(NetworkEventKind.Recovered);
        Notifier?.Notify("Claude 网络守护", "已手动解除阻断", warning: false, timeoutMs: 3000);
        SetBadge("已恢复", "StatusOkBackgroundBrush", "StatusOkBrush");
        _logger.LogAction("recover", "ok", 0, report.Checks, _config.LoggingEnabled);
        await RunCheckAsync(false);
    }

    /// <summary>Launches Claude only when the gate allows and nothing changed since the check.</summary>
    public Task<bool> LaunchClaudeAsync() => RunExclusiveAsync("正在执行安全启动前环境校验…", async () =>
    {
        var started = Stopwatch.StartNew();
        try
        {
            var version = _networkChanges.Version;
            var report = await RunCheckAsync(_lastReport is null || _fullCheckPending);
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

    /// <summary>Stops checks, restores timezone and network policy. Raises <see cref="ExitApproved"/> on success.</summary>
    public async Task ExitAsync()
    {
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
        _checkCancellation.Cancel();
        State.StatusLine = "正在停止检查并恢复时区与网络策略…";
        await _checkGate.WaitAsync();
        try
        {
            if (!await RestoreTimezoneAsync())
            {
                _prompt.ShowMainWindow();
                _prompt.Alert("无法退出", $"时区恢复失败：{_timezoneOperationError}");
                return;
            }

            var clearRes = await SendHelperAsync("clear-block", _lastReport);
            if (clearRes.Success)
            {
                ClearTrip(_lastReport?.ObservedAt);
            }

            // The managed tunnel has an independent lifetime. Keep its persistent lock across UI exits.
            if (!_config.ManagedGatewayEnabled && !_config.IndependentGatewayEnabled) await SendHelperAsync("wfp-disable", null);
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
            GatewayReady: result.GatewayReady);
    }

    private async Task<HelperCallResult> ApplySavedTcpOnlyAsync()
    {
        var result = await SendHelperAsync(_config.TcpOnlyEnabled ? "tcp-only-enable" : "tcp-only-disable", null);
        if (!result.Success)
            AppendToolOutput("[警告] TCP-only 策略未确认：" + result.Detail);
        return result;
    }

    private async Task<bool> RestoreStaleTimezoneAsync()
    {
        var state = _stateStore.Load();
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

    private async Task<bool> EnsureHelperAvailableAsync()
    {
        var status = await _helper.EnsureStartedAsync();
        if (!status.Success)
        {
            _timezoneOperationError = status.Detail;
        }

        return status.Success;
    }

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
                    Detail = $"系统时区 {target}，出口时区 {report.Network.ExitTimezone}"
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
        if (_lastReport is not null)
        {
            _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, 0, false);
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

    private void RecordNetworkEvent(NetworkEventKind kind)
    {
        if (_networkEvents.Count >= 30) _networkEvents.Dequeue();
        _networkEvents.Enqueue(new(DateTimeOffset.UtcNow, kind));
        _networkHistory.Record(kind, _config.LoggingEnabled);
        State.NetworkEventRevision++;
    }

    /// <summary>Network events for the history view: persisted history when logging is on, otherwise this run only.</summary>
    public (IReadOnlyList<NetworkEvent> Events, string Summary) NetworkHistoryFor(int days)
    {
        var events = _config.LoggingEnabled ? _networkHistory.Recent(days) : _networkEvents.Reverse().ToArray();
        var prefix = !_config.LoggingEnabled ? "本次运行 · 未写入磁盘" :
            _networkHistory.StorageUnavailable ? "历史文件不可用" : $"近 {days} 天";
        return (events, $"{prefix} · {events.Count} 条 · 阻断 {events.Count(item => item.Kind == NetworkEventKind.Blocked)} 次");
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
