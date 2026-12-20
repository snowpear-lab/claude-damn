using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using ClaudeDamn.Core;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfMessageBox = System.Windows.MessageBox;

namespace ClaudeDamn.App;

public partial class MainWindow : Window
{
    private MonitorSnapshot? _monitor;
    private readonly ObservableCollection<MonitorRow> _visibleRows = new();
    private readonly WindowsEnvironmentProbe _environmentProbe;
    private readonly ClaudeDamnCheckEngine _engine;
    private readonly WebRtcBrowserProbe _browserProbe;
    private readonly WindowsClaudeProcessMonitor _processMonitor = new();
    private readonly ClaudeDamnConfigStore _configStore = new();
    private readonly ClaudeDamnStateStore _stateStore = new();
    private readonly ClaudeDamnLogger _logger = new();
    private readonly AccountSlotManager _accountManager = new();
    private readonly ClashInspector _clashInspector = new();
    private readonly ClaudeDamnUpdateService _updateService = new();
    private readonly TaskCompletionSource<bool> _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, WpfCheckBox> _optionalCheckBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _compactWindowMenuItem;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private CancellationTokenSource _checkCancellation = new();

    private ClaudeDamnConfig _config;
    private ClaudeDamnConfig _uiBaselineConfig;
    private string? _configFingerprint;
    private ClaudeDamnConfig? _settingsDraftBase;
    private ClaudeDamnReport? _lastReport;
    private MiniStatusWindow? _compactWindow;
    private bool _blocked;
    private bool _ignoreWebRtc;
    private bool _compactWindowEnabled;
    private bool _allowExit;
    private bool _exiting;
    private WpfButton? _operationButton;
    private bool OperationInProgress => _operationButton is not null;
    private bool _timezoneRecoveryReady;
    private bool _updateCheckInProgress;
    private bool _updateInstallInProgress;
    private string _timezoneOperationError = string.Empty;
    private string? _selectedCheckId;
    private DateTimeOffset _lastFullCheck = DateTimeOffset.MinValue;
    private bool _fullCheckPending = true;
    private ClaudeDamnUpdate? _availableUpdate;
    private string? _lastAutoWfpRefreshAdapterGuid;
    private DateTimeOffset _lastAutoWfpRefreshAtUtc = DateTimeOffset.MinValue;

    public MainWindow()
    {
        InitializeComponent();
        ChecksList.ItemsSource = _visibleRows;
        CheckFilters.ItemsSource = CheckFilter.Options;
        CheckFilters.SelectedItem = CheckFilter.All;
        RenderDashboard(0);

        _config = _configStore.Load(out _configFingerprint);
        _networkHistory = new NetworkHistory(_logger);
        HistoryRangeBox.SelectionChanged += (_, _) => RefreshNetworkHistory();
        RefreshNetworkHistory();
        _uiBaselineConfig = _config;
        _browserProbe = new WebRtcBrowserProbe(WebRtcWebView);
        _environmentProbe = new WindowsEnvironmentProbe(helperStatusProvider: QueryHelperStatusAsync);
        _engine = new ClaudeDamnCheckEngine(
            _environmentProbe,
            new WindowsProcessInspector(),
            _browserProbe);

        var state = _stateStore.Load();
        _blocked = state.Blocked;
        _ignoreWebRtc = state.IgnoreWebRtc;
        _compactWindowEnabled = state.CompactWindowEnabled;
        IgnoreWebRtcCheckBox.IsChecked = _ignoreWebRtc;
        if (_blocked)
        {
            TripReasonText.Text = string.IsNullOrWhiteSpace(state.TripReason)
                ? "上次运行留下阻断状态"
                : state.TripReason;
        }

        InitializeSettingsUi();
        LoadConfigToUi(_config);
        RefreshAccountUi();
        KeepPathsTextBox.Text = _accountManager.ReadKeepPathsText();

        _trayIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "claude-damn",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip()
        };
        _trayIcon.ContextMenuStrip.Items.Add("打开面板", null, (_, _) => ShowFromTray());
        _trayIcon.ContextMenuStrip.Items.Add("安全启动 Claude", null, (_, _) => _ = LaunchClaudeSafeAsync());
        _compactWindowMenuItem = new ToolStripMenuItem(
            "保留右下角小窗口",
            null,
            CompactWindowMenuItem_Click)
        {
            CheckOnClick = true,
            Checked = _compactWindowEnabled
        };
        _trayIcon.ContextMenuStrip.Items.Add(_compactWindowMenuItem);
        _trayIcon.ContextMenuStrip.Items.Add("退出并恢复时区与网络策略", null, (_, _) => ExitFromTray());
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();

        Closing += (_, args) =>
        {
            if (!_allowExit)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _closedSignal.TrySetResult(true);
            _timer?.Stop();
            _networkTimer.Stop();
            _proofTimer.Stop();
            _networkChanges.Dispose();
            _networkCycle.Dispose();
            _compactWindow?.Close();
            _processMonitor.Dispose();
            _checkGate.Dispose();
            _checkCancellation.Dispose();
            _browserProbe.Dispose();
            _trayIcon.Dispose();
        };

        _timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = MonitorInterval(_config)
        };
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
        Loaded += async (_, _) =>
        {
            var helperReady = await EnsureHelperAvailableAsync();
            if (_exiting || _allowExit)
            {
                return;
            }

            _processMonitor.Changed += ClaudeProcessMonitor_Changed;
            _processMonitor.TryStart();
            _timezoneRecoveryReady = helperReady && await RestoreStaleTimezoneAsync();
            if (helperReady) await ApplySavedTcpOnlyAsync();
            if (_exiting || _allowExit)
            {
                return;
            }

            StartNetworkEvents();
            _timer.Start();
            await RunCheckAsync(true);

            if (_compactWindowEnabled && !_exiting && !_allowExit)
            {
                ShowCompactWindow();
            }

            if (!_exiting && !_allowExit)
            {
                _ = CheckForUpdatesAsync(false);
            }
        };
    }

    private bool TryBeginOperation(object sender, string statusHint)
    {
        if (OperationInProgress || _exiting || _allowExit || sender is not WpfButton button)
        {
            return false;
        }

        _operationButton = button;
        ButtonVisuals.SetIsBusy(button, true);
        SetOperationControlsEnabled(false);
        if (!string.IsNullOrWhiteSpace(statusHint))
        {
            LastCheckText.Text = statusHint;
        }

        return true;
    }

    private void EndOperation()
    {
        if (_operationButton is not null)
        {
            ButtonVisuals.SetIsBusy(_operationButton, false);
            _operationButton = null;
        }
        SetOperationControlsEnabled(true);
    }

    private void SetOperationControlsEnabled(bool enabled)
    {
        var buttons = new WpfButton[]
        {
            CheckButton,
            RecoverButton,
            BtnHomeActionPrimary,
            BtnHomeActionSecondary,
            BtnEnableWfpHome,
            BtnRefreshAccounts,
            BtnSwitchA,
            BtnSwitchB,
            BtnSwitchC,
            BtnSwitchD,
            BtnExportSnapshot,
            BtnImportSnapshot,
            BtnSaveKeepPaths,
            BtnOneClickFix,
            BtnReconnectHelperTool,
            BtnAdaptRegion,
            BtnEnableWfpTool,
            BtnDisableWfpTool,
            BtnSyncLocale,
            BtnDisconnectTest,
            BtnClashStatus,
            BtnPreviewRouting,
            BtnPreviewDraft,
            BtnVerifyTelemetry,
            BtnWriteClashRules,
            BtnFingerprint,
            BtnCliInfo,
            BtnExportDiagnostics,
            BtnOpenSafeBrowser,
            BtnPickProxyConfig,
            BtnDiagnoseProxy,
            BtnDetectProxyGroup,
            BtnResetSettings,
            BtnPreviousSettings,
            BtnSaveSettings,
            BtnLaunchClaude
        };
        foreach (var btn in buttons)
        {
            if (enabled) btn.ClearValue(IsEnabledProperty);
            else btn.IsEnabled = false;
        }

        TelemetryCheckBox.IsEnabled = enabled;
        UpdateButton.IsEnabled = enabled && !_updateCheckInProgress && !_updateInstallInProgress;
        IgnoreWebRtcCheckBox.IsEnabled = enabled;
    }

    private void ClaudeProcessMonitor_Changed(object? sender, EventArgs e)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await RunCheckAsync(false);
        });
    }

    public void BringToFrontFromExternalSignal()
    {
        ShowFromTray();
        Topmost = true;
        Topmost = false;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        var iconPath = Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "claude-damn.ico");
        return File.Exists(iconPath)
            ? new System.Drawing.Icon(iconPath)
            : System.Drawing.SystemIcons.Shield;
    }

    private void CompactWindowMenuItem_Click(object? sender, EventArgs e)
    {
        _compactWindowEnabled = _compactWindowMenuItem.Checked;
        var state = _stateStore.Load();
        _stateStore.Save(state with { CompactWindowEnabled = _compactWindowEnabled });

        if (_compactWindowEnabled)
        {
            ShowCompactWindow();
        }
        else
        {
            _compactWindow?.Close();
            _compactWindow = null;
        }
    }

    private void ShowCompactWindow()
    {
        if (_compactWindow is null)
        {
            _compactWindow = new MiniStatusWindow();
            _compactWindow.OpenRequested += ShowFromTray;
            _compactWindow.Closed += (_, _) => _compactWindow = null;
        }

        _compactWindow.UpdateStatus(
            ProtectionStateText.Text,
            ProtectionStateText.Foreground,
            ExitIpText.Text,
            AdapterText.Text,
            LastCheckText.Text,
            WfpBadgeText.Text,
            AccountSubText.Text);
        _compactWindow.Show();
        PositionCompactWindow();
    }

    private void PositionCompactWindow()
    {
        if (_compactWindow is null)
        {
            return;
        }

        var workArea = SystemParameters.WorkArea;
        _compactWindow.Left = Math.Max(
            workArea.Left + 8,
            workArea.Right - _compactWindow.Width - 16);
        _compactWindow.Top = Math.Max(
            workArea.Top + 8,
            workArea.Bottom - _compactWindow.Height - 16);
    }

    private async void ExitFromTray()
    {
        if (_exiting || _allowExit)
        {
            return;
        }

        if (OperationInProgress)
        {
            ShowFromTray();
            WpfMessageBox.Show(
                "当前正在执行账号切换、修复或策略更新，请等待当前操作完成后再退出。",
                "暂不可退出",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _exiting = true;
        _timer.Stop();
        _checkCancellation.Cancel();
        LastCheckText.Text = "正在停止检查并恢复时区与网络策略…";
        await _checkGate.WaitAsync();
        try
        {
            if (!await RestoreTimezoneAsync())
            {
                ShowFromTray();
                WpfMessageBox.Show(
                    $"时区恢复失败：{_timezoneOperationError}",
                    "无法退出",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var clearRes = await SendHelperAsync("clear-block", _lastReport);
            if (clearRes.Success)
            {
                SaveClaudeDamnState(false, string.Empty, null, _lastReport?.ObservedAt);
                _blocked = false;
            }

            await SendHelperAsync("wfp-disable", null);
            if (_config.TcpOnlyEnabled || _lastReport?.Network.TcpOnlyState is "active" or "stale" or "invalid")
            {
                var tcpOnly = await SendHelperAsync("tcp-only-disable", null);
                if (!tcpOnly.Success)
                {
                    ShowFromTray();
                    var confirmExit = WpfMessageBox.Show(
                        $"TCP-only 托管规则未能通过助手自动清理：{tcpOnly.Detail}\n\n" +
                        "可能因为管理员助手已离线。点击「是」仍继续退出（已保存的 TCP-only 开关将保留，下次启动时重新同步），点击「否」留在面板重连助手并清理。",
                        "TCP-only 规则清理未确认",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (confirmExit != MessageBoxResult.Yes)
                    {
                        return;
                    }
                }
            }

            _allowExit = true;
        }
        catch (Exception ex)
        {
            ShowFromTray();
            WpfMessageBox.Show($"退出恢复时发生错误：{ex.Message}", "退出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _checkGate.Release();
            if (!_allowExit)
            {
                _checkCancellation.Dispose();
                _checkCancellation = new CancellationTokenSource();
                _exiting = false;
                _timer.Start();
            }
        }

        if (_allowExit)
        {
            await _networkHistory.FlushAsync();
            _trayIcon.Visible = false;
            Close();
        }
    }

    private void ChecksList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChecksList.SelectedItem is MonitorRow row)
        {
            var changed = _selectedCheckId != row.Check.Id;
            _selectedCheckId = row.Check.Id;
            SelectedEvidenceHeaderText.Text = row.Check.Title;
            var details = UiPresentationState.FormatCheckEvidence(row.Check);
            SelectedEvidenceText.Text = row.Check.Id == ClaudeDamnCheckIds.ClaudeDomains
                ? $"{details}\n{row.Source}" : $"{row.Reading} · {row.Source}\n{details}";
            if (row.Check.Id == ClaudeDamnCheckIds.ClaudeRouting && _lastReport?.Network.ClaudeEgress is { } evidence &&
                !row.Check.Evidence.ContainsKey("stale"))
                SelectedEvidenceText.AppendText("\n" + RoutingPresentation.Details(evidence, _config.ExpectedExitIp));
            if (changed)
            {
                EvidenceTabs.SelectedItem = EvidenceDetailTab;
                SelectedEvidenceText.ScrollToHome();
            }
            BtnCopyEvidence.IsEnabled = true;
        }
        else
        {
            SelectedEvidenceHeaderText.Text = "检查详情";
            SelectedEvidenceText.Text = "选择左侧检查项，查看完整读数和采集详情。";
            BtnCopyEvidence.IsEnabled = false;
        }
    }

    private void CheckFilters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CheckFilters.SelectedItem is null)
        {
            CheckFilters.SelectedItem = CheckFilter.All;
            return;
        }
        RefreshCheckRows();
        RevealSelectedCheck();
    }

    private void DashboardCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: string id }) OpenChecks(CheckFilter.All, id);
    }

    private void DashboardCounter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: CheckFilter filter }) OpenChecks(filter);
    }

    private void ViewIssues_Click(object sender, RoutedEventArgs e) => OpenChecks(CheckFilter.Issues);

    private void HomeActionPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_blocked)
        {
            RecoverButton_Click(sender, e);
            return;
        }

        if (_lastReport is not null && GetEffectiveBlockingFailures(_lastReport).Count > 0)
        {
            ViewIssues_Click(sender, e);
            return;
        }

        CheckButton_Click(sender, e);
    }

    private void HomeActionSecondary_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport is not null && GetEffectiveBlockingFailures(_lastReport).Count > 0)
        {
            CheckButton_Click(sender, e);
            return;
        }

        OpenChecks(CheckFilter.All);
    }

    private void OpenChecks(CheckFilter filter, string? id = null)
    {
        _selectedCheckId = id;
        MainTabControl.SelectedItem = ChecksTab;
        if (!Equals(CheckFilters.SelectedItem, filter))
            CheckFilters.SelectedItem = filter;
        else
        {
            RefreshCheckRows();
            RevealSelectedCheck();
        }
    }

    private void RevealSelectedCheck()
    {
        EvidenceTabs.SelectedItem = EvidenceDetailTab;
        EvidenceScroll.ScrollToTop();
        SelectedEvidenceText.ScrollToHome();
        if (ChecksList.SelectedItem is MonitorRow selected) ChecksList.ScrollIntoView(selected);
    }

    private void RenderRetest(ClaudeDamnReport report, string checkId)
    {
        _selectedCheckId = checkId;
        Render(report);
        if (MainTabControl.SelectedItem != ChecksTab) return;
        if (ChecksList.SelectedItem is MonitorRow row && row.Check.Id == checkId)
            RevealSelectedCheck();
        else
            OpenChecks(CheckFilter.All, checkId);
    }

    private void RefreshCheckRows()
    {
        if (_monitor is null) return;
        var (rows, selected, summary, empty) = _monitor.SelectRows(CheckFilters.SelectedItem as CheckFilter ?? CheckFilter.All, _selectedCheckId);
        for (var index = 0; index < rows.Count; index++)
        {
            if (index < _visibleRows.Count) _visibleRows[index] = rows[index];
            else _visibleRows.Add(rows[index]);
        }
        while (_visibleRows.Count > rows.Count) _visibleRows.RemoveAt(_visibleRows.Count - 1);
        ChecksPlaceholder.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChecksPlaceholder.Text = empty;
        CheckSummaryText.Text = summary;
        ChecksList.SelectedItem = selected;
    }

    private void CopyEvidenceButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = SelectedEvidenceText.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                System.Windows.Clipboard.SetText(text);
                LastCheckText.Text = $"已复制检测详情（{DateTime.Now:HH:mm:ss}）";
            }
        }
        catch (Exception ex)
        {
            LastCheckText.Text = $"复制剪贴板失败：{ex.Message}";
        }
    }

    private async void CheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation(sender, "正在执行完整环境检查…"))
        {
            return;
        }

        var originalLabel = CheckButton.Content;
        try
        {
            CheckButton.Content = "正在检查…";
            await RunCheckAsync(true);
        }
        finally
        {
            CheckButton.Content = originalLabel;
            EndOperation();
        }
    }

    private async void RetestCheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (OperationInProgress || sender is not WpfButton { Tag: string checkId } button || string.IsNullOrWhiteSpace(checkId))
        {
            return;
        }

        ButtonVisuals.SetIsBusy(button, true);
        if (!await EnterCheckAsync())
        {
            ButtonVisuals.SetIsBusy(button, false);
            return;
        }

        var sw = Stopwatch.StartNew();
        var version = _networkChanges.Version;
        try
        {
            SyncExternalConfigIfChanged();
            var checkedConfig = _config;
            var title = _monitor?.Rows.FirstOrDefault(row => row.Check.Id == checkId)?.Check.Title ?? checkId;
            LastCheckText.Text = $"正在复检「{title}」…";
            using var retestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            retestTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            var report = _lastReport is null || _fullCheckPending
                ? await _engine.RunAsync(_config, full: true, retestTimeout.Token)
                : await _engine.RunSingleCheckAsync(_lastReport, checkId, _config, retestTimeout.Token);
            retestTimeout.Token.ThrowIfCancellationRequested();
            if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return;
            report = report with { Network = report.Network with { LastCycleDurationMs = sw.ElapsedMilliseconds, LastCycleTimedOut = false } };
            _lastReport = report;
            RenderRetest(report, checkId);
            await ApplyProtectionDecisionAsync(report, allowClearBlock: false);
            sw.Stop();
            var single = report.Checks.FirstOrDefault(c => string.Equals(c.Id, checkId, StringComparison.OrdinalIgnoreCase));
            _logger.LogAction(
                "retest-" + checkId,
                single?.Status.ToString().ToLowerInvariant() ?? "ok",
                sw.ElapsedMilliseconds,
                report.Checks,
                _config.LoggingEnabled);
        }
        catch (OperationCanceledException) when (_exiting || !NetworkCurrent(version))
        {
        }
        catch (Exception ex)
        {
            var timedOut = ex is OperationCanceledException or TimeoutException;
            _logger.LogAction("retest-" + checkId, timedOut ? "timeout" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            _fullCheckPending = true;
            if (_lastReport is not null)
            {
                _lastReport = EvidenceFreshness.AfterSingleCheckFailure(_lastReport, checkId, sw.ElapsedMilliseconds, timedOut);
                RenderRetest(_lastReport, checkId);
                await ApplyProtectionDecisionAsync(_lastReport, allowClearBlock: false);
            }
            LastCheckText.Text = timedOut ? "单项复检超时，请重试" : $"单项复检失败：{ex.Message}";
        }
        finally
        {
            _checkGate.Release();
            ButtonVisuals.SetIsBusy(button, false);
        }
    }

    private async void IgnoreWebRtcCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _ignoreWebRtc = IgnoreWebRtcCheckBox.IsChecked == true;
        var state = _stateStore.Load();
        _stateStore.Save(state with { IgnoreWebRtc = _ignoreWebRtc });
        await RunCheckAsync(true);
    }

    private async void RecoverButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation(sender, "正在执行完整检查以确认解除阻断…"))
        {
            return;
        }

        try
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
                TripReasonText.Text = decision.TripReason;
                WpfMessageBox.Show(
                    $"仍有阻断项未通过，保持阻断状态：\n{decision.TripReason}",
                    "暂不可解除阻断",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var recoveryVersion = _networkChanges.Version;
            if (!NetworkCurrent(recoveryVersion) || !ReferenceEquals(report, _lastReport) ||
                !_configStore.IsCurrent(_configFingerprint) ||
                !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow))
            {
                TripReasonText.Text = "网络或配置变化，或出口证明过期，请重新检查后解除阻断";
                return;
            }
            var helperResult = await SendHelperAsync("clear-block", report);
            if (!NetworkCurrent(recoveryVersion) ||
                !ReferenceEquals(report, _lastReport) ||
                !_configStore.IsCurrent(_configFingerprint) ||
                !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow))
            {
                var restored = await SendHelperAsync("apply-block", report);
                _blocked = true;
                if (!restored.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
                TripReasonText.Text = restored.Success ? "解除阻断时网络或配置变化，已重新阻断" : "恢复过程中状态变化，未能确认防火墙阻断";
                SaveClaudeDamnState(true, TripReasonText.Text, DateTimeOffset.UtcNow, report.ObservedAt);
                return;
            }
            if (!helperResult.Success)
            {
                TripReasonText.Text = $"解除阻断失败：{helperResult.Detail}";
                WpfMessageBox.Show(
                    $"无法解除防火墙阻断：{helperResult.Detail}",
                    "恢复失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _blocked = false;
            SaveClaudeDamnState(false, string.Empty, null, report.ObservedAt);
            RecordNetworkEvent(NetworkEventKind.Recovered);
            _trayIcon.ShowBalloonTip(3000, "Claude 网络守护", "已手动解除阻断", ToolTipIcon.Info);
            TripReasonText.Text = "暂无";
            SetProtectionState("已恢复", "StatusOkBackgroundBrush", "StatusOkBrush");
            _logger.LogAction("recover", "ok", 0, report.Checks, _config.LoggingEnabled);
            await RunCheckAsync(false);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task<ClaudeDamnReport?> RunCheckAsync(bool full)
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
            LastCheckText.Text = full
                ? "正在执行完整检查（VPN / WFP / DNS / IPv6 / WebRTC / Clash / ASN / 信誉）…"
                : "正在执行轻量网络与进程检查…";
            using var cycleTimeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token, _networkCycle.Token);
            cycleTimeout.CancelAfter(TimeSpan.FromSeconds(full ? 45 : 20));
            var report = await _engine.RunAsync(_config, full, cycleTimeout.Token);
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
            Render(report);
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
                    report = await _engine.RunSingleCheckAsync(report, ClaudeDamnCheckIds.WfpPolicy, _config, cycleTimeout.Token);
                    if (!NetworkCurrent(version) || !ReferenceEquals(checkedConfig, _config)) return null;
                    _lastReport = report;
                    Render(report);
                    await ApplyProtectionDecisionAsync(report, allowClearBlock: false);
                    if (string.Equals(report.Network.WfpPolicyState, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastAutoWfpRefreshAdapterGuid = null;
                    }
                }
            }

            if (effectiveFull &&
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
            LastCheckText.Text = timeoutMsg;
            if (_lastReport is not null)
            {
                _lastReport = EvidenceFreshness.AfterTimeout(_lastReport, sw.ElapsedMilliseconds);
                Render(_lastReport);
                await ApplyProtectionDecisionAsync(_lastReport, allowClearBlock: false);
            }

            if (_blocked)
            {
                SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
            }
            else if (_lastReport is null)
            {
                SetProtectionState("检查超时", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                ChecksPlaceholder.Text = "首次检查超时，请重试完整检查";
            }

            _logger.LogAction(full ? "full-check-timeout" : "light-check-timeout", "timeout", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            return _lastReport;
        }
        catch (Exception exception)
        {
            _fullCheckPending = true;
            RecordNetworkEvent(NetworkEventKind.CheckFailed);
            if (_lastReport is not null)
            {
                _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, sw.ElapsedMilliseconds, false);
                Render(_lastReport);
            }
            var detail = $"后台检查失败：{exception.Message}";
            if (_lastReport is null)
            {
                LastCheckText.Text = "检查失败，请重试完整检查";
                ChecksPlaceholder.Text = LastCheckText.Text;
            }
            if (!_blocked && _lastReport is { ProtectedProcesses.Count: > 0 } lastReport)
            {
                var helperResult = await SendHelperAsync("apply-block", lastReport);
                await TerminateClaudeWithLocalFallbackAsync(lastReport);
                _blocked = true;
                RecordNetworkEvent(NetworkEventKind.Blocked);
                if (!helperResult.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
                if (helperResult.Success)
                {
                    TripReasonText.Text = detail;
                    SaveClaudeDamnState(true, detail, DateTimeOffset.UtcNow, lastReport.ObservedAt);
                    SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                    return null;
                }

                detail = $"{detail}；防火墙阻断失败（已强制终止 Claude）：{helperResult.Detail}";
                SaveClaudeDamnState(true, detail, DateTimeOffset.UtcNow, lastReport.ObservedAt);
                SetProtectionState("阻断失败", "StatusErrorBackgroundBrush", "StatusErrorBrush");
            }
            else if (_blocked)
            {
                SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
            }
            else
            {
                SetProtectionState("检查错误", "StatusErrorBackgroundBrush", "StatusErrorBrush");
            }

            TripReasonText.Text = detail;
            return null;
        }
    }

    private async Task TerminateClaudeWithLocalFallbackAsync(ClaudeDamnReport report)
    {
        var termResult = await SendHelperAsync("terminate-tree", report);
        if (termResult.Success)
        {
            return;
        }

        // Fail-Closed fallback: Claude Desktop runs under the current user token, so kill locally if Helper is unavailable
        foreach (var proc in report.ProtectedProcesses)
        {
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

    private string? _lastLoggedAudit;

    private async Task ApplyProtectionDecisionAsync(ClaudeDamnReport report, bool allowClearBlock = false)
    {
        if (report.Network.LiveRoutes is { } audit && audit.Summary != _lastLoggedAudit &&
            report.Checks.Any(c => c.Id == ClaudeDamnCheckIds.LiveRoutes && !c.IsCached))
        {
            _logger.LogRouteAudit(audit, _config.LoggingEnabled);
            _lastLoggedAudit = _config.LoggingEnabled ? audit.Summary : null;
        }
        var decision = ProtectionPolicyEvaluator.Evaluate(report, _blocked, _ignoreWebRtc, allowClearBlock);
        switch (decision.Action)
        {
            case ProtectionAction.ApplyBlockAndTerminate:
            {
                var helperResult = await SendHelperAsync("apply-block", report);
                await TerminateClaudeWithLocalFallbackAsync(report);
                _blocked = true;
                RecordNetworkEvent(NetworkEventKind.Blocked);
                if (!helperResult.Success) RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
                if (helperResult.Success)
                {
                    TripReasonText.Text = decision.TripReason;
                    SaveClaudeDamnState(true, decision.TripReason, DateTimeOffset.UtcNow, report.ObservedAt);
                    SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                    _logger.LogAction("trip-block", "blocked", 0, report.Checks, _config.LoggingEnabled);
                }
                else
                {
                    var failReason = $"{decision.TripReason}；防火墙阻断失败（已强制终止 Claude）：{helperResult.Detail}";
                    TripReasonText.Text = failReason;
                    SaveClaudeDamnState(true, failReason, DateTimeOffset.UtcNow, report.ObservedAt);
                    SetProtectionState("阻断失败", "StatusErrorBackgroundBrush", "StatusErrorBrush");
                    _logger.LogAction("trip-block", "block-failed-terminated", 0, report.Checks, _config.LoggingEnabled);
                }
                _trayIcon.ShowBalloonTip(5000, "Claude 网络守护",
                    helperResult.Success ? "已阻断，请在检测详情中检查原因" : "未能确认防火墙阻断，请查看检测详情", ToolTipIcon.Warning);

                break;
            }
            case ProtectionAction.EnforceExistingBlockTerminateOnly:
            {
                await SendHelperAsync("apply-block", report);
                await TerminateClaudeWithLocalFallbackAsync(report);
                TripReasonText.Text = decision.TripReason;
                SaveClaudeDamnState(true, decision.TripReason, DateTimeOffset.UtcNow, report.ObservedAt);
                SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                _logger.LogAction("enforce-block", "blocked", 0, report.Checks, _config.LoggingEnabled);
                break;
            }
            case ProtectionAction.ClearBlock:
            {
                var helperResult = await SendHelperAsync("clear-block", report);
                if (helperResult.Success)
                {
                    _blocked = false;
                    SaveClaudeDamnState(false, string.Empty, null, report.ObservedAt);
                    TripReasonText.Text = "暂无";
                    SetReportProtectionState(report);
                }
                else
                {
                    TripReasonText.Text = $"解除阻断失败：{helperResult.Detail}";
                }

                break;
            }
            case ProtectionAction.StayBlocked:
            {
                if (!string.IsNullOrWhiteSpace(decision.TripReason))
                {
                    TripReasonText.Text = decision.TripReason;
                }
                else if (string.IsNullOrWhiteSpace(TripReasonText.Text) || TripReasonText.Text == "暂无")
                {
                    TripReasonText.Text = "当前仍处于阻断锁定中，点击「检查并解除阻断」确认恢复";
                }

                SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                SaveClaudeDamnState(true, TripReasonText.Text, _stateStore.Load().BlockedAt ?? DateTimeOffset.UtcNow, report.ObservedAt);
                break;
            }
            default:
            {
                TripReasonText.Text = decision.BlockingFailures.Count == 0
                    ? "暂无"
                    : decision.TripReason;
                SetReportProtectionState(report);
                SaveClaudeDamnState(false, string.Empty, null, report.ObservedAt);
                break;
            }
        }
    }

    private IReadOnlyList<CheckResult> GetEffectiveBlockingFailures(ClaudeDamnReport report) =>
        ProtectionPolicyEvaluator.GetEffectiveBlockingFailures(report, _ignoreWebRtc);

    private static string FormatTripReason(IReadOnlyList<CheckResult> failures) =>
        ProtectionPolicyEvaluator.FormatTripReason(failures);

    private void Render(ClaudeDamnReport report)
    {
        ScheduleProofExpiry(report);
        RoutingScopeText.Text = RoutingPresentation.Coverage(_config, report, DateTimeOffset.UtcNow);
        if (!_networkChanges.RouteNotificationsActive)
            RoutingScopeText.Text += "\n路由监听不可用，使用定时巡检";
        TrackNetworkStatus(report);
        _monitor = new MonitorSnapshot(report, _config);
        RefreshCheckRows();
        var issues = GetEffectiveBlockingFailures(report)
            .Select(check => $"{check.Title}（{check.Status}）：{check.Detail}")
            .ToArray();
        RenderDashboard(issues.Length);
        if (_blocked && issues.Length > 0)
        {
            TripReasonText.Text = string.Join("；", issues);
        }
        else if (!_blocked)
        {
            TripReasonText.Text = issues.Length == 0 ? "暂无" : string.Join("；", issues);
        }

        AdapterText.Text = string.IsNullOrWhiteSpace(report.Network.AdapterName)
            ? "未识别"
            : report.Network.AdapterName;
        ProxyClientText.Text = string.IsNullOrWhiteSpace(report.Network.ProxyClientDetail)
            ? report.Network.ProxyClientName
            : report.Network.ProxyClientDetail;

        var uiDecision = UiPresentationState.Evaluate(report, _blocked, _ignoreWebRtc, TripReasonText.Text);
        ExitIpText.Text = report.Network.SystemProxyConfigured
            ? uiDecision.ExitPathSummary
            : string.IsNullOrWhiteSpace(report.Network.ExitIp)
                ? string.IsNullOrWhiteSpace(report.Network.Ipv4ProbeDetail)
                    ? "未取得"
                    : "未取得（见检查详情）"
                : $"{report.Network.ExitIp} / {report.Network.ExitCountry}";
        BtnLaunchClaude.ToolTip = uiDecision.LaunchGateReason;

        ExitIpv6Text.Text = report.Network.PublicIpv6Routes is { Count: > 0 }
            ? $"IPv6 旁路网卡 {report.Network.PublicIpv6Routes.Count} 个 · {string.Join("、", report.Network.PublicIpv6Routes)}"
            : string.IsNullOrWhiteSpace(report.Network.ExitIpv6)
                ? report.Network.HasIpv6
                    ? $"IPv6 出口：未取得{FormatProbeDetail(report.Network.Ipv6ProbeDetail)}"
                    : "IPv6 出口：未启用"
                : $"{report.Network.ExitIpv6} / {report.Network.ExitIpv6Country}";
        var ipv6HasNoPublicEgress = report.Network.Ipv6ProbeDetail.Contains(
            "返回的地址不是 IPv6",
            StringComparison.OrdinalIgnoreCase);
        ExitIpv6Text.Foreground = report.Network.PublicIpv6Routes is { Count: > 0 }
            ? (WpfBrush)FindResource("StatusErrorBrush")
            : report.Network.HasIpv6 &&
              string.IsNullOrWhiteSpace(report.Network.ExitIpv6) &&
              !ipv6HasNoPublicEgress
                ? (WpfBrush)FindResource("StatusWarnBrush")
                : (WpfBrush)FindResource("MutedBrush");

        DnsText.Text = report.Network.DnsServers.Count > 0 ? $"{report.Network.DnsServers.Count} 个服务器" : "未取得";
        DnsSubText.Text = report.Network.DnsServers.Count > 0 ? string.Join(", ", report.Network.DnsServers)
            : _monitor.Caption(ClaudeDamnCheckIds.Dns, "未返回服务器地址");

        ProcessText.Text = $"{report.ProtectedProcesses.Count} 个进程";
        RenderWfpBadge(
            _monitor.ExpiredFor(ClaudeDamnCheckIds.WfpPolicy) ? "stale" : report.Network.WfpPolicyState,
            report.Network.WfpPolicyDetail,
            _monitor.FirewallRules);
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.VpnAdapter)) AdapterText.Text = "网卡数据已过期";
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.ProxyClient)) ProxyClientText.Text = "客户端状态已过期";
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.EgressIp)) ExitIpText.Text = "IPv4 数据已过期";
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.Ipv6)) ExitIpv6Text.Text = "IPv6 数据已过期";
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.ClaudeProcess)) ProcessText.Text = "进程数据已过期";
        if (_monitor.ExpiredFor(ClaudeDamnCheckIds.Dns))
        {
            DnsText.Text = "已过期";
            DnsSubText.Text = "请复检 DNS";
        }

        TimezoneText.Text = string.IsNullOrWhiteSpace(report.Network.ExitWindowsTimezone)
            ? "未取得出口时区"
            : $"{report.Network.ExitTimezone} → {report.Network.ExitWindowsTimezone}";
        TimezoneStatusText.Text = string.IsNullOrWhiteSpace(_timezoneOperationError)
            ? $"系统：{report.Network.CurrentWindowsTimezone}"
            : _timezoneOperationError;
        TimezoneStatusText.Foreground = string.IsNullOrWhiteSpace(_timezoneOperationError)
            ? (WpfBrush)FindResource("MutedBrush")
            : (WpfBrush)FindResource("StatusWarnBrush");
        LocaleStatusText.Text = string.IsNullOrWhiteSpace(report.Network.CurrentLocale)
            ? "地区格式：未读取"
            : $"系统 Locale：{report.Network.CurrentLocale}" +
              (string.IsNullOrWhiteSpace(report.Network.ExpectedLocale) ? string.Empty : $"（目标 {report.Network.ExpectedLocale}）");

        var udp = _monitor.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy);
        UdpProtectionStatus.Text = udp.Text;
        UdpProtectionStatus.Foreground = (WpfBrush)FindResource(udp.ToneKey);
        var webRtc = _monitor.ProtectionStatus(ClaudeDamnCheckIds.WebRtc);
        WebRtcStatus.Text = webRtc.Text;
        WebRtcStatus.Foreground = (WpfBrush)FindResource(webRtc.ToneKey);
        WebRtcSummary.Text = _monitor.WebRtcSummary;
        WebRtcText.Text = _monitor.HasWebRtcData ? string.Join(Environment.NewLine, BuildWebRtcLines(report)) : "";
        WebRtcText.Visibility = _monitor.HasWebRtcData ? Visibility.Visible : Visibility.Collapsed;
        IgnoreWebRtcCheckBox.ToolTip = _ignoreWebRtc
            ? "当前仅忽略 WebRTC 未验证状态，检测结果仍显示在面板中。确认泄露时仍会阻断网络。"
            : "WebRTC 未验证不会被当作泄露。发现非 VPN 出口的公网候选地址时会触发阻断。";
        ConnectionsText.Text = _monitor.TcpCount is null ? _monitor.Caption(ClaudeDamnCheckIds.ActiveConnections, "未采集")
            : string.Join(Environment.NewLine, report.Network.ActiveConnections.Prepend(_monitor.Connections));
        var audit = CurrentTelemetryAudit(report);
        ShowTelemetryState(audit);
        if (audit is not null && audit.TelemetryEnabled == _config.BlockDesktopTelemetry)
            ConnectionsText.Text = audit.Summary + Environment.NewLine + ConnectionsText.Text;
        LastCheckText.Text = _monitor.Expired > 0
            ? $"{_monitor.Expired} 项已过期，请复检 · 上次报告 {report.ObservedAt.ToLocalTime():HH:mm:ss}"
            : $"最近报告 {report.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {_monitor.Duration}";
        UpdateCompactWindow();

        if (_blocked)
        {
            SetProtectionState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
        }
        else
        {
            SetReportProtectionState(report);
        }
    }

    private void RenderDashboard(int blockingCount)
    {
        DashboardScroll.DataContext = new DashboardView(_monitor, blockingCount, key => (WpfBrush)FindResource(key));
        UpdateHomeActionState(blockingCount);
    }

    private void UpdateHomeActionState(int blockingCount)
    {
        var backgroundKey = "StatusUnknownBackgroundBrush";
        var foregroundKey = "StatusUnknownBrush";
        string title;
        string message;
        string steps;
        string primary;
        string secondary;

        if (_monitor is null || _lastReport is null)
        {
            title = "正在准备检查";
            message = "首页会集中显示已启用组件的状态。";
            steps = "点击“立即完整检查”开始，异常时这里会直接给出处理建议。";
            primary = "立即完整检查";
            secondary = "查看全部检查";
        }
        else if (_blocked)
        {
            backgroundKey = "StatusWarnBackgroundBrush";
            foregroundKey = "StatusWarnBrush";
            title = "保护已阻断";
            message = "为避免异常网络继续使用，Claude 当前处于阻断状态。";
            steps = "确认管理助手在线后，点击“检查并解除阻断”，通过复查后再启动 Claude。";
            primary = "检查并解除阻断";
            secondary = "查看异常";
        }
        else if (blockingCount > 0)
        {
            backgroundKey = "StatusErrorBackgroundBrush";
            foregroundKey = "StatusErrorBrush";
            var firstIssue = GetEffectiveBlockingFailures(_lastReport).FirstOrDefault();
            title = $"发现 {blockingCount} 项需要处理";
            message = firstIssue is null
                ? "有组件未通过检查，暂时不要启动 Claude。"
                : $"{firstIssue.Title}：{firstIssue.Detail}";
            steps = "先查看异常详情，按建议修复后点击“立即复查”。";
            primary = "查看异常";
            secondary = "立即复查";
        }
        else
        {
            backgroundKey = "StatusOkBackgroundBrush";
            foregroundKey = "StatusOkBrush";
            title = "保护状态正常";
            message = "已启用的检查组件均已完成检查，当前没有需要处理的异常。";
            steps = "继续保持监控，网络或客户端变化后会自动复查。";
            primary = "立即复查";
            secondary = "查看全部检查";
        }

        var background = (WpfBrush)FindResource(backgroundKey);
        var foreground = (WpfBrush)FindResource(foregroundKey);
        HomeActionCard.Background = background;
        HomeActionCard.BorderBrush = foreground;
        HomeActionDot.Fill = foreground;
        HomeActionTitle.Foreground = foreground;
        HomeActionTitle.Text = title;
        HomeActionMessage.Text = message;
        HomeActionSteps.Text = steps;
        BtnHomeActionPrimary.Content = primary;
        BtnHomeActionSecondary.Content = secondary;
        BtnHomeActionSecondary.IsEnabled = _monitor is not null;
    }

    private void RenderWfpBadge(string state, string detail, string ruleSummary)
    {
        WfpDetailText.Text = string.IsNullOrWhiteSpace(detail)
            ? $"WFP 状态：{state} · {ruleSummary}"
            : $"{detail} · {ruleSummary}";
        var normalizedState = state?.Trim().ToLowerInvariant();
        BtnEnableWfpHome.Content = normalizedState is "active" or "stale" ? "刷新 WFP" : "启用 WFP";
        switch (normalizedState)
        {
            case "active":
                if (!OperationInProgress) HomeWfpErrorText.Text = "";
                WfpBadgeText.Text = _config.WfpAllowLoopback ? "WFP：TUN+回环" : "WFP：TUN-only";
                WfpBadgeText.Foreground = (WpfBrush)FindResource("StatusOkBrush");
                WfpBadgeBorder.Background = (WpfBrush)FindResource("StatusOkBackgroundBrush");
                break;
            case "stale":
                WfpBadgeText.Text = "WFP：已过期";
                WfpBadgeText.Foreground = (WpfBrush)FindResource("StatusWarnBrush");
                WfpBadgeBorder.Background = (WpfBrush)FindResource("StatusWarnBackgroundBrush");
                break;
            case "unknown":
            case "unavailable":
                WfpBadgeText.Text = "WFP：未验证";
                WfpBadgeText.Foreground = (WpfBrush)FindResource("StatusUnknownBrush");
                WfpBadgeBorder.Background = (WpfBrush)FindResource("StatusUnknownBackgroundBrush");
                break;
            default:
                WfpBadgeText.Text = _config.WfpStrictEnabled ? "WFP：待启用" : "WFP：未启用";
                WfpBadgeText.Foreground = (WpfBrush)FindResource(_config.WfpStrictEnabled ? "StatusErrorBrush" : "MutedBrush");
                WfpBadgeBorder.Background = (WpfBrush)FindResource(_config.WfpStrictEnabled ? "StatusErrorBackgroundBrush" : "StatusUnknownBackgroundBrush");
                break;
        }
    }

    private void SetReportProtectionState(ClaudeDamnReport report)
    {
        var badge = UiPresentationState.ComputeBadge(report, blocked: false, _ignoreWebRtc);
        SetProtectionState(badge.Label, badge.BackgroundResourceKey, badge.ForegroundResourceKey);
    }

    private static IEnumerable<string> BuildWebRtcLines(ClaudeDamnReport report)
    {
        if (report.Network.BrowserWebRtc is { } browser)
        {
            yield return
                $"浏览器 ICE  {browser.Status}  完成={browser.Complete}  {browser.Detail}";
            if (!string.IsNullOrWhiteSpace(browser.Error))
            {
                yield return $"浏览器错误  {browser.Error}";
            }

            if (browser.Errors is { Count: > 0 })
            {
                foreach (var error in browser.Errors)
                {
                    yield return
                        $"ICE 错误  {error.Url}  code={error.Code}  {error.Text}".TrimEnd();
                }
            }
            else
            {
                yield return "ICE 错误  未报告";
            }

            foreach (var candidate in browser.Candidates)
            {
                yield return
                    $"候选地址  {candidate.Address}  {candidate.Kind}/{candidate.AddressFamily}";
            }
        }
        else
        {
            yield return "浏览器 ICE  未执行";
        }

        yield return "原生 STUN";
        foreach (var result in report.Network.StunResults)
        {
            yield return
                $"{result.Server}:{result.Port}  {result.Status}  {result.Address}  {result.Detail}";
        }
    }

    private void SetProtectionState(string text, string backgroundResource, string foregroundResource)
    {
        ProtectionStateText.Text = text;
        ProtectionStateBorder.Background = (WpfBrush)FindResource(backgroundResource);
        ProtectionStateText.Foreground = (WpfBrush)FindResource(foregroundResource);
        UpdateCompactWindow();
    }

    private void UpdateCompactWindow()
    {
        if (_compactWindow is null)
        {
            return;
        }

        _compactWindow.UpdateStatus(
            ProtectionStateText.Text,
            ProtectionStateText.Foreground,
            ExitIpText.Text,
            AdapterText.Text,
            LastCheckText.Text,
            WfpBadgeText.Text,
            AccountSubText.Text);
    }

    private long _nextTcpRefresh;
    private async Task<HelperStatusSnapshot?> QueryHelperStatusAsync(
        string adapterGuid,
        bool allowLoopback,
        CancellationToken cancellationToken)
    {
        var result = await HelperPipeClient.SendAsync(
            "status",
            null,
            adapterGuid: adapterGuid,
            allowLoopback: allowLoopback,
            timeoutMs: 5_000,
            cancellationToken: cancellationToken);
        if (result.Success && result.TcpOnlyState == "active") _nextTcpRefresh = 0;
        if (result.Success && result.TcpOnlyState == "stale" && _config.TcpOnlyEnabled &&
            !_exiting && !_allowExit && Environment.TickCount64 >= _nextTcpRefresh)
        {
            _nextTcpRefresh = Environment.TickCount64 + 30_000;
            var refresh = await HelperPipeClient.SendAsync("tcp-only-refresh", null, cancellationToken: cancellationToken);
            _logger.LogAction("auto-tcp-only-refresh", refresh.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
            if (refresh.Success)
                result = await HelperPipeClient.SendAsync("status", null, adapterGuid: adapterGuid,
                    allowLoopback: allowLoopback, timeoutMs: 5_000, cancellationToken: cancellationToken);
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
            TcpOnlyDetail: result.TcpOnlyDetail ?? string.Empty);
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
        var (ready, error) = await HelperPipeClient.EnsureStartedAsync();
        if (!ready)
        {
            _timezoneOperationError = error;
        }

        return ready;
    }

    private async Task EnsureExitTimezoneAsync(ClaudeDamnReport report)
    {
        var target = report.Network.ExitWindowsTimezone;
        if (string.IsNullOrWhiteSpace(target))
        {
            _timezoneOperationError = "无法取得出口 IP 对应的 Windows 时区，未修改系统时区";
            Render(report);
            return;
        }

        var current = report.Network.CurrentWindowsTimezone;
        if (string.IsNullOrWhiteSpace(current))
        {
            _timezoneOperationError = "无法读取当前 Windows 时区，未修改系统时区";
            Render(report);
            return;
        }

        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            _timezoneOperationError = string.Empty;
            TimezoneStatusText.Text = $"已匹配：{current}";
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

            if (ReferenceEquals(_lastReport, report)) Render(report);
            return;
        }

        _timezoneOperationError = string.Empty;
        TimezoneStatusText.Text = $"已临时切换：{target}，退出时恢复 {originalTimezone}";
        if (ReferenceEquals(_lastReport, report)) ApplyTimezoneResultToReport(report, target);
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
        Render(updatedReport);
        SaveClaudeDamnState(
            _blocked,
            TripReasonText.Text,
            _blocked ? DateTimeOffset.UtcNow : null,
            updatedReport.ObservedAt);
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

    private void SaveClaudeDamnState(
        bool blocked,
        string tripReason,
        DateTimeOffset? blockedAt,
        DateTimeOffset? lastCheckedAt)
    {
        var state = _stateStore.Load();
        _stateStore.Save(state with
        {
            Blocked = blocked,
            TripReason = tripReason,
            BlockedAt = blockedAt,
            LastCheckedAt = lastCheckedAt
        });
    }

    private static Task<HelperCallResult> SendHelperAsync(
        string command,
        ClaudeDamnReport? report,
        string? timezoneId = null,
        string? adapterGuid = null,
        bool allowLoopback = false,
        IReadOnlyList<string>? adapterNames = null) =>
        HelperPipeClient.SendAsync(command, report, timezoneId, adapterGuid, allowLoopback, adapterNames);

    private static string FormatProbeDetail(string detail) =>
        string.IsNullOrWhiteSpace(detail) ? string.Empty : $"（{detail}）";

    private sealed record ProxyModeOption(string Key, string Label);
}
