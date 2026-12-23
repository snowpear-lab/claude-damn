using System.Globalization;
using System.Windows;
using ClaudeDamn.App.Runtime;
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
        foreach (var field in new[] { RoutingCheckBox, WfpStrictCheckBox, WfpLoopbackCheckBox, TcpOnlyCheckBox, TelemetryCheckBox, AnalyticsCheckBox, CliTelemetryCheckBox })
        {
            field.Checked += (_, _) => InvalidateDraft();
            field.Unchecked += (_, _) => InvalidateDraft();
        }
        ProxyClientModeCombo.SelectionChanged += (_, _) => InvalidateDraft();
        SettingsForm.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new RoutedEventHandler(SettingsField_Changed));
        SettingsForm.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(SettingsField_Changed));
        SettingsForm.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(SettingsField_Changed));
        SettingsForm.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new RoutedEventHandler(SettingsField_Changed));
        SettingsForm.AddHandler(System.Windows.Controls.PasswordBox.PasswordChangedEvent, new RoutedEventHandler(SettingsField_Changed));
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
        ExitIpAllowlistCheckBox.IsChecked = cfg.ExitIpAllowlistEnabled;
        ExitIpAllowlistBox.Text = string.Join(Environment.NewLine, cfg.ExitIpAllowlist ?? []);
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
        AnalyticsCheckBox.IsChecked = cfg.BlockGatewayAnalytics;
        CliTelemetryCheckBox.IsChecked = cfg.DisableCliTelemetry;
        ShowTelemetryState(SettingsService.CurrentTelemetryAudit(_lastReport));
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
        IpRepCacheHoursBox.Text = (cfg.IpReputation?.EffectiveCacheHours ?? 1).ToString(CultureInfo.InvariantCulture);
        IpRepCrossValidateBox.IsChecked = cfg.IpReputation?.CrossValidate ?? true;
        IpRepIscBox.IsChecked = cfg.IpReputation?.QueryIsc ?? false;

        _settingsDraftBase = updateBaseline ? null : cfg;
        if (updateBaseline) _uiBaselineConfig = cfg;
        InvalidateDraft();
        QueueSettingsDirtyRefresh();
    }

    private bool _settingsDirtyRefreshQueued;

    private void SettingsField_Changed(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase { IsReadOnly: true }) return;
        QueueSettingsDirtyRefresh();
    }

    private void QueueSettingsDirtyRefresh()
    {
        if (_settingsDirtyRefreshQueued) return;
        _settingsDirtyRefreshQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _settingsDirtyRefreshQueued = false;
            SettingsDirtyIndicator.Visibility = HasUnsavedSettingsEdits(_uiBaselineConfig) ? Visibility.Visible : Visibility.Collapsed;
        }));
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
            (ExitIpAllowlistCheckBox.IsChecked == true) != baseline.ExitIpAllowlistEnabled ||
            !SettingsService.ParseExitIps(ExitIpAllowlistBox.Text).SequenceEqual(baseline.ExitIpAllowlist ?? []) ||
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
            (AnalyticsCheckBox.IsChecked == true) != baseline.BlockGatewayAnalytics ||
            (CliTelemetryCheckBox.IsChecked == true) != baseline.DisableCliTelemetry ||
            (TcpOnlyCheckBox.IsChecked == true) != baseline.TcpOnlyEnabled ||
            (RoutingCheckBox.IsChecked == true) != baseline.ClaudeRoutingEnabled ||
            RoutingKeyBox.Text != (baseline.RoutingGatewayPublicKey ?? "") ||
            (AllowOptionalFailuresCheckBox.IsChecked == true) != baseline.AllowOptionalFailures ||
            (LoggingEnabledCheckBox.IsChecked == true) != baseline.LoggingEnabled ||
            !string.Equals(IpRepUrlBox.Text, baseline.IpReputation?.Url ?? string.Empty, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(IpRepKeyBox.Password) ||
            !string.Equals(IpRepThresholdBox.Text, (baseline.IpReputation?.Threshold ?? 25).ToString("0.#", CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            (IpRepCrossValidateBox.IsChecked == true) != (baseline.IpReputation?.CrossValidate ?? true) ||
            (IpRepIscBox.IsChecked == true) != (baseline.IpReputation?.QueryIsc ?? false) ||
            !string.Equals(IpRepCacheHoursBox.Text, (baseline.IpReputation?.EffectiveCacheHours ?? 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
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

    private bool SyncExternalConfigIfChanged() => _coordinator.SyncExternalConfigIfChanged();

    private void DetectProxyGroupButton_Click(object sender, RoutedEventArgs e)
    {
        var detected = ClashInspector.DetectDefaultProxyGroup();
        ClashProxyGroupBox.Text = detected;
        SettingsStatusText.Text = $"已识别 Clash 代理组：{detected}（点击「保存设置并重新检查」后生效）";
        SettingsStatusText.Foreground = (WpfBrush)FindResource("AccentHoverBrush");
    }

    private void TelemetryCheckBox_Click(object sender, RoutedEventArgs e) => ShowTelemetryState(SettingsService.CurrentTelemetryAudit(_lastReport));

    private void ShowTelemetryState(LiveRouteAudit? audit)
    {
        var enabled = TelemetryCheckBox.IsChecked == true;
        var pending = enabled != _config.BlockDesktopTelemetry ||
            (AnalyticsCheckBox.IsChecked == true) != _config.BlockGatewayAnalytics ||
            (CliTelemetryCheckBox.IsChecked == true) != _config.DisableCliTelemetry;
        var current = audit?.MatchesTelemetryMode(_config) == true ? audit : null;
        TelemetryStatusText.Text = pending
            ? enabled && !_config.IndependentGatewayEnabled && audit?.ControllerMode == "global"
                ? "待开启。保存后将通过 Clash Verge 的 DNS 和 hosts 阻断上报域名，保留全局模式。"
                : "遥测设置待保存。点击“保存设置并重新检查”应用更改。"
            : current?.ControllerMode == "gateway" ? current.Summary
            : current?.TelemetryState ?? (enabled ? "已开启，规则待核验。" : "已关闭，规则待核验。");
        var tone = pending || current is not { Collected: true } ? "MutedBrush"
            : current.BlockingEnabled && current.MatchesTelemetrySetting(enabled) ? "StatusOkBrush"
            : current.BlockingEnabled || current.RejectPresent || current.GlobalDnsScriptPresent ? "StatusWarnBrush" : "MutedBrush";
        TelemetryStatusText.Foreground = (WpfBrush)FindResource(tone);
    }

    private void ShowSettingsMessage(SettingsMessage message)
    {
        var brush = message.ToneKey is null ? null : (WpfBrush)FindResource(message.ToneKey);
        if (message.Target is SettingsMessageTarget.Settings or SettingsMessageTarget.Both)
        {
            SettingsStatusText.Text = message.Text;
            if (brush is not null) SettingsStatusText.Foreground = brush;
        }

        if (message.Target is SettingsMessageTarget.Telemetry or SettingsMessageTarget.Both)
        {
            TelemetryStatusText.Text = message.Text;
            if (brush is not null) TelemetryStatusText.Foreground = brush;
        }
    }

    private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (OperationInProgress)
        {
            return;
        }

        ClaudeDamnConfig uiCandidate;
        try
        {
            uiCandidate = ReadSettingsForm();
        }
        catch (Exception ex)
        {
            ShowSettingsMessage(new SettingsMessage($"✕ 保存失败：{ex.Message}", "StatusErrorBrush", SettingsMessageTarget.Settings));
            return;
        }

        try
        {
            await RunOperationAsync(sender, () => _coordinator.SaveSettingsAsync(
                uiCandidate,
                _uiBaselineConfig,
                fromDraft: _settingsDraftBase is not null,
                ShowSettingsMessage));
        }
        finally
        {
            QueueSettingsDirtyRefresh();
        }
    }

    /// <summary>Reads every settings field into a config. Throws <see cref="ArgumentException"/> on unparsable numbers.</summary>
    private ClaudeDamnConfig ReadSettingsForm()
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

            if (!int.TryParse(IpRepCacheHoursBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) ||
                hours is < 1 or > 2160)
            {
                throw new ArgumentException("IP 信誉缓存时长必须是 1–2160 的整数（小时）");
            }

            ipRep = new IpReputationConfig(repUrl, IpRepKeyBox.Password, threshold,
                CrossValidate: IpRepCrossValidateBox.IsChecked == true, QueryIsc: IpRepIscBox.IsChecked == true).WithCacheHours(hours);
        }

        var disabledOptional = _optionalCheckBoxes
            .Where(pair => pair.Value.IsChecked != true)
            .Select(pair => pair.Key)
            .ToArray();

        return RoutingDraft() with
        {
            WebRtcPolicy = WebRtcPolicyCombo.SelectedValue?.ToString() ?? WebRtcPolicies.Proxy,
            ExpectedExitCountry = ExpectedCountryBox.Text.Trim(),
            ExitIpAllowlistEnabled = ExitIpAllowlistCheckBox.IsChecked == true,
            ExitIpAllowlist = SettingsService.ParseExitIps(ExitIpAllowlistBox.Text),
            ExpectedLocale = ExpectedLocaleBox.Text.Trim(),
            LightIntervalSeconds = lightSec,
            FullIntervalMinutes = fullMin,
            AllowOptionalFailures = AllowOptionalFailuresCheckBox.IsChecked == true,
            LoggingEnabled = LoggingEnabledCheckBox.IsChecked == true,
            DisabledOptionalChecks = disabledOptional,
            IpReputation = ipRep
        };
    }

    private void PreviousSettings_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var previous = _coordinator.ConfigStore.LoadPrevious();
            if (HasUnsavedSettingsEdits(_uiBaselineConfig) &&
                !((IUserPrompt)this).Confirm("载入旧设置", "要用上次保存的配置替换当前草稿吗？", false, "替换草稿")) return;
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
