using System.Windows;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;

namespace ClaudeDamn.App;

public partial class MainWindow
{
    private long _draftRevision;

    private void InvalidateDraft()
    {
        _draftRevision++;
        DraftResultBox.Visibility = Visibility.Collapsed;
    }

    private ClaudeDamnConfig RoutingDraft() => (_settingsDraftBase ?? _uiBaselineConfig) with
    {
        ProxyClientMode = ProxyClientModeCombo.SelectedValue?.ToString() ?? ProxyClientModes.Auto,
        ExpectedExitIp = ExpectedIpBox.Text.Trim(),
        VpnAdapterPattern = VpnPatternBox.Text.Trim(),
        FlClashController = FlClashControllerBox.Text.Trim(),
        ClashProxyGroup = ClashProxyGroupBox.Text.Trim(),
        ClaudeDomains = SettingsService.ParseClaudeDomainsInput(ClaudeDomainsBox.Text),
        WfpStrictEnabled = WfpStrictCheckBox.IsChecked == true,
        WfpAllowLoopback = WfpLoopbackCheckBox.IsChecked == true,
        TcpOnlyEnabled = TcpOnlyCheckBox.IsChecked == true,
        BlockDesktopTelemetry = TelemetryCheckBox.IsChecked == true,
        BlockGatewayAnalytics = AnalyticsCheckBox.IsChecked == true,
        DisableCliTelemetry = CliTelemetryCheckBox.IsChecked == true,
        ClaudeRoutingEnabled = RoutingCheckBox.IsChecked == true,
        RoutingGatewayPublicKey = RoutingKeyBox.Text.Trim()
    };

    private void RefreshDomainList()
    {
        try
        {
            var input = new ClaudeDamnConfig(ClaudeDomains: SettingsService.ParseClaudeDomainsInput(ClaudeDomainsBox.Text));
            var normalized = ClaudeDamnConfigStore.SanitizeAndValidate(input, true);
            DomainListText.Text = ClaudeDomainCatalog.Describe(normalized with { ClaudeRoutingEnabled = RoutingCheckBox.IsChecked == true });
        }
        catch (ArgumentException error)
        {
            DomainListText.Text = error.Message;
        }
    }

    private void RefreshNetworkHistory()
    {
        var days = HistoryRangeBox.SelectedIndex switch { 1 => 7, 2 => 30, _ => 1 };
        var (events, summary) = _coordinator.NetworkHistoryFor(days);
        HistorySummaryText.Text = summary;
        NetworkHistoryBox.Text = events.Count == 0 ? "暂无网络事件" : string.Join(Environment.NewLine, events.Take(100));
        NetworkHistoryBox.ScrollToHome();
    }

    private void RoutingPreset_Click(object sender, RoutedEventArgs args)
    {
        var strict = sender is FrameworkElement { Tag: "strict" };
        RoutingCheckBox.IsChecked = strict;
        WfpStrictCheckBox.IsChecked = true;
        WfpLoopbackCheckBox.IsChecked = false;
        TcpOnlyCheckBox.IsChecked = strict;
        SettingsStatusText.Text = strict
            ? "严格设置将开启 WFP、TCP-only 和指定出口验证，关闭回环。请核对公钥和目标 IPv4 后保存。"
            : "标准设置将开启 WFP，关闭回环、TCP-only 和指定出口验证。保存后生效。";
    }

    private async void PreviewRouting_Click(object sender, RoutedEventArgs args)
    {
        if (OperationInProgress) return;
        var draft = ReferenceEquals(sender, BtnPreviewDraft);
        var revision = _draftRevision;
        string? text = null;
        await RunOperationAsync(sender, async () => text = await _coordinator.PreviewRoutingAsync(RoutingDraft, draft));
        if (text is null) return;
        if (draft)
        {
            if (revision != _draftRevision) return;
            DraftResultBox.Visibility = Visibility.Visible;
            DraftResultBox.Text = text;
            DraftResultBox.ScrollToHome();
        }
        else AppendToolOutput(text);
    }
}
