using ClaudeDamn.App.Runtime;
using System.IO;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>
/// Dev tool, not part of the test run: `dotnet run --project tests -- --render-shell &lt;folder&gt;`.
/// Opens the new UI offscreen on fake helper and checks (nothing on the machine is touched) and saves one PNG per scenario.
/// </summary>
internal static class ShellRender
{
    internal static int Run(string outputFolder, bool promptsOnly = false, bool telemetryOnly = false)
    {
        Directory.CreateDirectory(outputFolder);
        var errors = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                // A plain Application: ClaudeDamn.App.App.OnStartup would open the real UI with real protection.
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ClaudeDamn.App.App.LoadUiResources(app.Resources, dark: true);
                Console.WriteLine("[render] resources ready");
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        if (promptsOnly)
                        {
                            VerifyPrompts(outputFolder, app);
                            return;
                        }
                        var clean = new IpReputationRecord(DateTimeOffset.UtcNow, 12, IsProxy: false, IsVpn: false,
                            IsTor: false, IsHosting: false, BlacklistCount: 0,
                            Sources: [new("IPQuery", 12, false, false, false, false),
                                new("ProxyCheck", 6, false, false, false, false, "AS64500", "Business", false),
                                new("IPLocate", null, false, false, false, false, "64500", "isp", false)]);
                        var healthy = await FullReportAsync(new ExtendedFakeProbe { IpReputation = clean }, withClaude: false);
                        var gatewayConfig = ClaudeDamnConfig.CreateDefault() with
                        {
                            IndependentGatewayEnabled = true, WfpStrictEnabled = true, ExpectedExitCountry = "US"
                        };
                        var gatewayReport = await GatewayReportAsync(gatewayConfig, clean with { BlacklistCount = null });
                        void ShowFlow(ShellWindow window) => ArrangeFlow(window, false);
                        void ArrangeFlow(ShellWindow window, bool dual, string? blockedGroup = null)
                        {
                            var panel = Descendants<GatewayPanel>(window).Single();
                            if (panel.GatewayIcon.Source is not BitmapSource { PixelWidth: >= 128 } || window.BrandIcon.Source != panel.GatewayIcon.Source)
                                throw new InvalidOperationException("流量路径中间应显示橙发人物盾牌图标");
                            // The shared fake report and its flow represent one sample, even on slow renderers.
                            var now = gatewayReport.Network.IndependentGateway!.CheckedAt!.Value;
                            var flow = new GatewayFlow(Guid.NewGuid(), now, 19, 8, 19, 1, 102401, 850006, 82,
                                [new(now, 19, "已连接", "域名 · TCP 443", 82), new(now, 19, "连接上游", "域名 · TCP 443", null),
                                 new(now.AddSeconds(-17), 13, "传输中断", "域名 · TCP 443", null, "上游端连接被重置")]);
                            var report = gatewayReport;
                            var health = report.Network.IndependentGateway!;
                            flow = flow with { Session = health.Session, Upstream = "127.0.0.1:7897", Health = health, ClientPorts = [50128] };
                            var state = window.Coordinator.State;
                            state.Config = gatewayConfig with { GatewayCliEnabled = dual };
                            if (dual)
                            {
                                var cli = report with
                                {
                                    Network = report.Network with { TcpEndpoints = [report.Network.TcpEndpoints![0] with
                                        { ProcessId = 14, LocalPort = 50131 }] },
                                    ProtectedProcesses = [new(14, 0, "claude", "claude.exe", "sid")],
                                    Checks = report.Checks.Where(ClaudeDamnReport.IsCliOwn).Select(c => c with
                                    {
                                        Title = c.Id == ClaudeDamnCheckIds.ClaudeProcess ? "Claude CLI 进程" : "Claude CLI 连接"
                                    }).ToArray()
                                };
                                report = report with { Cli = cli };
                                flow = flow with { ClientPorts = [50128, 50131], CliPorts = [50131] };
                                if (blockedGroup == "CLI") state.CliTrip = new("发现未通过独立网关的 TCP 连接。核对 T3 Code 代理设置后再恢复。", now);
                                if (blockedGroup == "Desktop") state.Trip = new("发现未通过独立网关的 TCP 连接。请关闭占用本机端口的程序后复检。", now);
                                if (blockedGroup != null) state.Badge = new(blockedGroup + " 已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
                            }
                            state.Presented = report;
                            state.Monitor = new(report, state.Config);
                            state.RenderRevision++;
                            if (state.Monitor.IpQuality is not { QualityScore: 71.4, Blacklist: "未提供" })
                                throw new InvalidOperationException("独立网关首页应显示有效的四项已核实得分和缺失项");
                            window.UpdateLayout();
                            if (Descendants<StatusPage>(window).Single().ProtectionBar.IsVisible)
                                throw new InvalidOperationException("网关模式首页不应显示由网关管理的防护开关");
                            panel.ShowSample(FlowView.Compose(state.Config, report, flow,
                                flow with { At = now.AddSeconds(-1), Upload = 60000, Download = 280000 }, state.Trip, state.CliTrip) with
                            {
                                UploadHistory = [3000, 5200, 12200, 6700, 9200, 30500, 15000, 9400, 15000, 5100, 6000, 12500, 9800, 33100, 45000, 25200, 26000, 42401],
                                DownloadHistory = [40000, 230000, 90000, 85000, 30000, 168000, 402000, 348000, 195000, 290000, 475000, 340000, 235000, 250000, 397000, 223000, 470000, 570006]
                            });
                        }

                        void ToggleTheme(ShellWindow window)
                        {
                            var brush = (SolidColorBrush)window.FindResource("ShellCardBrush");
                            var before = brush.Color;
                            var tint = (SolidColorBrush)Tint.At(brush, 0.5);
                            window.AppearanceButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            if (brush.Color == before) throw new InvalidOperationException("缓存页面未切换主题");
                            if (tint.Color.R != brush.Color.R || tint.Color.B != brush.Color.B || tint.Color.A is 0 or 255)
                                throw new InvalidOperationException("半透明画刷应跟随主题颜色");
                        }

                        if (Environment.GetCommandLineArgs().Contains("--scroll"))
                        {
                            await RenderAsync(Path.Combine(outputFolder, "scroll.png"), (_, _, _) => Task.FromResult(healthy), false, ShowFlow,
                                verify: window => ScrollProbe.RunAsync(window, () => ShowFlow(window)));
                            return;
                        }

                        if (telemetryOnly)
                        {
                            foreach (var theme in new[] { "dark", "light" })
                            {
                                ClaudeDamnLogger? log = null;
                                await RenderAsync(Path.Combine(outputFolder, $"t3-only-{theme}.png"), (_, _, _) => Task.FromResult(healthy), false,
                                    window =>
                                    {
                                        if (theme == "light")
                                        {
                                            ToggleTheme(window);
                                            window.Width = window.MinWidth;
                                            window.Height = window.MinHeight;
                                        }
                                    },
                                    prepare: services => services.ConfigStore.Save(services.ConfigStore.Load() with
                                    {
                                        GatewayT3Only = true, DisableCliTelemetry = true
                                    }), verify: async window =>
                                    {
                                        await VerifyGatewaySetupAsync(window);
                                        var panel = Descendants<GatewayPanel>(window).Single();
                                        if (!panel.OnlyT3.IsVisible || panel.OnlyT3.IsEnabled || panel.OnlyT3.IsChecked != true ||
                                            !panel.CliVariables.Text.Contains("DISABLE_ERROR_REPORTING=1"))
                                            throw new InvalidOperationException("T3 专用程序的防护范围或遥测变量显示错误");
                                    });
                                await RenderAsync(Path.Combine(outputFolder, $"telemetry-{theme}.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                                {
                                    if (theme == "light")
                                    {
                                        window.Width = window.MinWidth;
                                        window.Height = window.MinHeight;
                                    }
                                    var panel = Descendants<GatewayPanel>(window).Single();
                                    panel.CheckTelemetry.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                }, prepare: services => log = services.Logger, verify: async window =>
                                {
                                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                    if (log?.ReadSanitizedTail().Any(line => line.Contains("action=retest-live-routes ")) != true)
                                        throw new InvalidOperationException("复检遥测按钮未执行线路与遥测检查");
                                    ArrangeFlow(window, true);
                                    var panel = Descendants<GatewayPanel>(window).Single();
                                    var health = gatewayReport.Network.IndependentGateway! with
                                    {
                                        Telemetry = new(true, 1, 0, 3, 12)
                                        {
                                            Services = new(2, 1, 0), BlockAnalytics = false, CliActive = 1, CliBlocked = 4
                                        }
                                    };
                                    var at = health.CheckedAt!.Value;
                                    var sample = new GatewayFlow(health.Session, at, 24, 4, 12, 0, 0, 0, 19, [], Health: health)
                                    {
                                        TelemetryBlocks = [new(TelemetryTarget.DesktopIngest, "o1158394.ingest.us.sentry.io", 443, false, 7, at.AddMinutes(-42), at.AddSeconds(-8)),
                                            new(TelemetryTarget.Datadog, "http-intake.logs.us5.datadoghq.com", 443, true, 4, at.AddMinutes(-9), at.AddMinutes(-3)),
                                            new(TelemetryTarget.Statsig, "api.statsig.com", 443, false, 1, at.AddMinutes(-40), at.AddMinutes(-40))]
                                    };
                                    panel.ShowSample(FlowView.Compose(gatewayConfig with { BlockDesktopTelemetry = true, GatewayCliEnabled = true },
                                        window.Coordinator.State.Presented, sample, null));
                                    panel.UpdateLayout();
                                    if (panel.TelemetryPanel.DataContext is not TelemetryView { Status: "遥测拦截已核验", Metrics.Length: 5, Blocked.Total: "12" } ||
                                        !panel.CheckTelemetry.IsEnabled) throw new InvalidOperationException("遥测面板未接通");
                                    if (!panel.BlockedButton.IsVisible || panel.BlockedDetails.IsVisible)
                                        throw new InvalidOperationException("拦截详情应默认收起，并可点击打开");
                                    panel.BlockedButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                    // The next sample must not close what the user opened.
                                    panel.ShowSample((FlowView)panel.Card.DataContext with { Note = "" });
                                    panel.UpdateLayout();
                                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                    if (!panel.BlockedDetails.IsVisible || panel.BlockedLabel.Text != "收起详情" ||
                                        !Descendants<System.Windows.Controls.TextBlock>(panel.BlockedDetails).Any(t => t.Text == "o1158394.ingest.us.sentry.io:443"))
                                        throw new InvalidOperationException("点击拦截次数后应显示被拦截的域名");
                                });
                                await RenderAsync(Path.Combine(outputFolder, $"telemetry-settings-{theme}.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                                {
                                    if (theme == "light")
                                    {
                                        window.Width = window.MinWidth;
                                        window.Height = window.MinHeight;
                                    }
                                    window.Navigate("Settings");
                                    window.UpdateLayout();
                                    var section = Descendants<SettingsPage>(window).Single().TelemetrySettings;
                                    var switches = Descendants<Wpf.Ui.Controls.ToggleSwitch>(section).ToArray();
                                    var click = typeof(ToggleButton).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
                                        System.Reflection.BindingFlags.NonPublic)!;
                                    foreach (var toggle in switches) click.Invoke(toggle, null);
                                    if (switches.Length != 1 || !window.Settings.Form.BlockTelemetry || !window.Settings.IsDirty)
                                        throw new InvalidOperationException("遥测设置应只有一个开关，切换后等待保存");
                                    section.UpdateLayout();
                                    section.BringIntoView();
                                });
                            }
                            return;
                        }
                        await RenderAsync(Path.Combine(outputFolder, "gateway-active.png"), (_, _, _) => Task.FromResult(healthy), false, ShowFlow);
                        var withSources = await GatewayReportAsync(gatewayConfig, clean with
                            { Drop = new(false, clean.CheckedAt, "模拟数据") });
                        await RenderAsync(Path.Combine(outputFolder, "ip-sources.png"), (_, _, _) => Task.FromResult(healthy), false,
                            window =>
                            {
                                window.Width = window.MinWidth;
                                window.Height = window.MinHeight;
                                ShowFlow(window);
                                var page = Descendants<StatusPage>(window).Single();
                                var state = window.Coordinator.State;
                                state.Presented = withSources;
                                state.Monitor = new(withSources, state.Config);
                                state.RenderRevision++;
                                page.SourceButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                window.UpdateLayout();
                                if (!page.SourcePanel.IsVisible || !page.RefreshIp.IsEnabled ||
                                    !Descendants<System.Windows.Controls.TextBlock>(page.SourcePanel).Any(t =>
                                        t.Text.Contains("AS64500") && t.Text.Contains("IPLocate") && t.Text.Contains("住宅属性") &&
                                        t.Text.Contains("Spamhaus DROP")))
                                    throw new InvalidOperationException("首页应直接展开来源字段并允许实时刷新");
                                if (!Descendants<System.Windows.Controls.TextBlock>(page.QualityCard).Any(t => t.IsVisible &&
                                    new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text
                                        .StartsWith("住宅属性未确认，最高 80 分（分项合计 86.4）", StringComparison.Ordinal)))
                                    throw new InvalidOperationException("分数被封顶时，卡片应直接显示原因和分项合计");
                            });
                        foreach (var side in new string?[] { null, "Desktop", "CLI" })
                        {
                            await RenderAsync(Path.Combine(outputFolder, $"dual-{side?.ToLowerInvariant() ?? "active"}.png"),
                                (_, _, _) => Task.FromResult(healthy), false, window =>
                                {
                                    if (side != null) ToggleTheme(window);
                                    if (side == "CLI") { window.Width = window.MinWidth; window.Height = window.MinHeight; }
                                    ArrangeFlow(window, true, side);
                                }, verify: async window =>
                                {
                                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                    var page = Descendants<StatusPage>(window).Single();
                                    var desktopAction = side == "Desktop" ? "检查并解除阻断" : "安全启动";
                                    var cliAction = side == "CLI" ? "检查并恢复 CLI" : "启动 T3 Code";
                                    var titleRow = (FrameworkElement)page.CliSetup.Parent;
                                    var right = page.CliSetup.TranslatePoint(new Point(page.CliSetup.ActualWidth, 0), titleRow).X;
                                    var action = page.CliAction;
                                    var desired = action.DesiredSize.Width - action.Margin.Left - action.Margin.Right;
                                    if (page.CliSetup.ActualWidth < 24 || right > titleRow.ActualWidth + 1 ||
                                        action.ActualWidth < desired - 1)
                                        throw new InvalidOperationException($"CLI 设置和启动按钮应完整可见，齿轮右边缘 {right}/{titleRow.ActualWidth}，按钮宽度 {action.ActualWidth}/{desired}");
                                    if (!page.DesktopAction.IsEnabled || !page.CliAction.IsEnabled ||
                                        !Equals(page.DesktopAction.Content, desktopAction) || !Equals(page.CliAction.Content, cliAction) ||
                                        System.Windows.Automation.AutomationProperties.GetName(page.DesktopAction) != "Claude Desktop · " + desktopAction ||
                                        System.Windows.Automation.AutomationProperties.GetName(page.CliAction) != "T3 Code · " + cliAction)
                                        throw new InvalidOperationException($"阻断 {side} 时两端的入口名称或可用性错误");
                                });
                        }
                        await RenderAsync(Path.Combine(outputFolder, "checks-cli.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                        {
                            ArrangeFlow(window, true);
                            window.Navigate("Checks");
                            window.Checks.Select(ClaudeDamnCheckIds.CliConnections);
                            if (window.Checks.SelectedItem?.Id != ClaudeDamnCheckIds.CliConnections ||
                                window.Checks.Detail?.Title != "Claude CLI 连接")
                                throw new InvalidOperationException("CLI 连接应有独立的检查详情");
                        });
                        await RenderAsync(Path.Combine(outputFolder, "update-progress.png"), (_, _, _) => Task.FromResult(healthy), false,
                            window =>
                            {
                                window.Width = window.MinWidth;
                                window.Height = window.MinHeight;
                                window.Coordinator.State.UpdateInstalling = true;
                                window.Coordinator.State.DownloadLabel = "下载 87%";
                            }, verify: async window =>
                            {
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                var cancel = Descendants<ButtonBase>(window).Single(b =>
                                    System.Windows.Automation.AutomationProperties.GetName(b) == "取消下载更新包");
                                if (!cancel.IsVisible || !cancel.IsEnabled ||
                                    !Descendants<System.Windows.Controls.TextBlock>(window).Any(t => t.IsVisible && t.Text == "下载 87%"))
                                    throw new InvalidOperationException("侧栏应显示下载百分比和取消按钮");
                            });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-score-min.png"), (_, _, _) => Task.FromResult(healthy), false,
                            window =>
                            {
                                window.Width = window.MinWidth;
                                window.Height = window.MinHeight;
                                ShowFlow(window);
                            }, verify: async window =>
                            {
                                var ring = await VerifyScoreLayoutAsync(window);
                                if (ring.Score != 71.4) throw new InvalidOperationException("独立网关首页评分环未绑定四项已核实得分");
                            });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-setup.png"), (_, _, _) => Task.FromResult(healthy),
                            false, prepare: services => services.ConfigStore.Save(services.ConfigStore.Load() with { GatewayCliEnabled = true }),
                            verify: VerifyGatewaySetupAsync);
                        var selfChecks = 0;
                        var session = Guid.NewGuid();
                        var outage = new GatewayHealth(false, "上游建连或 SOCKS5 握手失败", Session: session, CheckedAt: DateTimeOffset.UtcNow);
                        var offlineReport = healthy with
                        {
                            Network = healthy.Network with { ExitIp = "", ExitCountry = "", AsnOrg = "", AsnType = "",
                                WfpPolicyState = "active", IndependentGateway = outage, ProxyPathSkipped = true, IpReputation = null },
                            Checks = [new(ClaudeDamnCheckIds.DefaultRoute, "Claude 独立网关", CheckStatus.Fail, true,
                                outage.Detail, new Dictionary<string, string>()),
                                new(ClaudeDamnCheckIds.WfpPolicy, "WFP 出站锁", CheckStatus.Ok, true,
                                    "仅放行独立网关端口", new Dictionary<string, string>())]
                        };
                        await RenderAsync(Path.Combine(outputFolder, "gateway-retry.png"), (config, full, _) =>
                        {
                            if (config.IndependentGatewayEnabled && full) selfChecks++;
                            return Task.FromResult(config.IndependentGatewayEnabled ? offlineReport : healthy);
                        }, false, verify: async window =>
                        {
                            ShowFlow(window);
                            var panel = Descendants<GatewayPanel>(window).Single();
                            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                            var fullCheck = Descendants<System.Windows.Controls.Button>(window).Single(b => b.IsVisible &&
                                ReferenceEquals(b.Command, ((StatusViewModel)panel.DataContext).FullCheckCommand));
                            if (!fullCheck.IsEnabled) throw new InvalidOperationException("首页完整检查入口不可用");
                            fullCheck.Command.Execute(null);
                            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                            var state = window.Coordinator.State;
                            if (selfChecks != 1 || state.Badge?.Label == "正常" || state.Presented?.Network.IndependentGateway != outage)
                                throw new InvalidOperationException("完整检查按钮必须发起一次完整检查，并更新首页状态");
                            panel.ShowSample(FlowView.Compose(state.Config, state.Presented, new GatewayFlow(session, DateTimeOffset.UtcNow,
                                19, 0, 18, 1, 102401, 850006, null, [], "127.0.0.1:7897", outage), null));
                            Console.WriteLine("[render] gateway full check verified");
                        });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-light.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                        {
                            ToggleTheme(window);
                            ShowFlow(window);
                        });
                        await RenderAsync(Path.Combine(outputFolder, "settings-light.png"), (_, _, _) => Task.FromResult(healthy), false,
                            window => window.Navigate("Settings"));
                        await RenderAsync(Path.Combine(outputFolder, "gateway-tools.png"), (_, _, _) => Task.FromResult(gatewayReport), false,
                            window => window.Navigate("Tools"), services => services.ConfigStore.Save(gatewayConfig), window =>
                            {
                                if (Descendants<System.Windows.Controls.TextBlock>(window).Any(t => t.IsVisible && t.Text is "一键修复环境" or "启用 / 刷新 WFP 锁" or "修复 Clash 置顶规则"))
                                    throw new InvalidOperationException("网关模式不应列出无法使用的工具");
                                return Task.CompletedTask;
                            });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-settings.png"), (_, _, _) => Task.FromResult(gatewayReport), false,
                            window =>
                            {
                                window.Navigate("Settings");
                                window.UpdateLayout();
                            }, services => services.ConfigStore.Save(gatewayConfig), async window =>
                            {
                                var section = Descendants<System.Windows.Controls.Expander>(window).First();
                                section.IsExpanded = true;
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                if (Descendants<System.Windows.Controls.TextBlock>(section).Any(t => t.IsVisible && t.Text is "VPN 网卡关键词" or "Clash 置顶代理组" or "WebRTC 规则策略"))
                                    throw new InvalidOperationException("网关模式不应显示只用于 Clash 规则和 TUN 的设置");
                                Descendants<SettingsPage>(window).Single().TelemetrySettings.BringIntoView();
                            });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-min.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                        {
                            ToggleTheme(window);
                            window.Width = window.MinWidth;
                            window.Height = window.MinHeight;
                            ShowFlow(window);
                            var panel = Descendants<GatewayPanel>(window).Single();
                            window.UpdateLayout();
                            if (panel.Details.Visibility != Visibility.Collapsed || !panel.FlowNotice.IsVisible ||
                                !panel.FlowNotice.Text.Contains("#13 传输中断") || !panel.FlowNotice.Text.Contains("上游端连接被重置") ||
                                !panel.FlowNotice.Text.Contains("未触发全局阻断") || panel.Card.DataContext is not FlowView { State: "传输中" })
                                throw new InvalidOperationException("网关统计默认折叠时，流量卡应同时展示传输状态、单条异常原因和阻断状态");
                            panel.ExpandButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            window.UpdateLayout();
                            if (!panel.Details.IsVisible || !Descendants<System.Windows.Controls.TextBlock>(panel.Details)
                                .Any(t => t.IsVisible && t.Text == "上游端连接被重置"))
                                throw new InvalidOperationException("网关详情展开后应保留对应事件的具体原因");
                            panel.Details.BringIntoView();
                            Console.WriteLine("[render] connection notice and event details verified");
                        });
                        await RenderAsync(Path.Combine(outputFolder, "status-ok.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                var state = window.Coordinator.State;
                                var risks = new[] { 42, 54, 36, 28, 60, 48, 16, 12 };
                                for (var i = 0; i < risks.Length; i++)
                                {
                                    var record = clean with { CheckedAt = clean.CheckedAt.AddMinutes(i + 1 - risks.Length), Score = risks[i], IsHosting = i < 3 };
                                    state.RecordIpQualityScore(new ClaudeDamn.App.MonitorSnapshot(healthy with
                                    {
                                        Network = healthy.Network with { IpReputation = record }
                                    }, state.Config));
                                }
                                state.RenderRevision++;
                            }, verify: VerifyProtectionSwitchAsync);
                        var partial = await FullReportAsync(new ExtendedFakeProbe
                        {
                            IpReputation = clean with { Score = 17, BlacklistCount = null }
                        }, withClaude: false);
                        await RenderAsync(Path.Combine(outputFolder, "status-score-partial.png"), (_, _, _) => Task.FromResult(partial), activity: false);
                        var flagged = await FullReportAsync(new ExtendedFakeProbe
                        {
                            IpReputation = clean with { Score = 72, IsVpn = true, IsHosting = true,
                                Sources = [new("IPQuery", 72, false, true, false, true),
                                    new("ProxyCheck", 6, false, false, false, false, "AS64500", "Business", false),
                                    new("IPLocate", null, false, false, false, false)] }
                        }, withClaude: false);
                        await RenderAsync(Path.Combine(outputFolder, "status-score-min.png"), (_, _, _) => Task.FromResult(flagged),
                            activity: false, window => { window.Width = window.MinWidth; window.Height = window.MinHeight; },
                            verify: VerifyRingAsync);
                        await RenderAsync(Path.Combine(outputFolder, "checks-ip.png"), (_, _, _) => Task.FromResult(flagged), activity: false,
                            window =>
                            {
                                window.Navigate("Checks");
                                window.Checks.Select(ClaudeDamnCheckIds.IpRepScore);
                            });
                        await RenderAsync(Path.Combine(outputFolder, "checks-ok.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window => window.Navigate("Checks"), verify: VerifyCheckScrollAsync);

                        var blockedProbe = new ExtendedFakeProbe { ExitCountry = "HK", ExitIp = "198.51.100.7" };
                        var blocked = await FullReportAsync(blockedProbe, withClaude: true);
                        await RenderAsync(Path.Combine(outputFolder, "status-blocked.png"), (_, _, _) => Task.FromResult(blocked), activity: true);

                        var risky = blocked with { ProtectedProcesses = Array.Empty<ProcessInfo>() };
                        await RenderAsync(Path.Combine(outputFolder, "status-risk.png"), (_, _, _) => Task.FromResult(risky), activity: false);
                        await RenderAsync(Path.Combine(outputFolder, "checks-risk.png"), (_, _, _) => Task.FromResult(risky), activity: false,
                            window => window.Navigate("Checks"));
                        await RenderAsync(Path.Combine(outputFolder, "checks-live.png"), (_, _, _) => Task.FromResult(risky), activity: false,
                            window =>
                            {
                                window.Navigate("Checks");
                                window.Checks.IsLiveTab = true;
                            });
                        await RenderAsync(Path.Combine(outputFolder, "status-update.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window => window.Coordinator.State.AvailableUpdate = new ClaudeDamnUpdate("1.1.0", "pkg.zip",
                                new Uri("https://example.invalid/p"), new Uri("https://example.invalid/c"), new Uri("https://example.invalid/r")));
                        await RenderAsync(Path.Combine(outputFolder, "accounts.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                window.Navigate("Accounts");
                                window.Accounts.SelectSnapshotSlotCommand.Execute("B");
                            },
                            SeedAccounts);
                        await RenderAsync(Path.Combine(outputFolder, "tools.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window => window.Navigate("Tools"));
                        await RenderAsync(Path.Combine(outputFolder, "tools-output.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                window.Navigate("Tools");
                                window.Tools.OutputTitle = "Clash 规则状态";
                                window.Tools.OutputTime = "21:30:12";
                                window.Tools.Output = string.Join(Environment.NewLine,
                                    "# Clash 路由规则审计 2026-12-20 21:30:12", "运行模式：rule", "审计结果：通过", "WebRTC 策略：代理转发 STUN UDP (proxy)",
                                    "详情：Claude 域名均命中置顶规则", "控制接口：http://127.0.0.1:9097（来源：clash-verge.yaml）", "", "前 18 条内核规则：",
                                    "  DOMAIN-SUFFIX,claude.ai,Proxies", "  DOMAIN-SUFFIX,anthropic.com,Proxies", "  DOMAIN-SUFFIX,claude.com,Proxies",
                                    "  DST-PORT,3478,Proxies", "  DST-PORT,19302,Proxies", "  MATCH,DIRECT");
                            });
                        await RenderAsync(Path.Combine(outputFolder, "settings.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window => window.Navigate("Settings"));
                        await RenderAsync(Path.Combine(outputFolder, "settings-dirty.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                window.Navigate("Settings");
                                window.Settings.SelectPresetCommand.Execute(window.Settings.Presets.First(preset => preset.Key == "strict"));
                                window.Settings.Form.ExpectedCountry = "JP";
                            });
                        await RenderAsync(Path.Combine(outputFolder, "settings-ip.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                window.Navigate("Settings");
                                window.Dispatcher.BeginInvoke(() =>
                                {
                                    var section = Descendants<System.Windows.Controls.Expander>(window).ElementAt(2);
                                    section.IsExpanded = true;
                                    section.UpdateLayout();
                                    section.BringIntoView();
                                }, DispatcherPriority.Loaded);
                            });
                        await RenderAsync(Path.Combine(outputFolder, "settings-advanced.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window =>
                            {
                                window.Navigate("Settings");
                                window.Dispatcher.BeginInvoke(() =>
                                {
                                    var expanders = Descendants<System.Windows.Controls.Expander>(window).ToArray();
                                    expanders[0].IsExpanded = true;
                                    expanders[^2].IsExpanded = true;
                                    window.Dispatcher.BeginInvoke(() =>
                                    {
                                        foreach (var scroller in Descendants<System.Windows.Controls.ScrollViewer>(window).Where(item => item.Name == "Scroller"))
                                            scroller.ScrollToVerticalOffset(scroller.ScrollableHeight - 40);
                                    }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                                }, System.Windows.Threading.DispatcherPriority.Loaded);
                            });
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception.ToString());
                    }
                    finally
                    {
                        app.Shutdown();
                    }
                });
                Console.WriteLine("[render] app.Run");
                var code = app.Run();
                Console.WriteLine($"[render] app.Run returned {code}");
            }
            catch (Exception exception)
            {
                errors.Add(exception.ToString());
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(180))) errors.Add("渲染超时");
        foreach (var error in errors) Console.Error.WriteLine(error);
        Console.WriteLine(errors.Count == 0 ? $"Rendered to {outputFolder}" : "Render failed");
        return errors.Count == 0 ? 0 : 1;
    }

    private static void VerifyPrompts(string outputFolder, Application app)
    {
        var palette = (ShellPalette)app.Resources["ShellPalette"];
        var tls = ProtectionCoordinator.UpdateNetworkMessage(new System.Net.Http.HttpRequestException(
            System.Net.Http.HttpRequestError.SecureConnectionError, "SSL failure"))!;
        foreach (var (name, title, body, warning, action) in new[]
        {
            ("retry", "更新下载失败", tls + "\n当前版本未更改。", true, "重新下载"),
            ("confirm", "更新到 v1.0.18", ProtectionCoordinator.UpdateConfirmation, false, "下载并安装"),
            ("alert", "暂不可更新", "当前正在执行其他操作，请完成后再检查或安装更新。", false, (string?)null),
            ("long", "暂不可解除阻断", string.Join("\n", Enumerable.Repeat("仍有阻断项未通过，请重新检查网络和防火墙规则。", 32)), true, null)
        })
        {
            palette.Apply(name is "retry" or "long");
            var dialog = new PromptDialog(title, body, warning, action)
            {
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0,
                Width = name == "long" ? 320 : 464
            };
            Exception? failure = null;
            dialog.ContentRendered += (_, _) =>
            {
                try
                {
                    if (dialog.Cancel.IsVisible != (action != null) || dialog.Cancel.IsDefault != (action != null) ||
                        dialog.Accept.IsDefault != (action == null) || dialog.Body.Text != body ||
                        dialog.Accept.TranslatePoint(new Point(0, dialog.Accept.ActualHeight), dialog).Y > dialog.ActualHeight ||
                        name == "long" && dialog.Body.ExtentHeight <= dialog.Body.ViewportHeight)
                        throw new InvalidOperationException($"弹窗布局或默认操作错误 {name}");
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth),
                        (int)Math.Ceiling(dialog.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(dialog);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(outputFolder, $"prompt-{name}.png"));
                    png.Save(stream);
                    if (name == "retry")
                        dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog),
                            Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    else if (name == "long") dialog.Dismiss.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    else dialog.Accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    if (dialog.IsVisible) throw new InvalidOperationException($"弹窗未关闭 {name}");
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            var result = dialog.ShowDialog();
            if (failure != null) throw failure;
            if ((result == true) != (name is "confirm" or "alert")) throw new InvalidOperationException($"弹窗结果错误 {name}");
        }
        foreach (var dark in new[] { true, false })
        {
            palette.Apply(dark);
            var mini = LoadMiniWindow();
            void Set(string name, string text) => ((System.Windows.Controls.TextBlock)((FrameworkElement)mini.Content).FindName(name)).Text = text;
            Set("StatusText", "Desktop 与 CLI 防护正常");
            Set("ExitIpText", "203.0.113.10 · US");
            Set("AdapterText", "Meta Tunnel · Wintun Userspace");
            Set("WfpStatusText", "WFP：Claude 独立网关");
            Set("AccountSlotText", "槽位：A");
            Set("LastCheckText", "已通过安全门禁并启动 Claude · 独立网关");
            ((System.Windows.Controls.TextBlock)((FrameworkElement)mini.Content).FindName("StatusText")).Foreground = (Brush)app.Resources["ShellOkBrush"];
            mini.Show();
            mini.UpdateLayout();
            if (mini.ActualWidth > 345 || mini.ActualHeight > 183) throw new InvalidOperationException("小窗应按真实尺寸核对");
            var shot = new RenderTargetBitmap((int)mini.Width, (int)mini.Height, 96, 96, PixelFormats.Pbgra32);
            shot.Render(mini);
            var last = (FrameworkElement)((FrameworkElement)mini.Content).FindName("LastCheckText");
            if (last.TranslatePoint(new Point(0, last.ActualHeight), mini).Y > mini.Height - 6)
                throw new InvalidOperationException("小窗内容超出窗口高度");
            if (((FrameworkElement)mini.Content).FindName("OpenButton") is not FrameworkElement { ActualHeight: >= 24, ActualWidth: <= 100 })
                throw new InvalidOperationException("小窗按钮尺寸异常");
            var file = new PngBitmapEncoder();
            file.Frames.Add(BitmapFrame.Create(shot));
            using (var stream = File.Create(Path.Combine(outputFolder, dark ? "mini-dark.png" : "mini-light.png"))) file.Save(stream);
            mini.Close();
        }
        palette.Apply(true);
        Console.WriteLine("[render] dialogs verified");
    }

    // The window's icon is a content file of the app exe, which the test exe cannot resolve, so the markup is loaded without it.
    private static Window LoadMiniWindow([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var markup = XElement.Load(Path.Combine(Path.GetDirectoryName(source)!, "..", "src", "claude-damn.App", "MiniStatusWindow.xaml"));
        markup.Attributes().Where(a => a.Name.LocalName is "Icon" or "Class").Remove();
        markup.Descendants().Attributes().Where(a => a.Name.LocalName is "Click" or "MouseLeftButtonDown").Remove();
        var window = (Window)System.Windows.Markup.XamlReader.Parse(markup.ToString());
        // WPF-UI styles a plain Window with a 460x320 minimum. The real window is a subclass and does not get it.
        window.Style = null;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -4000;
        window.Top = 0;
        return window;
    }

    private static Task<ClaudeDamnReport> GatewayReportAsync(ClaudeDamnConfig config, IpReputationRecord reputation)
    {
        var now = DateTimeOffset.UtcNow;
        var health = new GatewayHealth(true, "测试", "1.1.1.1", "US", Guid.NewGuid(), 146, now, new(now, 200));
        var observations = new[] { ClaudeDamnCheckIds.ClaudeProcess, ClaudeDamnCheckIds.ProxyClient,
            ClaudeDamnCheckIds.DefaultRoute, ClaudeDamnCheckIds.ActiveConnections, ClaudeDamnCheckIds.Dns,
            ClaudeDamnCheckIds.EgressIp, ClaudeDamnCheckIds.WfpPolicy, ClaudeDamnCheckIds.HelperService,
            ClaudeDamnCheckIds.FirewallReadiness, ClaudeDamnCheckIds.TcpOnlyPolicy, ClaudeDamnCheckIds.Locale }
            .ToDictionary(id => id, _ => new CollectionObservation(true, now));
        foreach (var id in ClaudeDamnCheckIds.IpReputationIds) observations[id] = new(true, reputation.CheckedAt);
        var network = new NetworkSnapshot("", "", "127.0.0.1", "", health.Ip, health.Country, "", "", [], [],
            ["127.0.0.1:37429"], false, new Dictionary<string, string>(), CurrentLocale: "en-US", ExpectedLocale: "en-US",
            ProxyClientName: "Claude 独立网关", ExitIpSource: "SOCKS5 上游探测", WfpPolicyState: "active",
            FirewallPolicyEffective: true, IndependentGateway: health, Observations: observations, IpReputation: reputation,
            TcpEndpoints: [new(10, "TCP", "127.0.0.1", 50128, "127.0.0.1", ClaudeDamnConfig.IndependentPort)], UdpEndpoints: []);
        return new ClaudeDamnCheckEngine(new IndependentGatewayTests.Probe(network), new FakeInspector())
            .RunAsync(config, true, default);
    }

    private static async Task<ClaudeDamnReport> FullReportAsync(ExtendedFakeProbe probe, bool withClaude)
    {
        var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US",
            IpReputation: probe.IpReputation is null ? null : IpReputationConfig.CreateDefault());
        var engine = new ClaudeDamnCheckEngine(probe, withClaude ? new FakeInspector() : new NoClaude(), new FakeBrowserProbe(new WebRtcBrowserResult(true, "complete", true, new[] { new WebRtcCandidate("a1b2c3.local", "mdns", "mDNS") }, "ICE 候选收集完成")));
        var report = await engine.RunAsync(config, full: true, CancellationToken.None);
        return report with { Network = report.Network with { LastCycleDurationMs = 3_420, AsnOrg = "Example Transit", AsnType = "isp" } };
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    // Slot A in use, B archived with some data, C and D empty, and a kept-paths list.
    private static void SeedAccounts(CoordinatorServices services)
    {
        var accounts = services.Accounts;
        var home = Path.GetDirectoryName(accounts.AccountsRoot)!;
        foreach (var slot in new[] { "A", "B" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(accounts.AccountsRoot, slot)).FullName;
            File.WriteAllBytes(Path.Combine(dir, "Local State"), new byte[slot == "A" ? 4096 : 38 * 1024 * 1024]);
        }

        File.WriteAllText(Path.Combine(home, "current-account.txt"), "A");
        accounts.SaveKeepPathsText("# 切换账号时保留\nclaude_desktop_config.json\nextensions-installations.json\n");
    }

    private static async Task VerifyGatewaySetupAsync(ShellWindow window)
    {
        var panel = Descendants<GatewayPanel>(window).Single();
        var setup = (IndependentGatewayTests.FakeSetup)window.Coordinator.Gateway;
        var page = Descendants<StatusPage>(window).Single();
        if (!Equals(page.CliAction.Content, "接入 T3 Code")) throw new InvalidOperationException("未启用网关时应提供接入入口");
        page.CliAction.Command.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!panel.Setup.IsVisible || panel.Switch.IsEnabled) throw new InvalidOperationException("配置上游时应使用保存并启用");
        if (panel.CliSwitch.IsChecked != true || !panel.CliProxy.IsVisible || !panel.CliVariables.Text.Contains("HTTPS_PROXY=http://127.0.0.1:37429"))
            throw new InvalidOperationException("启用独立 CLI 后应显示可复制的代理变量");
        if (panel.CliVariables.TranslatePoint(new Point(0, panel.CliVariables.ActualHeight), page).Y > page.ActualHeight + 1)
            throw new InvalidOperationException("首页接入 T3 Code 后应滚动到代理变量");
        panel.Port.Text = "37429";
        panel.ApplyPort.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if (!panel.Setup.IsVisible || !panel.SetupNote.Text.Contains("不能作为上游"))
            throw new InvalidOperationException("端口校验失败时应保留配置栏");
        panel.Detect.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if (!panel.SetupNote.Text.Contains("未找到")) throw new InvalidOperationException("自动识别失败时应允许手动配置");
        setup.Detected = GatewaySetup.Local("7897");
        panel.Detect.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (panel.Port.Text != "7897" || !panel.SetupNote.Text.Contains("握手通过") || !panel.ApplyPort.IsEnabled ||
            setup.Writes != 0 || window.Coordinator.State.Config.IndependentGatewayEnabled)
            throw new InvalidOperationException("识别上游应回填端口，待用户确认后再保存");
        Console.WriteLine("[render] gateway setup controls verified");
    }

    private static async Task VerifyProtectionSwitchAsync(ShellWindow window)
    {
        var page = Descendants<StatusPage>(window).Single();
        var prompted = false;
        using var settings = new SettingsViewModel(window.Coordinator, (_, _) => { prompted = true; return false; });
        page.ProtectionBar.DataContext = settings;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var toggle = page.WfpSwitch;
        var click = typeof(ToggleButton).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!;
        click.Invoke(toggle, null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!prompted || toggle.IsChecked != false)
            throw new InvalidOperationException("取消后首页 WFP 开关应恢复到已保存状态");
        settings.Form.ExpectedCountry = "JP";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (toggle.IsEnabled) throw new InvalidOperationException("设置页有草稿时首页开关应禁用");
        page.ProtectionBar.DataContext = window.Settings;
        Console.WriteLine("[render] overview switch verified");
    }

    private static async Task VerifyCheckScrollAsync(ShellWindow window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var page = Descendants<ChecksPage>(window).Single();
        var list = page.CheckList;
        if (page.RawEvidence.IsExpanded) throw new InvalidOperationException("原始检测记录应默认折叠");
        window.Checks.Select(ClaudeDamnCheckIds.IpRepScore);
        page.RawEvidence.IsExpanded = true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (window.Checks.Detail?.Facts.Any(f => f.Label == "IPQuery") != true)
            throw new InvalidOperationException("判定依据应提供 IP 信誉来源读数");
        var scroll = Descendants<System.Windows.Controls.ScrollViewer>(list).Single();
        var state = window.Coordinator.State;
        var original = state.Monitor!;
        var first = window.Checks.Items.Cast<CheckItem>().First();
        list.SelectedItem = first;
        if (page.RawEvidence.IsExpanded) throw new InvalidOperationException("切换检查项后应收起原始记录");
        scroll.ScrollToTop();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await ScrollProbe.VerifyWheelAsync(scroll);
        Console.WriteLine($"[render] wheel={scroll.VerticalOffset}, viewport={scroll.ViewportHeight}, extent={scroll.ExtentHeight}");
        if (SystemParameters.WheelScrollLines is > 0 and <= 5 &&
            (scroll.VerticalOffset <= 0 || scroll.VerticalOffset >= scroll.ViewportHeight))
            throw new InvalidOperationException("滚轮一格不应跳过整页检查项");

        scroll.ScrollToTop();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var track = Descendants<Track>(scroll).Single(t => t.Orientation == System.Windows.Controls.Orientation.Vertical);
        var distance = (track.ActualHeight - track.Thumb.ActualHeight) * 0.7;
        track.Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        track.Thumb.RaiseEvent(new DragDeltaEventArgs(0, distance) { RoutedEvent = Thumb.DragDeltaEvent });
        track.Thumb.RaiseEvent(new DragCompletedEventArgs(0, distance, false) { RoutedEvent = Thumb.DragCompletedEvent });
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var target = scroll.VerticalOffset;
        Console.WriteLine($"[render] thumb 70%: {target} / {scroll.ScrollableHeight}");
        if (target <= 0 || Math.Abs(target - scroll.ScrollableHeight * 0.7) > 3)
            throw new InvalidOperationException("拖动检查列表滚动条未到达指定位置");
        foreach (var snapshot in new[] { original, new ClaudeDamn.App.MonitorSnapshot(
                     EvidenceFreshness.AfterTimeout(state.Presented!, 45000), state.Config), original })
        {
            state.Monitor = snapshot;
            state.RenderRevision++;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (Math.Abs(scroll.VerticalOffset - target) > 1 || list.SelectedItem != first || window.Checks.SelectedItem != first)
                throw new InvalidOperationException($"刷新后检查列表发生跳动或丢失选择 {target} → {scroll.VerticalOffset}");
            if (first.Status != window.Checks.Detail?.Status || first.Reading != window.Checks.Detail.Reading)
                throw new InvalidOperationException("刷新后检查列表读数应与详情一致");
        }
        window.Checks.Select(first.Id);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (scroll.VerticalOffset > 60) throw new InvalidOperationException("主动打开检查项应定位到目标行");
        scroll.ScrollToTop();
        Console.WriteLine("[render] checks scroll verified");
    }

    private static async Task<QualityRing> VerifyScoreLayoutAsync(ShellWindow window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var page = Descendants<StatusPage>(window).Single();
        double Top(FrameworkElement element) => element.TranslatePoint(new System.Windows.Point(), page).Y;
        if (Top(page.StatusHeader) < 0 ||
            page.ProtectionBar.IsVisible && (Top(page.StatusHeader) + page.StatusHeader.ActualHeight > Top(page.ProtectionBar) ||
                Top(page.ProtectionBar) + page.ProtectionBar.ActualHeight > Top(page.QualityCard)) ||
            Top(page.StatusHeader) + page.StatusHeader.ActualHeight > Top(page.QualityCard) ||
            Top(page.QualityCard) + page.QualityCard.ActualHeight > page.ActualHeight)
            throw new InvalidOperationException("最小窗口首屏应从上到下完整显示启动状态、防护开关和 IP 质量");
        return Descendants<QualityRing>(window).Single();
    }

    // Drive the same visible ring through a reversal and a missing result, then restore the report.
    private static async Task VerifyRingAsync(ShellWindow window)
    {
        var state = window.Coordinator.State;
        var original = state.Monitor!;
        var report = state.Presented!;
        var ring = await VerifyScoreLayoutAsync(window);
        void Update(ClaudeDamn.App.MonitorSnapshot monitor)
        {
            state.Monitor = monitor;
            state.RenderRevision++;
        }
        var full = report with { Network = report.Network with
        {
            IpReputation = report.Network.IpReputation! with { Score = 0, IsVpn = false, IsHosting = false, Sources = null }
        } };
        Update(new(full, state.Config));
        await Task.Delay(90);
        if (ring.Score != 75) throw new InvalidOperationException("分数环未收到新读数");
        Update(original);
        await Task.Delay(500);
        if (ring.Score != 20 || VisualTreeHelper.GetDrawing(ring).Children.Count != 2)
            throw new InvalidOperationException("分数环未恢复到复检分数");
        Update(new(EvidenceFreshness.AfterTimeout(report, 45000), state.Config));
        await Task.Delay(100);
        if (ring.Score != null || VisualTreeHelper.GetDrawing(ring).Children.Count != 1)
            throw new InvalidOperationException("证据过期后应仅保留底环");
        Update(original);
        Console.WriteLine($"[render] score ring verified, animation enabled = {SystemParameters.ClientAreaAnimation}");
    }

    // `--part 1/3` renders a third of the scenarios, so three processes can share the work.
    // Scenarios that switch the shared theme and back stay together.
    private static readonly List<string> Groups = [];
    private static bool InPart(string file)
    {
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, "--part");
        if (at < 0) return true;
        var name = Path.GetFileNameWithoutExtension(file);
        var group = name.StartsWith("dual-", StringComparison.Ordinal) ? "dual"
            : name is "gateway-light" or "settings-light" or "gateway-min" ? "light" : name;
        if (!Groups.Contains(group)) Groups.Add(group);
        var part = args[at + 1].Split('/').Select(int.Parse).ToArray();
        return Groups.IndexOf(group) % part[1] == part[0] - 1;
    }

    private static async Task RenderAsync(
        string file,
        Func<ClaudeDamnConfig, bool, CancellationToken, Task<ClaudeDamnReport>> check,
        bool activity,
        Action<ShellWindow>? arrange = null,
        Action<CoordinatorServices>? prepare = null,
        Func<ShellWindow, Task>? verify = null)
    {
        if (!InPart(file)) return;
        var folder = Directory.CreateTempSubdirectory("cdg-shell-render-");
        var checks = new ProtectionCoordinatorTests.FakeChecks { Always = check };
        var services = ProtectionCoordinatorTests.FakeServices(folder.FullName, new ProtectionCoordinatorTests.FakeHelper(), checks);
        new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"))
            .Save(new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US",
                IpReputation: IpReputationConfig.CreateDefault()));
        prepare?.Invoke(services);
        var window = new ShellWindow(services)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -4000,
            Top = 0
        };
        window.Show();
        await Task.Delay(2500);
        window.SetActivityOpen(activity);
        arrange?.Invoke(window);
        if (verify is not null) await verify(window);
        await Task.Delay(600);

        var content = (FrameworkElement)window.Content;
        var width = (int)Math.Ceiling(content.ActualWidth);
        var height = (int)Math.Ceiling(content.ActualHeight);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            // Scrollable content beyond the window must not shrink the visible viewport.
            var viewport = new Rect(0, 0, width, height);
            context.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = viewport }, null, viewport);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using (var stream = File.Create(file))
        {
            encoder.Save(stream);
        }

        Console.WriteLine($"{Path.GetFileName(file)}: {window.Coordinator.State.Badge?.Label} · {window.Coordinator.State.StatusLine}");
        await window.Coordinator.ExitAsync();
        try { folder.Delete(true); } catch (IOException) { }
    }

    private sealed class NoClaude : IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => Array.Empty<ProcessInfo>();
    }
}
