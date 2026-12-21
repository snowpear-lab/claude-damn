using System.Windows;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Shell.Pages;

// Consecutive samples can have identical directions but each starts a fresh pulse.
internal sealed record FlowPulse(bool Send, bool Receive, DateTimeOffset At);
internal sealed record FlowSegment(string Up, string Down, FlowPulse? Pulse, bool Dimmed);
internal sealed record FlowMetric(string Label, string Value, Tone Tone = Tone.Default);
internal sealed record FlowRow(string Time, string Id, string Target, string Stage, string Delay, Tone Tone);
internal sealed record FlowView(string State, Tone Tone, string Note, string Client, string Gateway, string Address,
    string Destination, string Exit, FlowSegment Ingress, FlowSegment Egress, FlowMetric[] Metrics,
    string HistoryTitle, FlowRow[] History, string Hint, string Action, bool CanSwitch, bool Retry)
{
    public bool Independent { get; init; }
    public double? Upload { get; init; }
    public double? Download { get; init; }
    public string UploadRate => Upload is { } up ? Size(up) + "/s" : "—";
    public string DownloadRate => Download is { } down ? Size(down) + "/s" : "—";
    public double[] UploadHistory { get; init; } = [];
    public double[] DownloadHistory { get; init; } = [];

    private static string Size(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.#} GB",
        >= 1048576 => $"{bytes / 1048576:0.#} MB",
        >= 1024 => $"{bytes / 1024:0.#} KB",
        _ => $"{bytes:0} B"
    };

    public static FlowView Compose(ClaudeDamnConfig config, ClaudeDamnReport? report, GatewayFlow? flow,
        GatewayFlow? previous, bool blocked)
    {
        var independent = config.IndependentGatewayEnabled;
        var network = report?.Network;
        var client = report == null ? "待检测" : report.ProtectedProcesses.Count == 0 ? "未运行" : $"{report.ProtectedProcesses.Count} 个进程";
        if (!independent) flow = null;
        var same = !blocked && flow != null && previous != null && previous.Session == flow.Session &&
            flow.Upload >= previous.Upload && flow.Download >= previous.Download && previous.At < flow.At &&
            (flow.At - previous.At).TotalSeconds <= 5;
        var sent = same ? Math.Max(0, flow!.Upload - previous!.Upload) : 0;
        var received = same ? Math.Max(0, flow!.Download - previous!.Download) : 0;
        var seconds = same ? (flow!.At - previous!.At).TotalSeconds : 1;
        var failure = flow?.Events.FirstOrDefault()?.Stage is "协商失败" or "传输中断" or "上游失败" or "策略拒绝";
        var state = blocked ? "已阻断" : !independent ? config.ManagedGatewayEnabled ? "系统 TUN" : "连接概览"
            : flow == null ? "未连接" : failure ? "连接异常" : sent + received > 0 ? "传输中" :
            flow.Active > 0 ? "已连接" : "等待连接";
        var tone = blocked || failure ? Tone.Error : flow != null ? Tone.Ok : independent ? Tone.Warn : Tone.Neutral;
        var note = blocked ? "保护策略已阻断 Claude，解除阻断前请检查失败项。"
            : !independent ? "显示最近一次检查结果。启用独立网关后可查看实时速率和连接记录。"
            : flow == null ? "未取得转发数据。请检查管理员助手和上游配置，完全退出 Claude 后重试。"
            : $"每秒更新   ·   {flow.At.ToLocalTime():HH:mm:ss}   ·   仅转发 TCP，直连及 UDP 已阻断";
        var activity = same && (sent + received > 0 || flow!.Connected > previous!.Connected);
        var pulse = activity ? new FlowPulse(sent > 0 || flow!.Connected > previous!.Connected, received > 0, flow!.At) : null;
        var dimmed = blocked || (independent && (flow == null || flow.Active == 0 && !activity));
        var first = new FlowSegment(same ? "↑ " + Size(sent / seconds) + "/s" : independent ? "TCP" : "端点",
            same ? "↓ " + Size(received / seconds) + "/s" : "", pulse, dimmed);
        var second = new FlowSegment(independent ? "SOCKS5" : "出口探测",
            flow?.ConnectMs is { } ms ? $"{ms} ms" : "", pulse, dimmed);
        var history = flow?.Events.Select(e => new FlowRow(e.At.ToLocalTime().ToString("HH:mm:ss"), $"#{e.Id}", e.Target,
            e.Stage, e.Milliseconds is { } elapsed ? $"{elapsed} ms" : "—",
            e.Stage == "已连接" ? Tone.Ok : e.Stage is "已结束" or "连接上游" ? Tone.Default : Tone.Error)).ToArray() ?? [];
        var endpoints = network?.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.ActiveConnections)?.Succeeded == true;
        var verified = !independent || (flow != null && network?.IndependentGateway?.Session == flow.Session);
        return new(state, tone, note, client, independent ? "claude-damn" : "WFP 出站锁",
            independent ? $"127.0.0.1:{ClaudeDamnConfig.IndependentPort}" : network?.WfpPolicyState switch
            { "active" => "已生效", "off" => "未启用", "stale" => "待刷新", _ => "未核验" },
            independent ? "上游出口" : "网络出口",
            verified && !string.IsNullOrWhiteSpace(network?.ExitCountry) ? network.ExitCountry + " · 已探测" : "待探测",
            first, second,
            independent ?
            [new("尝试连接", flow?.Attempts.ToString() ?? "—"), new("活跃 TCP", flow?.Active.ToString() ?? "—"),
             new("连接成功", flow?.Connected.ToString() ?? "—"), new("失败", flow?.Errors.ToString() ?? "—", flow?.Errors > 0 ? Tone.Error : Tone.Default),
             new("累计上传", flow == null ? "—" : Size(flow.Upload)), new("累计下载", flow == null ? "—" : Size(flow.Download))]
            : [new("活跃 TCP", endpoints ? network?.TcpEndpoints?.Count.ToString() ?? "—" : "—"),
               new("UDP 绑定", endpoints ? network?.UdpEndpoints?.Count.ToString() ?? "—" : "—"),
               new("目标路由匹配", network?.DestinationRoutes is { Count: > 0 } routes ? $"{routes.Count(r => r.Matches)}/{routes.Count}" : "—"),
               new("最后采集", report?.ObservedAt.ToLocalTime().ToString("HH:mm:ss") ?? "—")],
            !independent ? "关于独立网关" : history.Length > 0 ? "最近连接事件" : "暂无连接记录", history,
            independent ? "按本次网关会话统计，耗时为最近一次 SOCKS5 建连时间。仅显示目标类型和端口，不记录域名或内容。"
                : "独立网关仅接收 Claude 的代理连接，不修改系统路由或 DNS。需先配置 SOCKS5 上游，UDP 和 QUIC 将被阻断。",
            !independent ? "启用独立网关" : flow == null ? "重启独立网关" : "停用独立网关",
            !config.ManagedGatewayEnabled, independent && flow == null)
        {
            Independent = independent,
            Upload = same ? sent / seconds : null,
            Download = same ? received / seconds : null
        };
    }
}

public partial class GatewayPanel : System.Windows.Controls.UserControl
{
    private CancellationTokenSource? _poll;
    private GatewayFlow? _previous;
    private readonly Queue<(double Up, double Down)> _rates = new();
    public GatewayPanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => Refresh();
        DataContextChanged += (_, _) => Refresh();
        Unloaded += (_, _) => _poll?.Cancel();
        Loaded += (_, _) => Refresh();
    }

    internal void ShowSample(FlowView sample)
    {
        _poll?.Cancel();
        Card.DataContext = sample;
    }

    private async void Refresh()
    {
        _poll?.Cancel();
        if (!IsLoaded || !IsVisible || DataContext is not StatusViewModel vm) return;
        using var poll = new CancellationTokenSource();
        _poll = poll;
        _previous = null;
        _rates.Clear();
        var coordinator = vm.Coordinator;
        var state = coordinator.State;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                GatewayFlow? sample = null;
                if (state.Config.IndependentGatewayEnabled)
                {
                    try { sample = await coordinator.ReadFlowAsync(poll.Token); }
                    catch (Exception) { /* No sample is distinct from an idle relay. */ }
                }
                if (poll.IsCancellationRequested) break;
                var view = FlowView.Compose(state.Config, state.Presented, sample, _previous, state.Blocked);
                if (view.Upload is { } up && view.Download is { } down)
                {
                    _rates.Enqueue((up, down));
                    if (_rates.Count > 30) _rates.Dequeue();
                }
                else _rates.Clear();
                Card.DataContext = view with
                {
                    UploadHistory = _rates.Select(p => p.Up).ToArray(),
                    DownloadHistory = _rates.Select(p => p.Down).ToArray()
                };
                Switch.IsEnabled = Disable.IsEnabled = !state.IsBusy && !state.Exiting;
                _previous = state.Blocked ? null : sample;
            } while (await timer.WaitForNextTickAsync(poll.Token));
        }
        catch (OperationCanceledException) when (poll.IsCancellationRequested) { }
        finally { if (_poll == poll) _poll = null; }
    }

    private void ToggleDetails(object sender, RoutedEventArgs args)
    {
        var expand = Details.Visibility != Visibility.Visible;
        Details.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ExpandLabel.Text = expand ? "收起" : "展开";
        Chevron.Symbol = expand ? Wpf.Ui.Controls.SymbolRegular.ChevronUp24 : Wpf.Ui.Controls.SymbolRegular.ChevronDown24;
    }

    private async void ChangeMode(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm && Card.DataContext is FlowView view)
            await vm.Coordinator.ChangeIndependentAsync(!vm.Coordinator.State.Config.IndependentGatewayEnabled || view.Retry);
    }
    private async void DisableMode(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm) await vm.Coordinator.ChangeIndependentAsync(false);
    }
}
