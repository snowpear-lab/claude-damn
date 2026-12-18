using System.Windows;
using ClaudeDamn.Core;

namespace ClaudeDamn.App;

public partial class MainWindow
{
    private readonly Queue<NetworkEvent> _networkEvents = new();
    private readonly NetworkHistory _networkHistory;
    private CheckStatus? _lastRoutingStatus;
    private bool? _helperOnline;
    private IReadOnlyList<ClaudeRouteRow>? _previousRoutes;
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
        ClaudeDomains = ParseClaudeDomainsInput(ClaudeDomainsBox.Text),
        WfpStrictEnabled = WfpStrictCheckBox.IsChecked == true,
        WfpAllowLoopback = WfpLoopbackCheckBox.IsChecked == true,
        TcpOnlyEnabled = TcpOnlyCheckBox.IsChecked == true,
        BlockDesktopTelemetry = TelemetryCheckBox.IsChecked == true,
        ClaudeRoutingEnabled = RoutingCheckBox.IsChecked == true,
        RoutingGatewayPublicKey = RoutingKeyBox.Text.Trim()
    };

    private void RefreshDomainList()
    {
        try
        {
            var input = new ClaudeDamnConfig(ClaudeDomains: ParseClaudeDomainsInput(ClaudeDomainsBox.Text));
            var normalized = ClaudeDamnConfigStore.SanitizeAndValidate(input, true);
            DomainListText.Text = ClaudeDomainCatalog.Describe(normalized with { ClaudeRoutingEnabled = RoutingCheckBox.IsChecked == true });
        }
        catch (ArgumentException error)
        {
            DomainListText.Text = error.Message;
        }
    }

    private void RecordNetworkEvent(NetworkEventKind kind)
    {
        if (_networkEvents.Count >= 30) _networkEvents.Dequeue();
        _networkEvents.Enqueue(new(DateTimeOffset.UtcNow, kind));
        _networkHistory.Record(kind, _config.LoggingEnabled);
        RefreshNetworkHistory();
    }

    private void RefreshNetworkHistory()
    {
        var days = HistoryRangeBox.SelectedIndex switch { 1 => 7, 2 => 30, _ => 1 };
        var events = _config.LoggingEnabled ? _networkHistory.Recent(days) : _networkEvents.Reverse().ToArray();
        var prefix = !_config.LoggingEnabled ? "本次运行 · 未写入磁盘" :
            _networkHistory.StorageUnavailable ? "历史文件不可用" : $"近 {days} 天";
        HistorySummaryText.Text = $"{prefix} · {events.Count} 条 · 阻断 {events.Count(item => item.Kind == NetworkEventKind.Blocked)} 次";
        NetworkHistoryBox.Text = events.Count == 0 ? "暂无网络事件" : string.Join(Environment.NewLine, events.Take(100));
        NetworkHistoryBox.ScrollToHome();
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
        if (!TryBeginOperation(sender, "正在读取分流规则…")) return;
        var draft = ReferenceEquals(sender, BtnPreviewDraft);
        var revision = _draftRevision;
        void Display(string text)
        {
            if (draft)
            {
                if (revision != _draftRevision) return;
                DraftResultBox.Visibility = Visibility.Visible;
                DraftResultBox.Text = text;
                DraftResultBox.ScrollToHome();
            }
            else AppendToolOutput(text);
        }
        try
        {
            var input = draft ? RoutingDraft() : _configStore.Load();
            var config = ClaudeDamnConfigStore.SanitizeAndValidate(input with { ClaudeRoutingEnabled = false }, true)
                with { ClaudeRoutingEnabled = input.ClaudeRoutingEnabled };
            var version = _networkChanges.Version;
            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(_networkCycle.Token, _checkCancellation.Token);
            var preview = await Task.Run(() => RoutingPresentation.PreviewAsync(config, cycle.Token, draft));
            Display(NetworkCurrent(version) ? preview : "网络已变化，请重新预检。");
        }
        catch (ArgumentException error)
        {
            Display(error.Message);
        }
        catch (OperationCanceledException)
        {
            if (!_exiting) Display("预检中断，请重新预检。");
        }
        catch (Exception error)
        {
            if (!_exiting) Display($"分流预检失败，请检查本地控制接口（{error.GetType().Name}）");
        }
        finally
        {
            EndOperation();
        }
    }
}
