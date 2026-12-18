using System.Globalization;
using System.Windows;
using ClaudeDamn.Core;
using WpfBrush = System.Windows.Media.Brush;
using WpfCheckBox = System.Windows.Controls.CheckBox;

namespace ClaudeDamn.App;

public partial class MainWindow
{
    private void InitializeSettingsUi()
    {
        ClaudeDomainsBox.TextChanged += (_, _) => RefreshDomainList();
        RoutingCheckBox.Checked += (_, _) => RefreshDomainList();
        RoutingCheckBox.Unchecked += (_, _) => RefreshDomainList();
        foreach (var field in new[] { ClaudeDomainsBox, RoutingKeyBox, ExpectedIpBox, VpnPatternBox, FlClashControllerBox, ClashProxyGroupBox })
            field.TextChanged += (_, _) => InvalidateDraft();
        foreach (var field in new[] { RoutingCheckBox, WfpStrictCheckBox, WfpLoopbackCheckBox, TcpOnlyCheckBox, TelemetryCheckBox })
        {
            field.Checked += (_, _) => InvalidateDraft();
            field.Unchecked += (_, _) => InvalidateDraft();
        }
        ProxyClientModeCombo.SelectionChanged += (_, _) => InvalidateDraft();
        RefreshDomainList();
        ProxyClientModeCombo.ItemsSource = ProxyClientModes.All
            .Select(key => new ProxyModeOption(key, ProxyClientModes.DisplayName(key)))
            .ToArray();

        WebRtcPolicyCombo.ItemsSource = new[]
        {
            new ProxyModeOption(WebRtcPolicies.Proxy, WebRtcPolicies.DisplayName(WebRtcPolicies.Proxy)),
            new ProxyModeOption(WebRtcPolicies.Reject, WebRtcPolicies.DisplayName(WebRtcPolicies.Reject))
        };

        OptionalChecksPanel.Children.Clear();
        _optionalCheckBoxes.Clear();
        foreach (var id in ClaudeDamnCheckIds.OptionalIds)
        {
            var title = ClaudeDamnCheckIds.OptionalTitles.GetValueOrDefault(id, id);
            var cb = new WpfCheckBox
            {
                Content = title,
                Style = (Style)FindResource("ClaudeDamnCheckBoxStyle"),
                Margin = new Thickness(0, 4, 12, 4),
                IsChecked = true
            };
            _optionalCheckBoxes[id] = cb;
            OptionalChecksPanel.Children.Add(cb);
        }
    }

    private void MainTabControl_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabControl) || OperationInProgress)
        {
            return;
        }

        SyncExternalConfigIfChanged();
    }

    private void LoadConfigToUi(ClaudeDamnConfig cfg, bool updateBaseline = true)
    {
        ProxyClientModeCombo.SelectedValue = ProxyClientModes.Normalize(cfg.ProxyClientMode);
        WebRtcPolicyCombo.SelectedValue = WebRtcPolicies.Normalize(cfg.WebRtcPolicy);
        ExpectedCountryBox.Text = cfg.ExpectedExitCountry ?? string.Empty;
        ExpectedIpBox.Text = cfg.ExpectedExitIp ?? string.Empty;
        ExpectedLocaleBox.Text = cfg.ExpectedLocale ?? string.Empty;
        VpnPatternBox.Text = cfg.VpnAdapterPattern ?? string.Empty;
        FlClashControllerBox.Text = cfg.FlClashController ?? string.Empty;
        ClashProxyGroupBox.Text = cfg.ClashProxyGroup;
        LightIntervalBox.Text = cfg.LightIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        FullIntervalBox.Text = cfg.FullIntervalMinutes.ToString(CultureInfo.InvariantCulture);
        ClaudeDomainsBox.Text = string.Join(Environment.NewLine, cfg.ClaudeDomains ?? Array.Empty<string>());

        WfpStrictCheckBox.IsChecked = cfg.WfpStrictEnabled;
        WfpLoopbackCheckBox.IsChecked = cfg.WfpAllowLoopback;
        TcpOnlyCheckBox.IsChecked = cfg.TcpOnlyEnabled;
        TelemetryCheckBox.IsChecked = cfg.BlockDesktopTelemetry;
        RoutingCheckBox.IsChecked = cfg.ClaudeRoutingEnabled;
        RoutingKeyBox.Text = cfg.RoutingGatewayPublicKey ?? "";
        AllowOptionalFailuresCheckBox.IsChecked = cfg.AllowOptionalFailures;
        LoggingEnabledCheckBox.IsChecked = cfg.LoggingEnabled;

        foreach (var (id, cb) in _optionalCheckBoxes)
        {
            cb.IsChecked = !cfg.IsCheckDisabled(id);
        }

        IpRepUrlBox.Text = cfg.IpReputation?.Url ?? string.Empty;
        IpRepKeyBox.Clear();
        IpRepKeyStatusText.Text = !string.IsNullOrEmpty(cfg.IpReputation?.Key)
            ? "已配置 API Key（留空且 URL 未变时保持原密钥）"
            : "未配置 API Key";
        IpRepThresholdBox.Text = (cfg.IpReputation?.Threshold ?? 25).ToString("0.#", CultureInfo.InvariantCulture);
        IpRepCacheDaysBox.Text = (cfg.IpReputation?.CacheDays ?? 7).ToString(CultureInfo.InvariantCulture);

        _settingsDraftBase = updateBaseline ? null : cfg;
        if (updateBaseline) _uiBaselineConfig = cfg;
        InvalidateDraft();
    }

    private bool HasUnsavedSettingsEdits(ClaudeDamnConfig baseline)
    {
        if (_settingsDraftBase is not null)
        {
            return true;
        }

        if (!string.Equals(ProxyClientModeCombo.SelectedValue?.ToString(), ProxyClientModes.Normalize(baseline.ProxyClientMode), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(WebRtcPolicyCombo.SelectedValue?.ToString(), WebRtcPolicies.Normalize(baseline.WebRtcPolicy), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ExpectedCountryBox.Text, baseline.ExpectedExitCountry ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(ExpectedIpBox.Text, baseline.ExpectedExitIp ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(ExpectedLocaleBox.Text, baseline.ExpectedLocale ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(VpnPatternBox.Text, baseline.VpnAdapterPattern ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(FlClashControllerBox.Text, baseline.FlClashController ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(ClashProxyGroupBox.Text, baseline.ClashProxyGroup, StringComparison.Ordinal) ||
            !string.Equals(LightIntervalBox.Text, baseline.LightIntervalSeconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            !string.Equals(FullIntervalBox.Text, baseline.FullIntervalMinutes.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            !string.Equals(ClaudeDomainsBox.Text, string.Join(Environment.NewLine, baseline.ClaudeDomains ?? Array.Empty<string>()), StringComparison.Ordinal) ||
            (WfpStrictCheckBox.IsChecked == true) != baseline.WfpStrictEnabled ||
            (WfpLoopbackCheckBox.IsChecked == true) != baseline.WfpAllowLoopback ||
            (TelemetryCheckBox.IsChecked == true) != baseline.BlockDesktopTelemetry ||
            (TcpOnlyCheckBox.IsChecked == true) != baseline.TcpOnlyEnabled ||
            (RoutingCheckBox.IsChecked == true) != baseline.ClaudeRoutingEnabled ||
            RoutingKeyBox.Text != (baseline.RoutingGatewayPublicKey ?? "") ||
            (AllowOptionalFailuresCheckBox.IsChecked == true) != baseline.AllowOptionalFailures ||
            (LoggingEnabledCheckBox.IsChecked == true) != baseline.LoggingEnabled ||
            !string.Equals(IpRepUrlBox.Text, baseline.IpReputation?.Url ?? string.Empty, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(IpRepKeyBox.Password) ||
            !string.Equals(IpRepThresholdBox.Text, (baseline.IpReputation?.Threshold ?? 25).ToString("0.#", CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            !string.Equals(IpRepCacheDaysBox.Text, (baseline.IpReputation?.CacheDays ?? 7).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var (id, cb) in _optionalCheckBoxes)
        {
            if ((cb.IsChecked == true) != !baseline.IsCheckDisabled(id))
            {
                return true;
            }
        }

        return false;
    }

    private bool SyncExternalConfigIfChanged()
    {
        if (!_configStore.TryReloadIfChanged(ref _configFingerprint, out var reloaded))
        {
            return false;
        }

        _config = reloaded;
        if (_lastReport is not null)
        {
            _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, 0, false);
            Render(_lastReport);
        }
        RecordNetworkEvent(NetworkEventKind.SettingsChanged);
        if (_timer is not null)
        {
            _timer.Interval = MonitorInterval(_config);
        }

        if (!HasUnsavedSettingsEdits(_uiBaselineConfig))
        {
            LoadConfigToUi(_config, updateBaseline: true);
        }

        _fullCheckPending = true;
        return true;
    }

    private void DetectProxyGroupButton_Click(object sender, RoutedEventArgs e)
    {
        var detected = ClashInspector.DetectDefaultProxyGroup();
        ClashProxyGroupBox.Text = detected;
        SettingsStatusText.Text = $"已识别 Clash 代理组：{detected}（点击「保存设置并重新检查」后生效）";
        SettingsStatusText.Foreground = (WpfBrush)FindResource("AccentHoverBrush");
    }

    private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation(sender, "正在保存设置并重新检查…"))
        {
            return;
        }

        try
        {
            if (!int.TryParse(LightIntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lightSec))
            {
                throw new ArgumentException("轻量检查间隔必须是整数秒");
            }

            if (!int.TryParse(FullIntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fullMin))
            {
                throw new ArgumentException("完整检查间隔必须是整数分钟");
            }

            IpReputationConfig? ipRep = null;
            var repUrl = IpRepUrlBox.Text.Trim();
            if (!string.IsNullOrEmpty(repUrl))
            {
                if (!double.TryParse(IpRepThresholdBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
                {
                    throw new ArgumentException("IP 信誉风险分阈值必须是数字（0-100）");
                }

                if (!int.TryParse(IpRepCacheDaysBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cacheDays))
                {
                    throw new ArgumentException("IP 信誉缓存天数必须是整数（1-90）");
                }

                ipRep = new IpReputationConfig(repUrl, IpRepKeyBox.Password, threshold, cacheDays);
            }

            var disabledOptional = _optionalCheckBoxes
                .Where(pair => pair.Value.IsChecked != true)
                .Select(pair => pair.Key)
                .ToArray();

            var latestDisk = _configStore.Load();
            var previousWfpStrict = latestDisk.WfpStrictEnabled;
            var previousWfpLoopback = latestDisk.WfpAllowLoopback;

            var uiCandidate = RoutingDraft() with
            {
                WebRtcPolicy = WebRtcPolicyCombo.SelectedValue?.ToString() ?? WebRtcPolicies.Proxy,
                ExpectedExitCountry = ExpectedCountryBox.Text.Trim(),
                ExpectedLocale = ExpectedLocaleBox.Text.Trim(),
                LightIntervalSeconds = lightSec,
                FullIntervalMinutes = fullMin,
                AllowOptionalFailures = AllowOptionalFailuresCheckBox.IsChecked == true,
                LoggingEnabled = LoggingEnabledCheckBox.IsChecked == true,
                DisabledOptionalChecks = disabledOptional,
                IpReputation = ipRep
            };

            var candidate = _settingsDraftBase is not null
                ? ClaudeDamnConfigStore.SanitizeAndValidate(uiCandidate, throwOnError: true)
                : MergeUiEditsOverLatestConfig(_uiBaselineConfig, latestDisk, uiCandidate);

            var (savedConfig, tcpOnlyNotice) = await SaveConfigWithTcpOnlyTransitionAsync(
                latestDisk,
                candidate,
                _configStore,
                cmd => SendHelperAsync(cmd, null));
            _config = savedConfig;
            RecordNetworkEvent(NetworkEventKind.SettingsChanged);
            _configFingerprint = _configStore.CaptureFingerprint();
            _timer.Interval = MonitorInterval(_config);
            LoadConfigToUi(_config, updateBaseline: true);
            if (!string.IsNullOrEmpty(tcpOnlyNotice) && tcpOnlyNotice.Contains("未确认", StringComparison.Ordinal))
            {
                AppendToolOutput("[警告] " + tcpOnlyNotice.TrimStart('；'));
            }

            if (latestDisk.BlockDesktopTelemetry != _config.BlockDesktopTelemetry)
                tcpOnlyNotice += "；请在工具中修复 Clash 置顶规则以应用遥测设置";
            var wfpNotice = string.Empty;
            if (_config.WfpStrictEnabled &&
                (!previousWfpStrict || previousWfpLoopback != _config.WfpAllowLoopback))
            {
                var currentReport = await RunCheckAsync(false) ?? _lastReport;
                if (!string.IsNullOrWhiteSpace(currentReport?.Network.AdapterGuid))
                {
                    var wfpRes = await SendHelperAsync(
                        "wfp-enable",
                        currentReport,
                        adapterGuid: currentReport!.Network.AdapterGuid,
                        allowLoopback: _config.WfpAllowLoopback);
                    wfpNotice = wfpRes.Success ? "；WFP 出站锁已自动应用" : $"；WFP 应用失败（{wfpRes.Detail}）";
                }
            }

            SettingsStatusText.Text = $"✓ 设置已保存至 config.json{tcpOnlyNotice}{wfpNotice}，正在重新执行完整检查…";
            SettingsStatusText.Foreground = (WpfBrush)FindResource("StatusOkBrush");
            _logger.LogAction("save-config", "ok", 0, enabled: _config.LoggingEnabled);
            await RunCheckAsync(true);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = $"✕ 保存失败：{ex.Message}";
            SettingsStatusText.Foreground = (WpfBrush)FindResource("StatusErrorBrush");
        }
        finally
        {
            EndOperation();
        }
    }

    internal static ClaudeDamnConfig MergeUiEditsOverLatestConfig(
        ClaudeDamnConfig uiBaseline,
        ClaudeDamnConfig latestDisk,
        ClaudeDamnConfig uiCandidate)
    {
        var baseline = ClaudeDamnConfigStore.SanitizeAndValidate(uiBaseline, throwOnError: false);
        var disk = ClaudeDamnConfigStore.SanitizeAndValidate(latestDisk, throwOnError: false);
        var candidate = ClaudeDamnConfigStore.SanitizeAndValidate(uiCandidate, throwOnError: true);

        var baselineDisabled = new HashSet<string>(
            baseline.DisabledOptionalChecks ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var candidateDisabled = new HashSet<string>(
            candidate.DisabledOptionalChecks ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var disabledChanged = !baselineDisabled.SetEquals(candidateDisabled);

        return disk with
        {
            ProxyClientMode = !string.Equals(candidate.ProxyClientMode, baseline.ProxyClientMode, StringComparison.OrdinalIgnoreCase)
                ? candidate.ProxyClientMode
                : disk.ProxyClientMode,
            WebRtcPolicy = !string.Equals(candidate.WebRtcPolicy, baseline.WebRtcPolicy, StringComparison.OrdinalIgnoreCase)
                ? candidate.WebRtcPolicy
                : disk.WebRtcPolicy,
            ExpectedExitCountry = !string.Equals(candidate.ExpectedExitCountry, baseline.ExpectedExitCountry, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedExitCountry
                : disk.ExpectedExitCountry,
            ExpectedExitIp = !string.Equals(candidate.ExpectedExitIp, baseline.ExpectedExitIp, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedExitIp
                : disk.ExpectedExitIp,
            ExpectedLocale = !string.Equals(candidate.ExpectedLocale, baseline.ExpectedLocale, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedLocale
                : disk.ExpectedLocale,
            VpnAdapterPattern = !string.Equals(candidate.VpnAdapterPattern, baseline.VpnAdapterPattern, StringComparison.Ordinal)
                ? candidate.VpnAdapterPattern
                : disk.VpnAdapterPattern,
            FlClashController = !string.Equals(candidate.FlClashController, baseline.FlClashController, StringComparison.OrdinalIgnoreCase)
                ? candidate.FlClashController
                : disk.FlClashController,
            ClashProxyGroup = !string.Equals(candidate.ClashProxyGroup, baseline.ClashProxyGroup, StringComparison.Ordinal)
                ? candidate.ClashProxyGroup
                : disk.ClashProxyGroup,
            LightIntervalSeconds = candidate.LightIntervalSeconds != baseline.LightIntervalSeconds
                ? candidate.LightIntervalSeconds
                : disk.LightIntervalSeconds,
            FullIntervalMinutes = candidate.FullIntervalMinutes != baseline.FullIntervalMinutes
                ? candidate.FullIntervalMinutes
                : disk.FullIntervalMinutes,
            ClaudeDomains = !(candidate.ClaudeDomains ?? []).SequenceEqual(baseline.ClaudeDomains ?? [])
                ? candidate.ClaudeDomains
                : disk.ClaudeDomains,
            WfpStrictEnabled = candidate.WfpStrictEnabled != baseline.WfpStrictEnabled
                ? candidate.WfpStrictEnabled
                : disk.WfpStrictEnabled,
            WfpAllowLoopback = candidate.WfpAllowLoopback != baseline.WfpAllowLoopback
                ? candidate.WfpAllowLoopback
                : disk.WfpAllowLoopback,
            BlockDesktopTelemetry = candidate.BlockDesktopTelemetry != baseline.BlockDesktopTelemetry
                ? candidate.BlockDesktopTelemetry : disk.BlockDesktopTelemetry,
            TcpOnlyEnabled = candidate.TcpOnlyEnabled != baseline.TcpOnlyEnabled
                ? candidate.TcpOnlyEnabled
                : disk.TcpOnlyEnabled,
            ClaudeRoutingEnabled = candidate.ClaudeRoutingEnabled != baseline.ClaudeRoutingEnabled
                ? candidate.ClaudeRoutingEnabled : disk.ClaudeRoutingEnabled,
            RoutingGatewayPublicKey = (candidate.RoutingGatewayPublicKey ?? "") != (baseline.RoutingGatewayPublicKey ?? "")
                ? candidate.RoutingGatewayPublicKey : disk.RoutingGatewayPublicKey,
            AllowOptionalFailures = candidate.AllowOptionalFailures != baseline.AllowOptionalFailures
                ? candidate.AllowOptionalFailures
                : disk.AllowOptionalFailures,
            LoggingEnabled = candidate.LoggingEnabled != baseline.LoggingEnabled
                ? candidate.LoggingEnabled
                : disk.LoggingEnabled,
            DisabledOptionalChecks = disabledChanged
                ? candidate.DisabledOptionalChecks
                : disk.DisabledOptionalChecks,
            IpReputation = IpReputationChangedInUi(baseline.IpReputation, candidate.IpReputation)
                ? candidate.IpReputation
                : disk.IpReputation
        };
    }

    private static string[]? ParseClaudeDomainsInput(string value)
    {
        var domains = value
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return domains.Length == 0 ? null : domains;
    }

    private static bool IpReputationChangedInUi(IpReputationConfig? baseline, IpReputationConfig? candidate)
    {
        if (baseline is null && candidate is null)
        {
            return false;
        }

        if (baseline is null || candidate is null)
        {
            return true;
        }

        return !string.Equals(baseline.Url, candidate.Url, StringComparison.Ordinal) ||
               !string.IsNullOrEmpty(candidate.Key) ||
               Math.Abs(baseline.Threshold - candidate.Threshold) > 1e-9 ||
               baseline.CacheDays != candidate.CacheDays;
    }

    internal static async Task<(ClaudeDamnConfig SavedConfig, string TcpOnlyNotice)> SaveConfigWithTcpOnlyTransitionAsync(
        ClaudeDamnConfig previousConfig,
        ClaudeDamnConfig candidateConfig,
        ClaudeDamnConfigStore configStore,
        Func<string, Task<HelperCallResult>> sendHelperAsync)
    {
        var validated = ClaudeDamnConfigStore.SanitizeAndValidate(candidateConfig, throwOnError: true);

        if (previousConfig.TcpOnlyEnabled && !validated.TcpOnlyEnabled)
        {
            var disableRes = await sendHelperAsync("tcp-only-disable");
            if (!disableRes.Success)
            {
                throw new InvalidOperationException(
                    $"TCP-only 托管规则未确认清理，已保留启用状态（{disableRes.Detail}）；请启动或重连管理员助手后重试");
            }

            var disabledSaved = configStore.Save(validated, preserveExistingApiKeyIfEmpty: true);
            return (disabledSaved, "；TCP-only 规则已清理");
        }

        var saved = configStore.Save(validated, preserveExistingApiKeyIfEmpty: true);
        if (!previousConfig.TcpOnlyEnabled && saved.TcpOnlyEnabled)
        {
            var enableRes = await sendHelperAsync("tcp-only-enable");
            var notice = enableRes.Success
                ? "；TCP-only 规则已应用"
                : $"；TCP-only 未确认（{enableRes.Detail}）";
            return (saved, notice);
        }

        return (saved, string.Empty);
    }

    private void PreviousSettings_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var previous = _configStore.LoadPrevious();
            if (HasUnsavedSettingsEdits(_uiBaselineConfig) &&
                System.Windows.MessageBox.Show("要用上次保存的配置替换当前草稿吗？", "载入旧设置",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            LoadConfigToUi(previous, updateBaseline: false);
            SettingsStatusText.Text = "已载入上次设置，保存后生效。旧快照不含 API 密钥，数据源变更时请重新填写。";
            SettingsStatusText.Foreground = (WpfBrush)FindResource("AccentHoverBrush");
        }
        catch (Exception)
        {
            SettingsStatusText.Text = "暂无可用的上次配置，当前设置未改变。";
            SettingsStatusText.Foreground = (WpfBrush)FindResource("StatusWarnBrush");
        }
    }

    private void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        LoadConfigToUi(ClaudeDamnConfig.CreateDefault(), updateBaseline: false);
        SettingsStatusText.Text = "已加载默认参数，点击「保存设置并重新检查」后生效。";
        SettingsStatusText.Foreground = (WpfBrush)FindResource("AccentHoverBrush");
    }
}
