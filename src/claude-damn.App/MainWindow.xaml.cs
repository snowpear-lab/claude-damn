using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfMessageBox = System.Windows.MessageBox;

namespace ClaudeDamn.App;

/// <summary>Legacy main window. Protection runs in <see cref="ProtectionCoordinator"/>; this window renders <see cref="AppState"/>.</summary>
public partial class MainWindow : Window, IUserPrompt, IMainWindowHost
{
    private readonly ObservableCollection<MonitorRow> _visibleRows = new();
    private readonly Dictionary<string, WpfCheckBox> _optionalCheckBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProtectionCoordinator _coordinator;
    private readonly TrayHost _tray;

    private ClaudeDamnConfig _uiBaselineConfig;
    private ClaudeDamnConfig? _settingsDraftBase;
    private WpfButton? _operationButton;
    private string? _selectedCheckId;

    private AppState State => _coordinator.State;
    private ClaudeDamnConfig _config => State.Config;
    private ClaudeDamnReport? _lastReport => _coordinator.LastReport;
    private MonitorSnapshot? _monitor => State.Monitor;
    private BlockNotice? _trip => State.Trip;
    private bool _blocked => State.Blocked;
    private bool _ignoreWebRtc => State.IgnoreWebRtc;
    private bool OperationInProgress => State.IsBusy;
    private string _timezoneOperationError => State.TimezoneError;
    private AccountSlotManager _accountManager => _coordinator.Accounts;

    public MainWindow()
    {
        InitializeComponent();
        ChecksList.ItemsSource = _visibleRows;
        CheckFilters.ItemsSource = CheckFilter.Options;
        CheckFilters.SelectedItem = CheckFilter.All;

        _coordinator = new ProtectionCoordinator(WebRtcWebView, this, Dispatcher);
        _tray = new TrayHost(_coordinator, ShowFromTray, ShowTripReason);
        _coordinator.Notifier = _tray;
        RenderDashboard(0);

        HistoryRangeBox.SelectionChanged += (_, _) => RefreshNetworkHistory();
        RefreshNetworkHistory();
        _uiBaselineConfig = _config;
        IgnoreWebRtcCheckBox.IsChecked = _ignoreWebRtc;
        if (_blocked)
        {
            DisplayTrip();
        }

        InitializeSettingsUi();
        LoadConfigToUi(_config);
        RefreshAccountUi();
        KeepPathsTextBox.Text = _accountManager.ReadKeepPathsText();

        State.PropertyChanged += State_PropertyChanged;
        ApplyBadge();
        _coordinator.ToolOutput += output =>
        {
            if (output.Append) AppendToolOutput(output.Text);
            else ToolOutputTextBox.Text = output.Text;
        };
        _coordinator.ConfigLoaded += (config, force) =>
        {
            if (force || !HasUnsavedSettingsEdits(_uiBaselineConfig))
            {
                LoadConfigToUi(config, updateBaseline: true);
            }
        };
        _coordinator.NetworkInvalidated += () => DraftResultBox.Visibility = Visibility.Collapsed;
        _coordinator.ExitApproved += () =>
        {
            _tray.HideIcon();
            Close();
        };

        Closing += (_, args) =>
        {
            if (!_coordinator.ExitAllowed)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _coordinator.Dispose();
            _tray.Dispose();
        };

        Loaded += async (_, _) =>
        {
            await _coordinator.StartAsync();
            _tray.RestoreCompactWindow();
            _coordinator.StartBackgroundUpdateCheck();
        };
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.RenderRevision):
                if (State.Presented is { } report) Render(report);
                break;
            case nameof(AppState.StatusLine):
                LastCheckText.Text = State.StatusLine;
                UpdateCompactWindow();
                break;
            case nameof(AppState.Badge):
                ApplyBadge();
                break;
            case nameof(AppState.Trip):
                if (_blocked) DisplayTrip();
                else HideTrip();
                break;
            case nameof(AppState.EmptyChecksMessage):
                ChecksPlaceholder.Text = State.EmptyChecksMessage;
                break;
            case nameof(AppState.TimezoneStatus):
            case nameof(AppState.TimezoneError):
                RenderTimezoneStatus();
                break;
            case nameof(AppState.WfpError):
                HomeWfpErrorText.Text = State.WfpError;
                break;
            case nameof(AppState.IsBusy):
            case nameof(AppState.UpdateInstalling):
                SetOperationControlsEnabled(!State.IsBusy && !State.UpdateInstalling);
                RenderUpdateState();
                break;
            case nameof(AppState.UpdateChecking):
            case nameof(AppState.UpdateStatus):
            case nameof(AppState.AvailableUpdate):
                RenderUpdateState();
                break;
            case nameof(AppState.NetworkEventRevision):
                RefreshNetworkHistory();
                break;
            case nameof(AppState.IgnoreWebRtc):
                IgnoreWebRtcCheckBox.IsChecked = State.IgnoreWebRtc;
                break;
        }
    }

    // ---------------------------------------------------------------- IUserPrompt

    void IUserPrompt.ShowMainWindow() => ShowFromTray();

    void IUserPrompt.Alert(string title, string message, bool warning) =>
        WpfMessageBox.Show(message, title, MessageBoxButton.OK, warning ? MessageBoxImage.Warning : MessageBoxImage.Information);

    bool IUserPrompt.Confirm(string title, string message, bool warning) =>
        (IsVisible
            ? WpfMessageBox.Show(this, message, title, MessageBoxButton.YesNo,
                warning ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No)
            : WpfMessageBox.Show(message, title, MessageBoxButton.YesNo,
                warning ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No)) == MessageBoxResult.Yes;

    // ---------------------------------------------------------------- operations

    /// <summary>Runs a coordinator operation, showing the busy spinner on the clicked button.</summary>
    private async Task RunOperationAsync(object sender, Func<Task> operation)
    {
        var button = !OperationInProgress && sender is WpfButton clicked ? clicked : null;
        if (button is not null)
        {
            _operationButton = button;
            ButtonVisuals.SetIsBusy(button, true);
        }

        try
        {
            await operation();
        }
        finally
        {
            if (button is not null && ReferenceEquals(_operationButton, button))
            {
                ButtonVisuals.SetIsBusy(button, false);
                _operationButton = null;
            }
        }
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
        IgnoreWebRtcCheckBox.IsEnabled = enabled;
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

    private void ShowTripReason_Click(object sender, RoutedEventArgs e) => ShowTripReason();

    private void ShowTripReason()
    {
        MainTabControl.SelectedItem = ChecksTab;
        RevealSelectedCheck();
    }

    private void HomeActionSecondary_Click(object sender, RoutedEventArgs e)
    {
        if (_blocked)
        {
            ShowTripReason();
            return;
        }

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
        if (OperationInProgress) return;
        var originalLabel = CheckButton.Content;
        try
        {
            CheckButton.Content = "正在检查…";
            await RunOperationAsync(sender, _coordinator.FullCheckAsync);
        }
        finally
        {
            CheckButton.Content = originalLabel;
        }
    }

    private async void RetestCheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (OperationInProgress || sender is not WpfButton { Tag: string checkId } button || string.IsNullOrWhiteSpace(checkId))
        {
            return;
        }

        ButtonVisuals.SetIsBusy(button, true);
        var previousSelection = _selectedCheckId;
        _selectedCheckId = checkId;
        try
        {
            if (!await _coordinator.RetestAsync(checkId))
            {
                if (_selectedCheckId == checkId) _selectedCheckId = previousSelection;
                return;
            }

            if (MainTabControl.SelectedItem != ChecksTab) return;
            if (ChecksList.SelectedItem is MonitorRow row && row.Check.Id == checkId)
                RevealSelectedCheck();
            else
                OpenChecks(CheckFilter.All, checkId);
        }
        finally
        {
            ButtonVisuals.SetIsBusy(button, false);
        }
    }

    private async void IgnoreWebRtcCheckBox_Click(object sender, RoutedEventArgs e) =>
        await _coordinator.SetIgnoreWebRtcAsync(IgnoreWebRtcCheckBox.IsChecked == true);

    private async void RecoverButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.RecoverAsync);

    private IReadOnlyList<CheckResult> GetEffectiveBlockingFailures(ClaudeDamnReport report) =>
        _coordinator.GetEffectiveBlockingFailures(report);

    private void ApplyBadge()
    {
        var badge = State.Badge;
        ProtectionStateText.Text = badge.Label;
        ProtectionStateBorder.Background = (WpfBrush)FindResource(badge.BackgroundResourceKey);
        ProtectionStateText.Foreground = (WpfBrush)FindResource(badge.ForegroundResourceKey);
        UpdateCompactWindow();
    }

    private void DisplayTrip()
    {
        if (_trip is not { } trip) return;
        TripHeading.Text = $"{trip.Heading} · 中断原因";
        TripReasonText.Text = trip.Reason;
        TripSummary.Text = $"{trip.Heading}　中断原因：{trip.Summary}";
        TripBanner.Visibility = TripDetails.Visibility = Visibility.Visible;
        UpdateHomeActionState(0);
        UpdateCompactWindow();
    }

    private void HideTrip()
    {
        TripBanner.Visibility = TripDetails.Visibility = Visibility.Collapsed;
        TripSummary.Text = TripReasonText.Text = string.Empty;
        UpdateHomeActionState(_lastReport is null ? 0 : GetEffectiveBlockingFailures(_lastReport).Count);
        UpdateCompactWindow();
    }

    private void RenderTimezoneStatus()
    {
        if (State.TimezoneStatus is { } status)
        {
            TimezoneStatusText.Text = status;
            TimezoneStatusText.Foreground = (WpfBrush)FindResource("MutedBrush");
            return;
        }

        if (State.Presented is not { } report) return;
        TimezoneStatusText.Text = string.IsNullOrWhiteSpace(_timezoneOperationError)
            ? $"系统：{report.Network.CurrentWindowsTimezone}"
            : _timezoneOperationError;
        TimezoneStatusText.Foreground = string.IsNullOrWhiteSpace(_timezoneOperationError)
            ? (WpfBrush)FindResource("MutedBrush")
            : (WpfBrush)FindResource("StatusWarnBrush");
    }

    private void Render(ClaudeDamnReport report)
    {
        RoutingScopeText.Text = RoutingPresentation.Coverage(_config, report, DateTimeOffset.UtcNow);
        if (!State.RouteNotificationsActive)
            RoutingScopeText.Text += "\n路由监听不可用，使用定时巡检";
        if (_monitor is null) return;
        RefreshCheckRows();
        RenderDashboard(GetEffectiveBlockingFailures(report).Count);

        AdapterText.Text = string.IsNullOrWhiteSpace(report.Network.AdapterName)
            ? "未识别"
            : report.Network.AdapterName;
        ProxyClientText.Text = string.IsNullOrWhiteSpace(report.Network.ProxyClientDetail)
            ? report.Network.ProxyClientName
            : report.Network.ProxyClientDetail;

        var uiDecision = UiPresentationState.Evaluate(report, _blocked, _ignoreWebRtc, _trip?.Reason);
        TripReasonText.Text = uiDecision.TripReasonDisplay;
        TripDetails.Visibility = _blocked || uiDecision.TripReasonDisplay != "暂无" ? Visibility.Visible : Visibility.Collapsed;
        if (!_blocked) TripHeading.Text = "当前阻断项";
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
        if (report.Network.IndependentGateway != null &&
            _monitor.Rows.FirstOrDefault(row => row.Check.Id == ClaudeDamnCheckIds.Dns) is { } domain)
        {
            DnsText.Text = "SOCKS5 上游";
            DnsSubText.Text = domain.Reading;
        }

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
        RenderTimezoneStatus();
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
        WebRtcText.Text = _monitor.HasWebRtcData ? string.Join(Environment.NewLine, EvidenceText.WebRtcLines(report)) : "";
        WebRtcText.Visibility = _monitor.HasWebRtcData ? Visibility.Visible : Visibility.Collapsed;
        IgnoreWebRtcCheckBox.ToolTip = _ignoreWebRtc
            ? "当前仅忽略 WebRTC 未验证状态，检测结果仍显示在面板中。确认泄露时仍会阻断网络。"
            : "WebRTC 未验证不会被当作泄露。发现非 VPN 出口的公网候选地址时会触发阻断。";
        ConnectionsText.Text = _monitor.TcpCount is null ? _monitor.Caption(ClaudeDamnCheckIds.ActiveConnections, "未采集")
            : string.Join(Environment.NewLine, report.Network.ActiveConnections.Prepend(_monitor.Connections));
        var audit = SettingsService.CurrentTelemetryAudit(report);
        ShowTelemetryState(audit);
        if (audit is not null && audit.TelemetryEnabled == _config.BlockDesktopTelemetry)
            ConnectionsText.Text = audit.Summary + Environment.NewLine + ConnectionsText.Text;
        UpdateCompactWindow();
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

        if (_trip is { } trip)
        {
            backgroundKey = "StatusWarnBackgroundBrush";
            foregroundKey = "StatusWarnBrush";
            title = trip.Unconfirmed ? "阻断未确认" : "保护已阻断";
            message = trip.Summary;
            steps = "排除异常后，点击“检查并解除阻断”，通过复查后再启动 Claude。";
            primary = "检查并解除阻断";
            secondary = "查看原因";
        }
        else if (_monitor is null || _lastReport is null)
        {
            title = "正在准备检查";
            message = "首页会集中显示已启用组件的状态。";
            steps = "点击“立即完整检查”开始，异常时这里会直接给出处理建议。";
            primary = "立即完整检查";
            secondary = "查看全部检查";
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
        BtnHomeActionSecondary.IsEnabled = _blocked || _monitor is not null;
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

    private void UpdateCompactWindow()
    {
        var status = ProtectionStateText.Text;
        var brush = ProtectionStateText.Foreground;
        var exitIp = ExitIpText.Text;
        var adapter = AdapterText.Text;
        var summary = _trip?.Summary ?? LastCheckText.Text;
        var wfp = WfpBadgeText.Text;
        var account = AccountSubText.Text;
        _tray.UpdateCompact(window => window.UpdateStatus(status, brush, exitIp, adapter, summary, wfp, account));
    }

    private static string FormatProbeDetail(string detail) =>
        string.IsNullOrWhiteSpace(detail) ? string.Empty : $"（{detail}）";

    private sealed record ProxyModeOption(string Key, string Label);
}
