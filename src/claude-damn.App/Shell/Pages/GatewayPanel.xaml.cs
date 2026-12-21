using System.Windows;
using System.Windows.Media.Imaging;
using ClaudeDamn.App.Runtime;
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
    public string Upstream { get; init; } = "";
    public string HealthText { get; init; } = "";
    public string PathCheck { get; init; } = "";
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
        var legacy = flow is { Health: null };
        var starting = flow?.Health is { Ready: false, CheckedAt: null };
        var down = flow != null && flow.Health is not { Ready: true };
        var same = !blocked && !down && flow != null && previous?.Health is { Ready: true } && previous.Session == flow.Session &&
            flow.Upload >= previous.Upload && flow.Download >= previous.Download && previous.At < flow.At &&
            (flow.At - previous.At).TotalSeconds <= 5;
        var sent = same ? Math.Max(0, flow!.Upload - previous!.Upload) : 0;
        var received = same ? Math.Max(0, flow!.Download - previous!.Download) : 0;
        var seconds = same ? (flow!.At - previous!.At).TotalSeconds : 1;
        var failure = flow?.Events.FirstOrDefault()?.Stage is "协商失败" or "传输中断" or "上游失败" or "策略拒绝";
        var state = blocked ? "已阻断" : legacy ? "助手需更新" : starting ? "正在核验" : down ? "等待恢复"
            : !independent ? config.ManagedGatewayEnabled ? "系统 TUN" : "连接概览"
            : flow == null ? "未连接" : failure ? "连接异常" : sent + received > 0 ? "传输中" :
            flow.Active > 0 ? "已连接" : "等待连接";
        var tone = blocked || failure || down && !starting ? Tone.Error : starting ? Tone.Neutral
            : flow != null ? Tone.Ok : independent ? Tone.Warn : Tone.Neutral;
        var note = blocked ? "保护策略已阻断 Claude，解除阻断前请检查失败项。"
            : !independent ? "显示最近一次检查结果。启用独立网关后可查看实时速率和连接记录。"
            : flow == null ? "未取得转发数据。请检查管理员助手和上游配置，完全退出 Claude 后重试。"
            : legacy ? GatewayHealth.UpdateHelper
            : starting ? "正在验证上游出口，核验通过后开始转发。"
            : down ? flow.Health!.Detail + "。仅重试当前上游，暂不转发。"
            : $"每秒更新   ·   {flow.At.ToLocalTime():HH:mm:ss}   ·   仅转发 TCP，直连及 UDP 已阻断";
        var activity = same && (sent + received > 0 || flow!.Connected > previous!.Connected);
        var pulse = activity ? new FlowPulse(sent > 0 || flow!.Connected > previous!.Connected, received > 0, flow!.At) : null;
        var dimmed = blocked || down || (independent && (flow == null || flow.Active == 0 && !activity));
        var first = new FlowSegment(same ? "↑ " + Size(sent / seconds) + "/s" : independent ? "TCP" : "端点",
            same ? "↓ " + Size(received / seconds) + "/s" : "", pulse, dimmed);
        var second = new FlowSegment(independent ? "SOCKS5" : "出口探测",
            flow?.ConnectMs is { } ms ? $"{ms} ms" : "", pulse, dimmed);
        var history = flow?.Events.Select(e => new FlowRow(e.At.ToLocalTime().ToString("HH:mm:ss"), $"#{e.Id}", e.Target,
            e.Stage, e.Milliseconds is { } elapsed ? $"{elapsed} ms" : "—",
            e.Stage == "已连接" ? Tone.Ok : e.Stage is "已结束" or "连接上游" ? Tone.Default : Tone.Error)).ToArray() ?? [];
        var observed = network?.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.ActiveConnections);
        var endpoints = observed?.Succeeded == true;
        var verified = !independent || (flow?.Health is { Ready: true } current && network?.IndependentGateway is { Ready: true } health &&
            health.Session == flow.Session && flow.Session != Guid.Empty && current.Session == flow.Session &&
            current.Ip == health.Ip && current.Country == health.Country && current.IsFresh(flow.At));
        var check = !independent || flow == null || legacy ? "未核验" : !verified ? "等待出口复核" : network?.WfpPolicyState != "active" ? "WFP 未核验"
            : !endpoints || network.TcpEndpoints == null ? "未取得进程端点"
            : observed!.IsCached || (flow.At - observed.ObservedAt).Duration() > TimeSpan.FromSeconds(45) ||
                report!.Checks.Any(c => c.Id == ClaudeDamnCheckIds.ActiveConnections && c.Evidence.ContainsKey("stale"))
                ? "端点过期 · 请自检"
            : network.TcpEndpoints.Any(t => t.RemoteAddress != "127.0.0.1" || t.RemotePort != ClaudeDamnConfig.IndependentPort)
                ? "发现非网关连接"
            : network.TcpEndpoints.Any(t => t.LocalAddress == "127.0.0.1" && flow.ClientPorts?.Contains(t.LocalPort) == true &&
                report!.ProtectedProcesses.Any(p => p.ProcessId == t.ProcessId)) ? "已核对 Claude 连接"
            : "尚未匹配 Claude 连接";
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
            independent ? (flow?.Health == null ? "" : $"已恢复 {flow.Reconnects} 次。") + "网关自检核对进程和转发端口，短连接可能已结束。探测耗时不代表模型响应时间。"
                : "首次启用会识别本机 SOCKS5 上游，确认后申请管理员授权。仅转发 Claude 的代理 TCP 连接，阻断直连、UDP 和 QUIC。",
            !independent ? "启用独立网关" : flow == null ? "重启独立网关" : "停用独立网关",
            !config.ManagedGatewayEnabled, independent && flow == null)
        {
            Independent = independent,
            Upstream = string.IsNullOrWhiteSpace(flow?.Upstream) ? "待连接" : flow.Upstream,
            HealthText = legacy ? "助手需更新" : starting ? "正在探测" : flow?.Health is { Ready: true } live
                ? $"{live.Ip} · {live.Country}  /  {live.ProbeMs} ms" : down ? "暂停转发 · 自动重试" : "等待探测",
            PathCheck = blocked ? "已阻断 · 需手动解除" : check,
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
    private bool _detecting;
    public GatewayPanel()
    {
        InitializeComponent();
        var brandPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "claude-damn-icon.png");
        if (System.IO.File.Exists(brandPath))
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(brandPath, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.EndInit();
            image.Freeze();
            GatewayIcon.Source = image;
        }
        Port.TextChanged += (_, _) => SetupNote.Text = "";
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
                if (!view.CanSwitch) Setup.Visibility = Visibility.Collapsed;
                UpdateActions(state);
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

    private void ToggleSetup(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        Setup.Visibility = Setup.IsVisible ? Visibility.Collapsed : Visibility.Visible;
        UpdateActions(vm.Coordinator.State);
        if (!Setup.IsVisible) return;
        Port.Clear();
        try
        {
            var saved = vm.Coordinator.Gateway.Read();
            Port.Text = saved?.Server == "127.0.0.1" ? saved.Port.ToString() : "";
            SetupNote.Text = saved == null ? "首次启用会自动识别 Clash Verge 或 FlClash。" :
                $"已配置 {saved.Server}:{saved.Port}。更换上游前请完全退出 Claude。";
        }
        catch (Exception) { SetupNote.Text = "配置文件无法读取，请检查 gateway.json。"; }
    }

    private void UpdateActions(AppState state)
    {
        var idle = !_detecting && !state.IsBusy && !state.Exiting;
        Configure.Content = Setup.IsVisible ? "收起配置" : "配置上游";
        Switch.IsEnabled = idle && !Setup.IsVisible;
        Disable.IsEnabled = Configure.IsEnabled = CheckGateway.IsEnabled = idle;
        ApplyPort.IsEnabled = Detect.IsEnabled = Port.IsEnabled = idle;
    }

    private async void DetectPort(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        _detecting = true;
        UpdateActions(vm.Coordinator.State);
        SetupNote.Text = "正在识别代理端口并验证 SOCKS5 握手…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var config = vm.Coordinator.State.Config;
            var profile = await vm.Coordinator.Gateway.DetectAsync(config, timeout.Token);
            if (profile == null) SetupNote.Text = "未找到可用的 SOCKS5 端口，请检查代理或手动填写。";
            else
            {
                Port.Text = profile.Port.ToString();
                SetupNote.Text = $"127.0.0.1:{profile.Port} · SOCKS5 握手通过，尚未保存。";
            }
        }
        catch (Exception) { SetupNote.Text = "识别失败，请手动填写本机 SOCKS5 端口。"; }
        finally { _detecting = false; UpdateActions(vm.Coordinator.State); }
    }

    private async void ApplyUpstream(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        GatewayUpstream profile;
        try { profile = GatewaySetup.Local(Port.Text.Trim()); }
        catch (ArgumentException ex) { SetupNote.Text = ex.Message; Port.Focus(); return; }
        SetupNote.Text = "";
        var apply = vm.Coordinator.ChangeIndependentAsync(true, profile);
        UpdateActions(vm.Coordinator.State);
        if (await apply) Setup.Visibility = Visibility.Collapsed;
        UpdateActions(vm.Coordinator.State);
    }

    private async void SelfCheck(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        var coordinator = vm.Coordinator;
        if (!coordinator.State.Config.IndependentGatewayEnabled) return;
        CheckGateway.Content = "自检中…";
        try
        {
            var check = coordinator.FullCheckAsync();
            UpdateActions(coordinator.State);
            await check;
        }
        finally
        {
            CheckGateway.Content = "网关自检";
            UpdateActions(coordinator.State);
        }
    }

    private async void DisableMode(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm) await vm.Coordinator.ChangeIndependentAsync(false);
    }
}
