using System.Windows;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Shell.Pages;

// Consecutive samples can have identical directions but each starts a fresh pulse.
internal sealed record FlowPulse(bool Send, bool Receive, DateTimeOffset At);
internal sealed record FlowSegment(string Up, string Down, FlowPulse? Pulse, bool Dimmed)
{
    public bool RatesShownBelow { get; init; }
    public string Label => RatesShownBelow ? "本机 TCP" : Up;
    public string SubLabel => RatesShownBelow ? "" : Down;
}
internal sealed record FlowMetric(string Label, string Value, Tone Tone = Tone.Default);
internal sealed record BlockedRow(string Service, string Purpose, string Target, string Time, string Count);
/// <summary>What one program sent. The count covers rows the helper no longer lists.</summary>
internal sealed record BlockedGroup(string Client, string Count, BlockedRow[] Rows);
internal sealed record BlockedView(string Total, string Summary, BlockedGroup[] Groups)
{
    internal static BlockedView Compose(LiveRouteAudit? sample, GatewayFlow? flow, bool codeSilenced)
    {
        if (sample?.GatewayBlocked is not { } total || flow == null)
            return new("—", "暂无有效采样，请复检线路与遥测。", []);
        if (total == 0)
            return new("0", sample.BlockingEnabled ? "本次网关会话还没有拦截到遥测请求。"
                : "当前只审计，不拦截。可在「设置」开启桌面上报或分析服务阻断。", []);
        if (flow.TelemetryBlocks is not { } blocks)
            return new(total.ToString(), "当前助手只提供总次数，请更新并重启管理员助手后查看明细。", []);
        var today = flow.At.ToLocalTime().Date;
        string At(DateTimeOffset at) => at.ToLocalTime().ToString(
            at.ToLocalTime().Date == today ? "HH:mm:ss" : "MM-dd HH:mm");
        BlockedRow Row(TelemetryBlock b) => new(
            b.Service switch
            {
                TelemetryTarget.DesktopIngest => "Sentry", TelemetryTarget.DeviceBridge => "设备连接", _ => b.Service.ToString()
            },
            b.Service switch
            {
                TelemetryTarget.DesktopIngest or TelemetryTarget.Sentry => "崩溃和错误上报",
                TelemetryTarget.Datadog => "运行日志和性能指标",
                TelemetryTarget.Segment => "使用行为统计",
                TelemetryTarget.Statsig => "功能开关和实验统计",
                TelemetryTarget.DeviceBridge => "登记电脑名，供手机和云端会话使用本机",
                _ => ""
            }, $"{b.Host}:{b.Port}", b.Count == 1 ? At(b.Last) : $"首次 {At(b.First)} · 最近 {At(b.Last)}", $"{b.Count} 次");
        BlockedGroup Group(string client, long count, Func<TelemetryBlock, bool> own) =>
            new(client, $"{count} 次", blocks.Where(own).Select(Row).ToArray());
        var counts = sample.GatewaySample!;
        BlockedGroup[] groups = counts.CodeBlocked is { } code
            ? [Group("Claude Desktop", total - counts.CliBlocked - code, b => !b.Cli && !b.Code),
                Group("Desktop 内 Claude Code", code, b => b.Code), Group("独立 CLI", counts.CliBlocked, b => b.Cli)]
            // This helper cannot tell the two apart.
            : [Group("Claude Desktop（含其中的 Claude Code）", total - counts.CliBlocked, b => !b.Cli), Group("独立 CLI", counts.CliBlocked, b => b.Cli)];
        var rest = total - blocks.Sum(b => b.Count);
        return new(total.ToString(), "以下请求在连接上游前已被拒绝，没有发往对应服务。网关只收到目标地址，不含上报正文。" +
            (rest > 0 ? $"另有 {rest} 次发往其他域名，未单独列出。" : "") +
            (codeSilenced ? "Claude Code 的新会话已自行关闭用量统计和错误上报，不会到达网关，次数可能为 0。" : ""), groups);
    }
}
internal sealed record TelemetryView(string Status, Tone Tone, string Source, FlowMetric[] Metrics, string Note)
{
    // Rule-based proxies don't report what they refused.
    public BlockedView? Blocked { get; init; }
    public bool HasBlocked => Blocked != null;
    /// <summary>Without a sample every number is a dash, so the panel shrinks to its heading and the note.</summary>
    public bool HasData => Metrics.Any(metric => metric.Value != "—");
    public bool ShowBlocked => HasBlocked && HasData;
    public string Heading => HasData ? Source : Note;

    internal static TelemetryView Compose(ClaudeDamnConfig config, ClaudeDamnReport? report, GatewayFlow? flow)
    {
        var gateway = config.IndependentGatewayEnabled;
        var audit = gateway
            ? LiveRouteAudit.ForGateway(config, flow?.Session == flow?.Health?.Session ? flow?.Health : null,
                flow?.At ?? DateTimeOffset.UtcNow)
            : SettingsService.CurrentTelemetryAudit(report);
        if (audit?.MatchesTelemetryMode(config) != true) audit = null;
        var sample = audit?.Collected == true ? audit : null;
        var time = gateway ? flow?.At : report?.Checks.FirstOrDefault(c => c.Id == ClaudeDamnCheckIds.LiveRoutes)?.ObservedAt;
        var source = gateway ? "独立网关" : audit?.ControllerMode switch
        {
            "rule" => "Mihomo 规则", "global" => "Mihomo 全局", _ => "Mihomo"
        };
        if (time.HasValue && sample != null) source += $" · {time.Value.ToLocalTime():HH:mm:ss}";
        var verified = sample?.MatchesTelemetrySetting(config.BlockDesktopTelemetry) == true;
        var status = !verified ? "未核验" : sample!.BlockingEnabled ? "遥测域名拦截已核验" : "仅审计";
        var tone = !verified ? audit?.MustBlock == true ? Tone.Error : Tone.Warn :
            sample!.BlockingEnabled ? Tone.Ok : Tone.Neutral;
        string Count(int? value) => value?.ToString() ?? "—";
        FlowMetric[] metrics =
        [
            new("Sentry", Count(sample?.Sentry)), new("其中桌面", Count(sample?.DesktopIngestCount)),
            new("Datadog", Count(sample?.Services?.Datadog)), new("Segment", Count(sample?.Services?.Segment)),
            new("Statsig", Count(sample?.Services?.Statsig))
        ];
        var note = !verified ? audit?.TelemetryState ?? "暂无有效采样，请复检线路与遥测。" :
            gateway ? $"{(config.BlockDesktopTelemetry ? "拦截" : "审计")}桌面上报 · {(config.BlockGatewayAnalytics ? "拦截" : "审计")}分析服务"
            : sample!.TelemetryState;
        if (sample?.GatewaySample is { Services: not null } counts)
            note += $"   |   Desktop 活跃 {counts.Active - counts.CliActive - (counts.CodeActive ?? 0)} · 拦截 {counts.Blocked - counts.CliBlocked - (counts.CodeBlocked ?? 0)}" +
                (counts.CodeBlocked is { } code ? $"   |   Desktop 内 Claude Code 活跃 {counts.CodeActive ?? 0} · 拦截 {code}" : "") +
                $"   |   独立 CLI 活跃 {counts.CliActive} · 拦截 {counts.CliBlocked}";
        else if (sample is { Services: null }) note += $" · 分析服务共 {sample.Analytics} 条，助手未提供明细";
        return new(status, tone, source, metrics, note) { Blocked = gateway ? BlockedView.Compose(sample, flow, config.DisableCliTelemetry) : null };
    }
}

internal sealed record FlowRow(string Time, string Id, string Target, string Stage, string Delay, Tone Tone, string Reason)
{
    public bool HasReason => Reason.Length > 0;
}
internal sealed record FlowView(string State, Tone Tone, string Note, string Client, string Gateway, string Address,
    string Destination, string Exit, FlowSegment Ingress, FlowSegment Egress, FlowMetric[] Metrics,
    string HistoryTitle, FlowRow[] History, string Hint, string Action, bool CanSwitch, bool Retry)
{
    public TelemetryView? Telemetry { get; init; }
    public Tone NoticeTone { get; init; }
    public bool ShowNotice => NoticeTone is Tone.Error or Tone.Warn || Independent && NoticeTone == Tone.Neutral;
    public bool Independent { get; init; }
    public string Upstream { get; init; } = "";
    public string HealthText { get; init; } = "";
    public string PathCheck { get; init; } = "";
    public string Browser { get; init; } = "";
    public Tone BrowserTone { get; init; }
    public bool ShowBrowser => Browser.Length > 0;
    public string Window { get; init; } = "";
    public Tone WindowTone { get; init; }
    public bool ShowWindow => Window.Length > 0;
    public string ClientName { get; init; } = "Claude";
    public bool AllBlocked { get; init; }
    public double? Upload { get; init; }
    public double? Download { get; init; }
    public string UploadRate => Upload is { } up ? Size(up) + "/s" : "—";
    public string DownloadRate => Download is { } down ? Size(down) + "/s" : "—";
    public double[] UploadHistory { get; init; } = [];
    public double[] DownloadHistory { get; init; } = [];

    internal static string Size(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.#} GB",
        >= 1048576 => $"{bytes / 1048576:0.#} MB",
        >= 1024 => $"{bytes / 1024:0.#} KB",
        _ => $"{bytes:0} B"
    };

    // Older helpers only report the stage. Don't infer who closed a connection.
    private static string Reason(GatewayEvent item) => !string.IsNullOrWhiteSpace(item.Reason) ? item.Reason : item.Stage switch
    {
        "传输中断" => "未记录断开原因",
        "协商失败" => "本机 SOCKS5 握手未完成",
        "上游失败" => "未能通过上游建立目标连接",
        "策略拒绝" => "请求不符合网关转发策略",
        "上游策略阻断" => "上游路由未通过核验",
        _ => ""
    };

    private static string FlowNote(GatewayFlow flow, GatewayEvent? failure, bool recent)
    {
        if (failure != null && failure.At <= flow.At)
        {
            var detail = $"{failure.At.ToLocalTime():HH:mm:ss}  #{failure.Id} {failure.Stage} · {Reason(failure)}";
            if (recent)
            {
                var remaining = flow.Active > 0 ? $"仍有 {flow.Active} 条活跃连接" : "网关在线，当前无活跃连接";
                return $"{detail}。仅影响该连接，未触发全局阻断。{remaining}。";
            }
            if (!flow.Events.Contains(failure)) return $"上次异常   ·   {detail}";
        }
        return $"每秒更新   ·   {flow.At.ToLocalTime():HH:mm:ss}   ·   网关仅转发 TCP，限制直连及 UDP";
    }

    public static FlowView Compose(ClaudeDamnConfig config, ClaudeDamnReport? report, GatewayFlow? flow,
        GatewayFlow? previous, BlockNotice? trip = null, BlockNotice? cliTrip = null,
        BrowserRouteState browser = BrowserRouteState.Off)
    {
        var independent = config.IndependentGatewayEnabled;
        var dual = config.ProtectCli;
        if (!independent) flow = null;
        if (!dual) cliTrip = null;
        else if (cliTrip == null && flow?.CliBlocked == true)
            cliTrip = new("网关已暂停 Claude CLI 转发，请检查并恢复 CLI。", null);
        var blocked = trip != null && (!dual || cliTrip != null);
        var network = report?.Network;
        var client = dual ? $"桌面 {Count(report)} · CLI {Count(report?.Cli)}"
            : report == null ? "待检测" : report.ProtectedProcesses.Count == 0 ? "未运行" : $"{report.ProtectedProcesses.Count} 个进程";
        static string Count(ClaudeDamnReport? side) => side?.ProtectedProcesses.Count.ToString() ?? "—";
        var legacy = flow is { Health: null };
        var starting = flow?.Health is { Ready: false, CheckedAt: null };
        var down = flow != null && flow.Health is not { Ready: true };
        var stale = flow?.Health is { Ready: true } liveHealth &&
            (liveHealth.Session != flow.Session || flow.Session == Guid.Empty || !liveHealth.IsFresh(flow.At));
        var same = !blocked && !down && !stale && flow != null && previous?.Health is { Ready: true } && previous.Session == flow.Session &&
            flow.Upload >= previous.Upload && flow.Download >= previous.Download && previous.At < flow.At &&
            (flow.At - previous.At).TotalSeconds <= 5;
        var sent = same ? Math.Max(0, flow!.Upload - previous!.Upload) : 0;
        var received = same ? Math.Max(0, flow!.Download - previous!.Download) : 0;
        var seconds = same ? (flow!.At - previous!.At).TotalSeconds : 1;
        // Older helpers only have the rolling eight-event history.
        var failure = flow?.LastFailure ?? flow?.Events.FirstOrDefault(e => e.IsFailure());
        var recent = !blocked && !down && !stale && flow != null && failure is { Stage: not "上游策略阻断" } &&
            failure.At <= flow.At && flow.At - failure.At < TimeSpan.FromSeconds(30);
        var idleFailure = recent && flow!.Active == 0 && sent + received == 0 && failure == flow.Events.FirstOrDefault();
        var unconfirmed = trip?.Unconfirmed == true || cliTrip?.Unconfirmed == true;
        var blockDetail = dual && blocked ? $"Desktop · {trip!.Reason}\nCLI · {cliTrip!.Reason}" : (trip ?? cliTrip)?.Reason;
        var (state, tone, note) = blocked switch
        {
            true when unconfirmed => ("阻断未确认", Tone.Error, $"{blockDetail}\n未能确认防火墙阻断，请检查管理员助手。"),
            true => ("已阻断", Tone.Error, $"{blockDetail}\n请检查并解除阻断。"),
            _ when !independent => (config.ManagedGatewayEnabled ? "系统 TUN" : "连接概览", Tone.Neutral,
                "显示最近一次检查结果。启用独立网关后可查看实时速率和连接记录。"),
            _ when flow == null => ("未连接", Tone.Warn, "未取得转发数据。请检查管理员助手和上游配置，完全退出 Claude 后重试。"),
            _ when legacy => ("助手需更新", Tone.Error, GatewayHealth.UpdateHelper),
            _ when starting => ("正在核验", Tone.Neutral, "正在验证上游出口，核验通过后开始转发。"),
            _ when down => ("等待恢复", Tone.Error, $"{flow.Health!.Detail}。网关暂停转发，自动重试当前上游。"),
            _ when stale => ("等待复核", Tone.Warn, "当前会话的出口探测已失效，请运行完整检查。"),
            _ when trip != null || cliTrip != null =>
                ((trip != null ? "Desktop " : "CLI ") + (unconfirmed ? "阻断未确认" : "已阻断"),
                 unconfirmed ? Tone.Error : Tone.Warn, blockDetail!),
            _ => (sent + received > 0 ? "传输中" : flow.Active > 0 ? "已连接" : "等待连接",
                idleFailure ? Tone.Warn : Tone.Ok, FlowNote(flow, failure, recent))
        };
        var activity = same && (sent + received > 0 || flow!.Connected > previous!.Connected);
        var pulse = activity ? new FlowPulse(sent > 0 || flow!.Connected > previous!.Connected, received > 0, flow!.At) : null;
        var dimmed = blocked || down || stale || (independent && (flow == null || flow.Active == 0 && !activity));
        var first = new FlowSegment(same ? "↑ " + Size(sent / seconds) + "/s" : independent ? "TCP" : "端点",
            same ? "↓ " + Size(received / seconds) + "/s" : "", pulse, dimmed) { RatesShownBelow = same };
        var second = new FlowSegment(independent ? "SOCKS5" : "出口探测",
            flow?.ConnectMs is { } ms ? $"{ms} ms" : "", pulse, dimmed);
        var history = flow?.Events.Select(e => new FlowRow(e.At.ToLocalTime().ToString("HH:mm:ss"), $"#{e.Id}", e.Target,
            e.Stage, e.Milliseconds is { } elapsed ? $"{elapsed} ms" : "—",
            e.Stage is "已连接" or "遥测已拦截" ? Tone.Ok : e.Stage is "已结束" or "连接上游" ? Tone.Default :
                e.Stage == "上游策略阻断" ? Tone.Error : Tone.Warn, Reason(e))).ToArray() ?? [];
        var observed = network?.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.ActiveConnections);
        var endpoints = observed?.Succeeded == true;
        bool Verified(NetworkSnapshot? evidence) => !stale && flow?.Health is { Ready: true } current &&
            evidence?.IndependentGateway is { Ready: true } health && health.Session == flow.Session &&
            current.Ip == health.Ip && current.Country == health.Country;
        string VerifyPath(ClaudeDamnReport? side, bool cli, BlockNotice? notice)
        {
            if (notice != null) return notice.Unconfirmed ? "阻断未确认" : "已阻断";
            if (!independent || flow == null || legacy || side == null) return "未核验";
            var evidence = side.Network;
            if (!Verified(evidence)) return "等待出口复核";
            if (evidence.WfpPolicyState != "active") return "WFP 未核验";
            var observation = evidence.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.ActiveConnections);
            if (observation?.Succeeded != true || evidence.TcpEndpoints == null) return "未取得进程端点";
            if (observation.IsCached || (flow.At - observation.ObservedAt).Duration() > TimeSpan.FromSeconds(45) ||
                side.Checks.Any(c => c.Id == ClaudeDamnCheckIds.ActiveConnections && c.Evidence.ContainsKey("stale")))
                return "端点过期 · 请完整检查";
            if (evidence.TcpEndpoints.Any(t => t.RemoteAddress != "127.0.0.1" || t.RemotePort != ClaudeDamnConfig.IndependentPort))
                return "发现非网关连接";
            if (dual && flow.CliPorts == null) return "缺少分端数据";
            var matched = evidence.TcpEndpoints.Any(t => flow.MatchesClient(t, cli) &&
                side.ProtectedProcesses.Any(p => p.ProcessId == t.ProcessId));
            if (dual) return matched ? "已核对" : "尚未匹配";
            return matched ? "已核对 Claude 连接" : "尚未匹配 Claude 连接";
        }
        var check = VerifyPath(report, false, trip);
        if (dual) check = $"Desktop · {check}\nCLI · {VerifyPath(report?.Cli, true, cliTrip)}";
        return new(state, tone, note, client, independent ? "claude-damn" : "WFP 出站锁",
            independent ? $"127.0.0.1:{ClaudeDamnConfig.IndependentPort}" : network?.WfpPolicyState switch
            { "active" => "已生效", "off" => "未启用", "stale" => "待刷新", _ => "未核验" },
            independent ? "上游出口" : "网络出口",
            (!independent || Verified(network)) && !string.IsNullOrWhiteSpace(network?.ExitCountry) ? network.ExitCountry + " · 已探测" : "待探测",
            first, second,
            independent ?
            [new("尝试连接", flow?.Attempts.ToString() ?? "—"), new("活跃 TCP", flow?.Active.ToString() ?? "—"),
             new("连接成功", flow?.Connected.ToString() ?? "—"), new("累计异常", flow?.Errors.ToString() ?? "—", flow?.Errors > 0 ? Tone.Warn : Tone.Default),
             new("累计上传", flow == null ? "—" : Size(flow.Upload)), new("累计下载", flow == null ? "—" : Size(flow.Download))]
            : [new("活跃 TCP", endpoints ? network?.TcpEndpoints?.Count.ToString() ?? "—" : "—"),
               new("UDP 绑定", endpoints ? network?.UdpEndpoints?.Count.ToString() ?? "—" : "—"),
               new("目标路由匹配", network?.DestinationRoutes is { Count: > 0 } routes ? $"{routes.Count(r => r.Matches)}/{routes.Count}" : "—"),
               new("最后采集", report?.ObservedAt.ToLocalTime().ToString("HH:mm:ss") ?? "—")],
            !independent ? "关于独立网关" : history.Length > 0 ? "最近连接事件" : "暂无连接记录", history,
            independent ? (flow?.Health == null ? "" : $"已恢复 {flow.Reconnects} 次。") +
                (flow?.Errors > 0 && failure == null ? "累计异常包含之前的连接事件，当前没有可用的异常明细。" : "") +
                "完整检查会核对进程和转发端口，短连接可能已结束。探测耗时不代表模型响应时间。"
                : "首次启用会识别本机 SOCKS5 上游，确认后申请管理员授权。仅转发 Claude 的代理 TCP 连接，阻断直连、UDP 和 QUIC。",
            !independent ? "启用独立网关" : flow == null ? "重启独立网关" : "停用独立网关",
            !config.ManagedGatewayEnabled, independent && flow == null)
        {
            Telemetry = TelemetryView.Compose(config, report, flow),
            Browser = independent && config.GatewayBrowserEnabled && browser != BrowserRouteState.Off
                ? BrowserRoute.Describe(browser, flow) : "",
            BrowserTone = browser == BrowserRouteState.Applied && flow is { Browser: { Listening: true, Error: "" }, Health.Ready: true }
                ? Tone.Ok : Tone.Warn,
            Window = independent ? ClaudeWindow.Describe(config, flow) : "",
            WindowTone = ClaudeWindow.Issue(config, flow) == null && flow!.Window!.Error.Length == 0
                ? flow.Window.Active > 0 ? Tone.Ok : Tone.Neutral : Tone.Warn,
            Independent = independent,
            AllBlocked = blocked,
            ClientName = dual ? "Desktop + CLI" : "Claude",
            NoticeTone = recent && tone == Tone.Ok ? Tone.Warn : tone,
            Upstream = string.IsNullOrWhiteSpace(flow?.Upstream) ? "待连接" : flow.Upstream + (flow.ExitOnly ? "\n只核验出口" : ""),
            HealthText = legacy ? "助手需更新" : starting ? "正在探测" : stale ? "等待出口复核" : flow?.Health is { Ready: true } live
                ? $"{live.Ip} · {live.Country}  /  {live.ProbeMs} ms" : down ? "暂停转发 · 自动重试" : "等待探测",
            PathCheck = check,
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
        GatewayIcon.Source = TrayHost.BrandImage;
        Port.TextChanged += (_, _) => SetupNote.Text = "";
        MixedPort.TextChanged += (_, _) => MixedPortNote.Text = "";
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
                var view = FlowView.Compose(state.Config, state.Presented, sample, _previous, state.Trip, state.CliTrip, state.BrowserRoute);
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
                _previous = view.AllBlocked ? null : sample;
            } while (await timer.WaitForNextTickAsync(poll.Token));
        }
        catch (OperationCanceledException) when (poll.IsCancellationRequested) { }
        finally { if (_poll == poll) _poll = null; }
    }

    private void ToggleDetails(object sender, RoutedEventArgs args)
    {
        var expand = Details.Visibility != Visibility.Visible;
        Details.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ExpandLabel.Text = expand ? "收起详情" : "展开详情";
        Chevron.Symbol = expand ? Wpf.Ui.Controls.SymbolRegular.ChevronUp24 : Wpf.Ui.Controls.SymbolRegular.ChevronDown24;
    }

    private void ToggleBlocked(object sender, RoutedEventArgs args)
    {
        var expand = BlockedDetails.Visibility != Visibility.Visible;
        BlockedDetails.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        BlockedLabel.Text = expand ? "收起详情" : "查看详情";
        BlockedChevron.Symbol = expand ? Wpf.Ui.Controls.SymbolRegular.ChevronUp24 : Wpf.Ui.Controls.SymbolRegular.ChevronDown24;
        System.Windows.Automation.AutomationProperties.SetName(BlockedButton, expand ? "收起遥测拦截详情" : "查看遥测拦截详情");
        if (expand) Dispatcher.InvokeAsync(() => BlockedDetails.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void ChangeMode(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm && Card.DataContext is FlowView view)
            await vm.Coordinator.ChangeIndependentAsync(!vm.Coordinator.State.Config.IndependentGatewayEnabled || view.Retry);
    }

    private async void OpenClaudeWindow(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm) await vm.Coordinator.OpenClaudeWindowAsync();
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
            OtherProxy.IsChecked = saved?.ExitOnly == true;
            SetupNote.Text = saved == null ? "首次启用会自动识别 Clash Verge 或 FlClash，其他代理请填写端口并勾选下方选项。" :
                $"已配置 {saved.Server}:{saved.Port}。更换上游前请完全退出 Claude。";
        }
        catch (Exception) { SetupNote.Text = "配置文件无法读取，请检查 gateway.json。"; }
    }

    internal void OpenCliSetup()
    {
        if (DataContext is not StatusViewModel vm) return;
        if (vm.State.Config.ManagedGatewayEnabled)
        {
            vm.Coordinator.ShowCliModeNotice();
            return;
        }
        if (!Setup.IsVisible) ToggleSetup(Configure, new RoutedEventArgs());
        CliSwitch.Focus();
        RevealCliSetup();
    }

    // Focusing the switch queues a scroll of its own. Reveal the whole form after layout.
    private void RevealCliSetup() => Dispatcher.InvokeAsync(() =>
    {
        if (Setup.IsVisible) Setup.BringIntoView();
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    private void CopyCliProxy(object sender, RoutedEventArgs args)
    {
        try
        {
            System.Windows.Clipboard.SetText(CliVariables.Text);
            SetupNote.Text = "已复制 Claude 环境变量，可填入其他工具的 Claude 设置。";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            SetupNote.Text = "剪贴板暂时不可用，可选中下方文字手动复制。";
        }
    }

    private void UpdateActions(AppState state)
    {
        var idle = !_detecting && !state.IsBusy && !state.Exiting;
        Configure.Content = Setup.IsVisible ? "收起配置" : "配置上游";
        Switch.IsEnabled = idle && !Setup.IsVisible;
        Disable.IsEnabled = Configure.IsEnabled = CheckTelemetry.IsEnabled = OpenWindow.IsEnabled = idle;
        ApplyPort.IsEnabled = Detect.IsEnabled = Port.IsEnabled = OtherProxy.IsEnabled = CliSwitch.IsEnabled = BrowserSwitch.IsEnabled = SshSwitch.IsEnabled = idle;
        VergeOptions.IsEnabled = idle;
        VergeOptions.Visibility = ProxyClientModes.Normalize(state.Config.ProxyClientMode) is ProxyClientModes.Auto or ProxyClientModes.ClashVerge
            ? Visibility.Visible : Visibility.Collapsed;
        BrowserSwitch.IsChecked = state.Config.GatewayBrowserEnabled;
        SshSwitch.IsChecked = state.Config.GatewaySshEnabled == true;
        SshNote.Text = state.SshIssue is { } sshIssue ? $"未生效：{sshIssue}" : "";
        SshNote.Visibility = state.SshIssue is null ? Visibility.Collapsed : Visibility.Visible;
        var selected = state.Config.CliScope != GatewayCliScope.Off;
        CliSwitch.IsChecked = selected;
        CliScopeTitle.Text = state.Config.CliScope switch
        {
            GatewayCliScope.T3Only => "Claude CLI 防护 · 仅 T3 Code",
            GatewayCliScope.All => "Claude CLI 防护 · 终端和 T3 Code",
            _ => "Claude CLI 防护"
        };
        OnlyT3.IsEnabled = idle && !selected;
        if (selected) OnlyT3.IsChecked = state.Config.GatewayT3Only;
        var variables = ClaudeCliLauncher.VariableText(state.Config.DisableCliTelemetry);
        if (CliVariables.Text != variables) CliVariables.Text = variables;
        CliProxy.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ToggleCli(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        var coordinator = vm.Coordinator;
        var change = coordinator.ChangeGatewayCliAsync(coordinator.State.Config.CliScope == GatewayCliScope.Off, OnlyT3.IsChecked == true);
        UpdateActions(coordinator.State);
        await change;
        UpdateActions(coordinator.State);
        if (CliProxy.IsVisible) RevealCliSetup();
    }

    private async void ToggleBrowser(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        var coordinator = vm.Coordinator;
        var change = coordinator.ChangeGatewayBrowserAsync(!coordinator.State.Config.GatewayBrowserEnabled);
        UpdateActions(coordinator.State);
        await change;
        UpdateActions(coordinator.State);
    }

    private async void ToggleSsh(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        var coordinator = vm.Coordinator;
        var change = coordinator.ChangeGatewaySshAsync(coordinator.State.Config.GatewaySshEnabled != true);
        UpdateActions(coordinator.State);
        await change;
        UpdateActions(coordinator.State);
    }

    private void SuggestMixedPort(object sender, RoutedEventArgs args)
    {
        try
        {
            MixedPort.Text = ClashVergePort.Suggest().ToString();
            MixedPortNote.Text = "此端口当前可用，尚未写入。";
        }
        catch (InvalidOperationException ex) { MixedPortNote.Text = ex.Message; }
    }

    private async void SaveMixedPort(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        var change = vm.Coordinator.SetVergePortAsync(MixedPort.Text);
        UpdateActions(vm.Coordinator.State);
        if (await change is { } port)
        {
            Port.Text = port.ToString();
            OtherProxy.IsChecked = false;
            MixedPortNote.Text = "已写入。请启动 Clash Verge，核对实际端口后再保存上游。";
            SetupNote.Text = $"已填入 {port}，网关上游尚未更改。";
        }
        UpdateActions(vm.Coordinator.State);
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
                OtherProxy.IsChecked = false;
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
        try { profile = GatewaySetup.Local(Port.Text.Trim(), OtherProxy.IsChecked == true); }
        catch (ArgumentException ex) { SetupNote.Text = ex.Message; Port.Focus(); return; }
        SetupNote.Text = "";
        var apply = vm.Coordinator.ChangeIndependentAsync(true, profile);
        UpdateActions(vm.Coordinator.State);
        if (await apply) Setup.Visibility = Visibility.Collapsed;
        UpdateActions(vm.Coordinator.State);
    }

    private async void RetestTelemetry(object sender, RoutedEventArgs args)
    {
        if (DataContext is not StatusViewModel vm) return;
        CheckTelemetry.Content = "复检中…";
        try { await vm.Coordinator.RetestAsync(ClaudeDamnCheckIds.LiveRoutes); }
        finally { CheckTelemetry.Content = "复检遥测"; }
    }

    private async void DisableMode(object sender, RoutedEventArgs args)
    {
        if (DataContext is StatusViewModel vm) await vm.Coordinator.ChangeIndependentAsync(false);
    }
}
