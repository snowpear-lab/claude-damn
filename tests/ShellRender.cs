using ClaudeDamn.App.Runtime;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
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
    internal static int Run(string outputFolder)
    {
        Directory.CreateDirectory(outputFolder);
        var errors = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                // A plain Application: ClaudeDamn.App.App.OnStartup would open the real UI with real protection.
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ClaudeDamn.App.App.UseNewUiResources(app.Resources, dark: true);
                Console.WriteLine("[render] resources ready");
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        var clean = new IpReputationRecord(DateTimeOffset.UtcNow, 12, IsProxy: false, IsVpn: false,
                            IsTor: false, IsHosting: false, BlacklistCount: 0,
                            Sources: [new("IPQuery", 12, false, false, false, false),
                                new("ProxyCheck", 6, false, false, false, false),
                                new("IPLocate", null, false, false, false, false)]);
                        var healthy = await FullReportAsync(new ExtendedFakeProbe { IpReputation = clean }, withClaude: false);
                        void ShowFlow(ShellWindow window)
                        {
                            var panel = Descendants<GatewayPanel>(window).Single();
                            var now = DateTimeOffset.UtcNow;
                            var flow = new GatewayFlow(Guid.NewGuid(), now, 19, 3, 18, 1, 102401, 850006, 82,
                                [new(now, 19, "已连接", "域名 · TCP 443", 82), new(now, 19, "连接上游", "域名 · TCP 443", null),
                                 new(now.AddSeconds(-1), 18, "上游失败", "IPv4 · TCP 443", null)]);
                            var processes = new FakeInspector().FindClaudeProcessTree();
                            var health = new GatewayHealth(true, "测试", "203.0.113.10", "US", flow.Session, 146, now);
                            flow = flow with { Upstream = "127.0.0.1:7897", Health = health, ClientPorts = [50128] };
                            var report = healthy with { ProtectedProcesses = processes,
                                Checks = healthy.Checks.Select(check => check.Id == ClaudeDamnCheckIds.WfpPolicy
                                    ? check with { Status = CheckStatus.Ok, Evidence = new Dictionary<string, string>() } : check).ToArray(),
                                Network = healthy.Network with { WfpPolicyState = "active", IndependentGateway = health,
                                    TcpEndpoints = [new(processes[0].ProcessId, "TCP", "127.0.0.1", 50128, "127.0.0.1", ClaudeDamnConfig.IndependentPort)],
                                    Observations = new Dictionary<string, CollectionObservation>
                                    {
                                        [ClaudeDamnCheckIds.ActiveConnections] = new(true, now)
                                    } } };
                            var state = window.Coordinator.State;
                            state.Config = state.Config with { IndependentGatewayEnabled = true, WfpStrictEnabled = true };
                            state.Presented = report;
                            state.Monitor = new(report, state.Config);
                            state.RenderRevision++;
                            panel.ShowSample(FlowView.Compose(new(IndependentGatewayEnabled: true), report, flow,
                                flow with { At = now.AddSeconds(-1), Upload = 60000, Download = 280000 }, false) with
                            {
                                UploadHistory = [3000, 5200, 12200, 6700, 9200, 30500, 15000, 9400, 15000, 5100, 6000, 12500, 9800, 33100, 45000, 25200, 26000, 42401],
                                DownloadHistory = [40000, 230000, 90000, 85000, 30000, 168000, 402000, 348000, 195000, 290000, 475000, 340000, 235000, 250000, 397000, 223000, 470000, 570006]
                            });
                        }

                        void ToggleTheme(ShellWindow window)
                        {
                            var brush = (SolidColorBrush)window.FindResource("ShellCardBrush");
                            var before = brush.Color;
                            window.AppearanceButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            if (brush.Color == before) throw new InvalidOperationException("缓存页面未切换主题");
                        }

                        await RenderAsync(Path.Combine(outputFolder, "gateway-active.png"), (_, _, _) => Task.FromResult(healthy), false, ShowFlow);
                        await RenderAsync(Path.Combine(outputFolder, "gateway-setup.png"), (_, _, _) => Task.FromResult(healthy),
                            false, verify: VerifyGatewaySetupAsync);
                        var selfChecks = 0;
                        var session = Guid.NewGuid();
                        var outage = new GatewayHealth(false, "上游建连或 SOCKS5 握手失败", Session: session, CheckedAt: DateTimeOffset.UtcNow);
                        var offlineReport = healthy with
                        {
                            Network = healthy.Network with { ExitIp = "", ExitCountry = "", AsnOrg = "", AsnType = "",
                                WfpPolicyState = "active", IndependentGateway = outage },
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
                            if (!panel.CheckGateway.IsVisible || !panel.CheckGateway.IsEnabled)
                                throw new InvalidOperationException("网关自检入口不可用");
                            panel.CheckGateway.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                            var state = window.Coordinator.State;
                            if (selfChecks != 1 || state.Badge?.Label == "正常" || state.Presented?.Network.IndependentGateway != outage)
                                throw new InvalidOperationException("网关自检必须发起一次完整检查，并更新首页状态");
                            panel.ShowSample(FlowView.Compose(state.Config, state.Presented, new GatewayFlow(session, DateTimeOffset.UtcNow,
                                19, 0, 18, 1, 102401, 850006, null, [], "127.0.0.1:7897", outage), null, false));
                            Console.WriteLine("[render] gateway self-check verified");
                        });
                        await RenderAsync(Path.Combine(outputFolder, "gateway-light.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                        {
                            ToggleTheme(window);
                            ShowFlow(window);
                        });
                        await RenderAsync(Path.Combine(outputFolder, "settings-light.png"), (_, _, _) => Task.FromResult(healthy), false,
                            window => window.Navigate("Settings"));
                        await RenderAsync(Path.Combine(outputFolder, "gateway-min.png"), (_, _, _) => Task.FromResult(healthy), false, window =>
                        {
                            ToggleTheme(window);
                            window.Width = window.MinWidth;
                            window.Height = window.MinHeight;
                            ShowFlow(window);
                            var panel = Descendants<GatewayPanel>(window).Single();
                            panel.Details.Visibility = Visibility.Visible;
                            panel.ExpandLabel.Text = "收起";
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
                            });
                        var partial = await FullReportAsync(new ExtendedFakeProbe
                        {
                            IpReputation = clean with { Score = 17, BlacklistCount = null }
                        }, withClaude: false);
                        await RenderAsync(Path.Combine(outputFolder, "status-score-partial.png"), (_, _, _) => Task.FromResult(partial), activity: false);
                        var flagged = await FullReportAsync(new ExtendedFakeProbe
                        {
                            IpReputation = clean with { Score = 72, IsVpn = true, IsHosting = true,
                                Sources = [new("IPQuery", 72, false, true, false, true),
                                    new("ProxyCheck", 6, false, false, false, false),
                                    new("IPLocate", null, false, false, false, false)] }
                        }, withClaude: false);
                        await RenderAsync(Path.Combine(outputFolder, "status-score-min.png"), (_, _, _) => Task.FromResult(flagged),
                            activity: false, window => { window.Width = window.MinWidth; window.Height = window.MinHeight; },
                            verify: VerifyRingAsync);
                        await RenderAsync(Path.Combine(outputFolder, "checks-ok.png"), (_, _, _) => Task.FromResult(healthy), activity: false,
                            window => window.Navigate("Checks"));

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
        if (!thread.Join(TimeSpan.FromSeconds(120))) errors.Add("渲染超时");
        foreach (var error in errors) Console.Error.WriteLine(error);
        Console.WriteLine(errors.Count == 0 ? $"Rendered to {outputFolder}" : "Render failed");
        return errors.Count == 0 ? 0 : 1;
    }

    private static async Task<ClaudeDamnReport> FullReportAsync(ExtendedFakeProbe probe, bool withClaude)
    {
        var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US",
            IpReputation: probe.IpReputation is null ? null : IpReputationConfig.CreateDefault());
        var engine = new ClaudeDamnCheckEngine(probe, withClaude ? new FakeInspector() : new NoClaude(), new FakeBrowserProbe(new WebRtcBrowserResult(true, "complete", true, new[] { new WebRtcCandidate("a1b2c3.local", "mdns", "mDNS") }, "ICE 候选收集完成")));
        var report = await engine.RunAsync(config, full: true, CancellationToken.None);
        return report with { Network = report.Network with { LastCycleDurationMs = 3_420, AsnOrg = "Example Transit", AsnType = "isp" } };
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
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
        panel.Configure.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!panel.Setup.IsVisible || panel.Switch.IsEnabled) throw new InvalidOperationException("配置上游时应使用保存并启用");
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

    // Drive the same visible ring through a reversal and a missing result, then restore the report.
    private static async Task VerifyRingAsync(ShellWindow window)
    {
        var state = window.Coordinator.State;
        var original = state.Monitor!;
        var report = state.Presented!;
        var ring = Descendants<QualityRing>(window).Single();
        void Update(ClaudeDamn.App.MonitorSnapshot monitor)
        {
            state.Monitor = monitor;
            state.RenderRevision++;
        }
        var full = report with { Network = report.Network with
        {
            IpReputation = report.Network.IpReputation! with { Score = 0, IsVpn = false, IsHosting = false }
        } };
        Update(new(full, state.Config));
        await Task.Delay(90);
        if (ring.Score != 100) throw new InvalidOperationException("分数环未收到新读数");
        Update(original);
        await Task.Delay(500);
        if (ring.Score != 32 || VisualTreeHelper.GetDrawing(ring).Children.Count != 2)
            throw new InvalidOperationException("分数环未恢复到复检分数");
        Update(new(EvidenceFreshness.AfterTimeout(report, 45000), state.Config));
        await Task.Delay(100);
        if (ring.Score != null || VisualTreeHelper.GetDrawing(ring).Children.Count != 1)
            throw new InvalidOperationException("证据过期后应仅保留底环");
        Update(original);
        ring.BringIntoView(new Rect(0, -60, ring.ActualWidth, ring.ActualHeight + 128));
        Console.WriteLine($"[render] score ring verified, animation enabled = {SystemParameters.ClientAreaAnimation}");
    }

    private static async Task RenderAsync(
        string file,
        Func<ClaudeDamnConfig, bool, CancellationToken, Task<ClaudeDamnReport>> check,
        bool activity,
        Action<ShellWindow>? arrange = null,
        Action<CoordinatorServices>? prepare = null,
        Func<ShellWindow, Task>? verify = null)
    {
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
            context.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, width, height));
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
