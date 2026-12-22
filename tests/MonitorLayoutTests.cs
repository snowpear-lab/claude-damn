using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using ClaudeDamn.App;
using ClaudeDamn.Core;

internal static class MonitorLayoutTests
{
    internal static object ParseAppXaml(XElement root)
    {
        var appAssembly = typeof(DashboardView).Assembly.GetName().Name;
        var localNamespace = $"clr-namespace:{typeof(DashboardView).Namespace}";
        return XamlReader.Parse(root.ToString().Replace($"\"{localNamespace}\"", $"\"{localNamespace};assembly={appAssembly}\""));
    }

    internal static void Run(ClaudeDamnReport report, ResourceDictionary resources, string path, List<string> failures)
    {
        var config = ClaudeDamnConfig.CreateDefault();
        var checks = report.Checks.Select(check => check with
        {
            Evidence = new Dictionary<string, string> { ["collection_state"] = "collected" },
            ObservedAt = report.ObservedAt,
            Status = check.Id == ClaudeDamnCheckIds.IpConsistency ? CheckStatus.Ok : check.Status
        }).ToArray();
        var sample = report with
        {
            Checks = checks,
            Network = report.Network with
            {
                IpDriftCount48h = 1,
                LastCycleDurationMs = 1230,
                UdpEndpoints = null,
                StunResults = new[]
                {
                    new StunResult("example", 3478, "ok", "203.0.113.10", ""),
                    new StunResult("example", 19302, "unknown", "", "")
                }
            }
        };
        var metrics = new MonitorSnapshot(sample, config);
        var telemetry = sample with
        {
            Checks = [checks[0] with { Id = ClaudeDamnCheckIds.LiveRoutes, Status = CheckStatus.Ok, IsCached = false }],
            Network = sample.Network with { LiveRoutes = new(0, 0, 0, 0, 0, 0, 0, true, TelemetryEnabled: true) { ControllerMode = "rule" } }
        };
        if (ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(telemetry)?.MatchesTelemetrySetting(true) != true ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(EvidenceFreshness.AfterTimeout(telemetry, 45000)) is not null ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(EvidenceFreshness.AfterSingleCheckFailure(telemetry, ClaudeDamnCheckIds.LiveRoutes, 25000, true)) is not null ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(telemetry with { Checks = [] }) is not null)
            failures.Add("复检失败或缺少检查记录时不能展示旧的遥测核验结果");
        if (metrics.TcpCount != 0 || metrics.UdpCount is not null || metrics.UniqueIps != 1 || metrics.StunRate != "50%")
            failures.Add("监控应区分零连接和未知 UDP 端点，按不同 IP 数和 STUN 结果统计");
        var expired = new MonitorSnapshot(EvidenceFreshness.AfterTimeout(sample, 45000), config);
        if (expired.TcpCount is not null || expired.UniqueIps is not null || expired.StunRate != "—")
            failures.Add("超时后不得继续展示旧连接、出口数量和 STUN 比例");
        var mixed = Enum.GetValues<CheckStatus>().Select((status, index) => checks[index] with { Status = status }).ToArray();
        var summary = new MonitorSnapshot(sample with { Checks = mixed }, config);
        if (summary.PassRate != "25%" || summary.Included != 4 || summary.Rows.Count(row => row.IsIssue) != 3)
            failures.Add("通过率应排除跳过项，异常筛选应保留未验证、警告和失败");
        var issues = summary.SelectRows(CheckFilter.Issues, null);
        if (issues.Rows.Count != 3 || issues.Selected?.Check.Status != CheckStatus.Fail ||
            summary.Rows.Any(row => summary.SelectRows(CheckFilter.All, row.Check.Id).Selected != row))
            failures.Add("查看异常应优先定位失败项，直接进入检测项应准确选中对应记录");
        foreach (var filter in CheckFilter.Options.Where(option => option.Status.HasValue))
        {
            var filtered = summary.SelectRows(filter, mixed[0].Id);
            if (filtered.Rows.Count != 1 || filtered.Selected?.Check.Status != filter.Status ||
                !filtered.Summary.Contains("1 / 5"))
                failures.Add($"{filter.Title} 筛选应只展示对应状态并更新计数和选中项");
        }
        var disabled = new MonitorSnapshot(sample with { Checks = checks.Select(check => check with { Status = CheckStatus.Skip }).ToArray() }, config);
        if (disabled.PassRate != "—" || disabled.StunRate != "—" || disabled.UniqueIps.HasValue)
            failures.Add("全部跳过时不应显示通过率或推断数值");
        var empty = disabled.SelectRows(CheckFilter.Issues, mixed[0].Id);
        if (empty.Selected is not null || empty.Rows.Count != 0 || !empty.EmptyMessage.Contains("没有警告"))
            failures.Add("异常已消除时应清空选中项并显示提示");
        var readingSnapshot = new MonitorSnapshot(sample with
        {
            Network = sample.Network with
            {
                CurrentWindowsTimezone = "UTC",
                ExitWindowsTimezone = "India Standard Time",
                IpReputation = new IpReputationRecord(report.ObservedAt, Score: 0, IsHosting: false, BlacklistCount: 0)
            }
        }, config);
        var readings = readingSnapshot.Rows.ToDictionary(row => row.Check.Id);
        if (readings[ClaudeDamnCheckIds.Timezone].Value != $"相差 {5.5:0.##} h" ||
            readings[ClaudeDamnCheckIds.IpRepScore].Value != "0 分" ||
            readings[ClaudeDamnCheckIds.IpRepHosting].Value != "否" ||
            readings[ClaudeDamnCheckIds.IpRepBlacklist].Value != "0 项")
            failures.Add("时差应保留半小时偏移，零风险分、零命中与否定标记应正常显示");
        if (!readingSnapshot.IpQuality.HasResult || readingSnapshot.IpQuality.Risk != "0/100" ||
            readingSnapshot.IpQuality.Hosting != "否" || readingSnapshot.IpQuality.Blacklist != "0 项" ||
            !MonitorSnapshot.Metrics(readingSnapshot).Any(metric => metric.Title == "IP 质量"))
            failures.Add("首页网络指标应汇总出口 IP 的风险分、机房属性和黑名单结果");
        var cached = new MonitorSnapshot(sample with
        {
            Checks = checks.Select(check => check.Id == ClaudeDamnCheckIds.WebRtc ? check with { IsCached = true } : check).ToArray()
        }, config);
        if (cached.Cached != 1 || !cached.Caption(ClaudeDamnCheckIds.WebRtc, "1/2").Contains("缓存") ||
            !cached.Rows.Single(row => row.Check.Id == ClaudeDamnCheckIds.WebRtc).Source.Contains("缓存"))
            failures.Add("缓存的 STUN 结果必须在摘要与检查行标明来源");
        var partial = new MonitorSnapshot(EvidenceFreshness.AfterSingleCheckFailure(sample, ClaudeDamnCheckIds.ActiveConnections, 800, false), config);
        if (partial.TcpCount.HasValue || partial.StunRate != "50%")
            failures.Add("单项复检失败只影响对应读数");

        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var window = XElement.Load(path);
        if (window.Element(wpf + "WindowChrome.WindowChrome") is not null ||
            window.Attribute("WindowStyle")?.Value is not (null or "SingleBorderWindow") ||
            window.Attribute("ResizeMode")?.Value is not (null or "CanResize" or "CanResizeWithGrip"))
            failures.Add("主窗口应保留 Windows 原生标题栏及最小化、最大化和关闭按钮");
        var root = window.Element(wpf + "Grid")!;
        foreach (var field in root.Descendants().Where(element => element.Name.LocalName is "TextBox" or "PasswordBox" or "ComboBox"))
            if (field.Attribute("AutomationProperties.Name") is null && field.Attribute("AutomationProperties.LabeledBy") is null)
                failures.Add($"输入框缺少可供屏幕阅读器识别的名称：{field.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "Name")}");
        root.Add(new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"));
        root.Add(new XAttribute(XNamespace.Xmlns + "core", window.GetNamespaceOfPrefix("core")!));
        root.Add(new XAttribute(XNamespace.Xmlns + "ui", window.GetNamespaceOfPrefix("ui")!));
        root.Elements().Where(element => element.Name.LocalName == "WebView2").Remove();
        var wfpActions = root.Descendants(wpf + "Button").Where(button => button.Attribute("Click")?.Value == "EnableWfpButton_Click")
            .Select(button => button.Attribute(window.GetNamespaceOfPrefix("x")! + "Name")?.Value).ToHashSet();
        if (!wfpActions.IsSupersetOf(["BtnEnableWfpHome", "BtnEnableWfpTool"]) || wfpActions.Count != 2)
            failures.Add("WFP 启用与刷新只应保留首页和维护工具两个入口");
        root.Descendants().Attributes().Where(attribute => attribute.Name.LocalName is "Click" or "SelectionChanged").Remove();
        root.Descendants(wpf + "Image").Attributes("Source").Remove();
        var app = new Application { Resources = resources };
        try
        {
            var grid = (Grid)ParseAppXaml(root);
            grid.Background = (Brush)resources["WindowBrush"];
            TextElement.SetForeground(grid, (Brush)resources["TextBrush"]);
            TextElement.SetFontFamily(grid, new FontFamily(window.Attribute("FontFamily")!.Value));
            TextElement.SetFontSize(grid, 13);
            TextOptions.SetTextFormattingMode(grid, TextFormattingMode.Display);
            grid.UseLayoutRounding = true;
            var list = (ListView)grid.FindName("ChecksList");
            var filters = (ListBox)grid.FindName("CheckFilters");
            filters.ItemsSource = CheckFilter.Options;
            filters.SelectedItem = CheckFilter.All;
            var tabs = (TabControl)grid.FindName("MainTabControl");
            var home = (TabItem)grid.FindName("HomeTab");
            var details = (TabItem)grid.FindName("ChecksTab");
            var udpStatus = (TextBlock)grid.FindName("UdpProtectionStatus");
            var webRtcStatus = (TextBlock)grid.FindName("WebRtcStatus");
            udpStatus.Text = "规则已核验";
            webRtcStatus.Text = "缓存 · 未验证";
            ((TextBlock)grid.FindName("WebRtcSummary")).Text = "STUN 0/4 全部超时 · ICE 超时 · 公网候选 0";
            var dashboard = (ScrollViewer)grid.FindName("DashboardScroll");
            var groups = (ItemsControl)grid.FindName("DashboardGroups");
            DashboardView View(MonitorSnapshot? snapshot) => new(snapshot, 0, key => (Brush)resources[key]);
            var pending = View(null);
            if (pending.Groups.SelectMany(group => group.Items).Count(item => !item.HasResult) != 24 ||
                pending.PassRate != "—" || pending.Counts.Any(counter => counter.Value != "—" || counter.HasResult) ||
                pending.Metrics.Any(metric => metric.HasResult))
                failures.Add("未开始检测时应展示全部待检测项，不能给出推测读数");
            if (View(disabled).Counts.Count(counter => counter.HasResult) != 1 || View(disabled).Metrics.Last().HasResult)
                failures.Add("状态计数为零时不应开放无结果的入口");
            if (View(expired).Ring[0] != 0 || !View(expired).Summary.Contains("超时") || View(disabled).Ring[0] != 0)
                failures.Add("超时或全部跳过时不应绘制通过率进度");
            var dashboardChecks = mixed.Concat(checks.Skip(mixed.Length)).Select(check => check.Id == ClaudeDamnCheckIds.ClaudeDomains
                ? check with
                {
                    Status = CheckStatus.Warn, Blocking = false, Detail = "claude.ai 403（拒绝访问） · 通过 4/5",
                    HttpsResults = config.EffectiveClaudeDomains.Select(domain =>
                        ClaudeHttpsResult.Classify(domain, domain == "claude.ai" ? "403" : "200")).ToArray()
                } : check).ToArray();
            var dashboardSnapshot = new MonitorSnapshot(sample with { Checks = dashboardChecks }, config);
            var httpsRow = dashboardSnapshot.Rows.Single(row => row.Check.Id == ClaudeDamnCheckIds.ClaudeDomains);
            var evidenceBox = (TextBox)grid.FindName("SelectedEvidenceText");
            evidenceBox.Text = UiPresentationState.FormatCheckEvidence(httpsRow.Check);
            var complete = View(dashboardSnapshot);
            var extra = View(new MonitorSnapshot(sample with { Checks = checks.Append(checks[0] with { Id = "extra" }).ToArray() }, config));
            if (!extra.Groups.SelectMany(group => group.Items).Any(item => item.Id == "extra" && item.HasResult))
                failures.Add("报告中新增的检测项也应在首页显示");
            var items = complete.Groups.SelectMany(group => group.Items).ToArray();
            if (items.Length != 24 || items.Any(item => !item.HasResult) || !items.Select(item => item.Id).Order().SequenceEqual(checks.Select(check => check.Id).Order()))
                failures.Add("首页每个检测项都应对应唯一的报告结果");
            dashboard.DataContext = complete;
            list.ItemsSource = dashboardSnapshot.Rows;
            ((TextBlock)grid.FindName("ChecksPlaceholder")).Visibility = Visibility.Collapsed;
            ((TextBlock)grid.FindName("CheckSummaryText")).Text = dashboardSnapshot.SelectRows(CheckFilter.All, null).Summary;
            ((TextBlock)grid.FindName("LastCheckText")).Text = "最近报告 2026-12-12 10:20:30 · 1.23 s";
            ((TextBlock)grid.FindName("WfpBadgeText")).Text = "WFP：未启用";
            var strip = (ItemsControl)grid.FindName("MetricStrip");
            var checkButton = (Button)grid.FindName("CheckButton");
            var actionCard = (Border)grid.FindName("HomeActionCard");
            var actionTitle = (TextBlock)grid.FindName("HomeActionTitle");
            var actionMessage = (TextBlock)grid.FindName("HomeActionMessage");
            var actionSteps = (TextBlock)grid.FindName("HomeActionSteps");
            var secondary = (Button)grid.FindName("BtnHomeActionSecondary");
            var primary = (Button)grid.FindName("BtnHomeActionPrimary");
            var homeWfp = (Button)grid.FindName("BtnEnableWfpHome");
            var homeWfpError = (TextBlock)grid.FindName("HomeWfpErrorText");
            homeWfpError.Text = "未检测到在线 VPN/TUN 网卡，无法启用 WFP。";
            ((TextBlock)grid.FindName("DnsText")).Text = "1 个服务器";
            ((TextBlock)grid.FindName("AdapterText")).Text = "WireGuard";
            ((TextBlock)grid.FindName("ProcessText")).Text = "1 个进程";
            ((TextBlock)grid.FindName("ExitIpText")).Text = "203.0.113.10 / US";
            ((TextBlock)grid.FindName("DnsSubText")).Text = "192.0.2.10";
            ((TextBlock)grid.FindName("ExitIpv6Text")).Text = "IPv6 出口：未启用";
            ((TextBlock)grid.FindName("ProxyClientText")).Text = "代理客户端运行中";
            ((TextBlock)grid.FindName("ProtectionStateText")).Text = "异常";
            ((TextBlock)grid.FindName("ProtectionStateText")).Foreground = (Brush)resources["StatusErrorBrush"];
            ((Border)grid.FindName("ProtectionStateBorder")).Background = (Brush)resources["StatusErrorBackgroundBrush"];
            ((TextBlock)grid.FindName("UpdateStatusText")).Text = "已启用自动检查更新";
            var policy = (ComboBox)grid.FindName("WebRtcPolicyCombo");
            var policyTitle = WebRtcPolicies.DisplayName(WebRtcPolicies.Proxy);
            policy.ItemsSource = new[] { new { Label = policyTitle, Key = WebRtcPolicies.Proxy } };
            policy.SelectedIndex = 0;
            var mini = XElement.Load(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "MiniStatusWindow.xaml"));
            var miniRoot = mini.Element(wpf + "Border")!;
            miniRoot.Add(new XAttribute(XNamespace.Xmlns + "x", mini.GetNamespaceOfPrefix("x")!));
            miniRoot.Attribute("MouseLeftButtonDown")!.Remove();
            miniRoot.Descendants().Attributes("Click").Remove();
            var panel = (Border)ParseAppXaml(miniRoot);
            var miniSize = new Size((double)mini.Attribute("Width")!, (double)mini.Attribute("Height")!);
            panel.Measure(miniSize);
            panel.Arrange(new Rect(miniSize));
            panel.UpdateLayout();
            var open = (Button)panel.FindName("OpenButton");
            var last = (TextBlock)panel.FindName("LastCheckText");
            if (open.ActualHeight < 24 || open.ActualWidth > 100 || last.TranslatePoint(new Point(0, last.ActualHeight), panel).Y > miniSize.Height)
                failures.Add("小窗面板按钮尺寸或布局异常");
            foreach (var size in new[] { new Size(904, 601), new Size(1224, 791), new Size(1584, 900) })
            {
                tabs.SelectedItem = home;
                grid.Measure(size);
                grid.Arrange(new Rect(size));
                grid.UpdateLayout();
                foreach (var (title, steps, left, right) in new[]
                {
                    ("正在准备检查", "点击“立即完整检查”开始，异常时这里会直接给出处理建议。", "查看全部检查", "立即完整检查"),
                    ("保护已阻断", "排除异常后，点击“检查并解除阻断”，通过复查后再启动 Claude。", "查看原因", "检查并解除阻断"),
                    ("发现 6 项需要处理", "先查看异常详情，按建议修复后点击“立即复查”。", "立即复查", "查看异常")
                })
                {
                    actionTitle.Text = title;
                    actionMessage.Text = "HTTPS 可达性：claude.ai 403（拒绝访问），其余域名检测通过。";
                    actionSteps.Text = steps;
                    secondary.Content = left;
                    primary.Content = right;
                    grid.UpdateLayout();
                    if (actionMessage.ActualWidth <= 0 || actionMessage.ToolTip as string != actionMessage.Text ||
                        actionSteps.TextWrapping != TextWrapping.Wrap || actionSteps.ToolTip is not null ||
                        new[] { actionTitle, actionMessage, actionSteps }.Any(text =>
                            text.TranslatePoint(new Point(text.ActualWidth, 0), secondary).X > 0) ||
                        actionSteps.TranslatePoint(new Point(0, actionSteps.ActualHeight), actionCard).Y > actionCard.ActualHeight ||
                        primary.TranslatePoint(new Point(primary.ActualWidth, 0), actionCard).X > actionCard.ActualWidth ||
                        actionCard.TranslatePoint(new Point(0, actionCard.ActualHeight), homeWfp).Y > 0)
                        failures.Add($"{size} 下首页“{title}”的提示文字与操作按钮重叠或被裁切");
                }
                var homeHighlight = (Border)home.Template.FindName("TabSelection", home);
                if (!WaitForRender(() => homeHighlight.Opacity == 1)) failures.Add($"{size} 下首页缺少选中背景");
                var homeWfpWidth = homeWfp.ActualWidth;
                if (!homeWfp.IsEnabled || homeWfpWidth < 75 || homeWfp.ActualHeight < 25 || homeWfpError.ActualWidth < 100 ||
                    homeWfp.TranslatePoint(new Point(homeWfpWidth, homeWfp.ActualHeight), dashboard).Y > dashboard.ActualHeight ||
                    homeWfpError.TranslatePoint(new Point(homeWfpError.ActualWidth, 0), homeWfp).X > 0)
                    failures.Add($"{size} 下首页 WFP 操作或错误信息被遮挡");
                ButtonVisuals.SetIsBusy(homeWfp, true);
                grid.UpdateLayout();
                if (homeWfp.IsEnabled || homeWfp.ActualWidth != homeWfpWidth || ButtonVisuals.GetIcon(homeWfp) is null ||
                    ((FrameworkElement)homeWfp.Template.FindName("Spinner", homeWfp)).Visibility != Visibility.Visible)
                    failures.Add($"{size} 下启用 WFP 时应显示加载状态并防止重复点击");
                ButtonVisuals.SetIsBusy(homeWfp, false);
                var primaryWidth = primary.ActualWidth;
                ButtonVisuals.SetIsBusy(primary, true);
                grid.UpdateLayout();
                if (primary.ActualWidth != primaryWidth || ((ContentPresenter)primary.Template.FindName("Label", primary)).Visibility != Visibility.Hidden)
                    failures.Add($"{size} 下纯文字按钮的加载状态挤占了其他按钮的位置");
                ButtonVisuals.SetIsBusy(primary, false);
                var face = (Grid)checkButton.Template.FindName("Face", checkButton);
                var tint = (Border)checkButton.Template.FindName("Tint", checkButton);
                if (!VisualStateManager.GoToState(checkButton, "MouseOver", true) || !WaitForRender(() => tint.Opacity > 0))
                    failures.Add($"{size} 下检查按钮未显示悬停状态");
                if (!VisualStateManager.GoToState(checkButton, "Pressed", true) || !WaitForRender(() => ((ScaleTransform)face.RenderTransform).ScaleX == 0.97))
                    failures.Add($"{size} 下检查按钮按下时没有缩小");
                if (!VisualStateManager.GoToState(checkButton, "Normal", true) ||
                    !WaitForRender(() => ((ScaleTransform)face.RenderTransform).ScaleX == 1 && tint.Opacity == 0))
                    failures.Add($"{size} 下松开检查按钮后未恢复");
                checkButton.IsEnabled = false;
                ButtonVisuals.SetIsBusy(checkButton, true);
                var spinner = (FrameworkElement)checkButton.Template.FindName("Spinner", checkButton);
                if (spinner.Visibility != Visibility.Visible) failures.Add("检查按钮没有显示加载状态");
                if (ControlMotion.Enabled && !WaitForRender(() => ((RotateTransform)spinner.RenderTransform).Angle > 0))
                    failures.Add($"{size} 下加载图标没有旋转");
                ButtonVisuals.SetIsBusy(checkButton, false);
                if (spinner.Visibility != Visibility.Collapsed || !WaitForRender(() => !spinner.RenderTransform.HasAnimatedProperties))
                    failures.Add("检查完成后未停止加载动画并恢复图标");
                checkButton.ClearValue(UIElement.IsEnabledProperty);
                var tiles = Children<Button>(groups).ToArray();
                var httpsTile = tiles.Single(button => button.Tag as string == ClaudeDamnCheckIds.ClaudeDomains);
                if (!Children<TextBlock>(httpsTile).Any(block => block.Text == "403" && block.ActualWidth >= 20) ||
                    httpsTile.ToolTip?.ToString()?.Contains("claude.ai 403") != true)
                    failures.Add($"{size} 下首页 HTTPS 应能看见异常码，且悬停可查看对应主机");
                if (tiles.Length != items.Length || tiles.Any(button => button.ActualHeight < 25 || button.ActualWidth < 160 ||
                    button.TranslatePoint(new Point(0, button.ActualHeight), dashboard).Y > dashboard.ActualHeight + 0.5 ||
                    button.Tag is not string id || !items.Any(item => item.Id == id && button.IsEnabled == item.HasResult)))
                    failures.Add($"{size} 下首页检测项缺失或不可点击");
                if (tabs.TabStripPlacement != Dock.Left || tabs.Items.Count != 5 ||
                    tabs.Items.Cast<TabItem>().Any(tab => tab.ActualHeight < 32 ||
                        tab.TranslatePoint(new Point(tab.ActualWidth, 0), grid).X > grid.ColumnDefinitions[0].ActualWidth))
                    failures.Add($"{size} 下侧边导航不可用");
                if (strip.Items.Count != 4 || !Children<TextBlock>(strip).Any(block => block.Text == "50%") ||
                    !Children<TextBlock>(strip).Any(block => block.Text == "IP 质量") ||
                    !Children<Border>(strip).Any(border => border.BorderThickness.Left > 0 && border.ActualHeight >= 25) ||
                    ((ItemsControl)grid.FindName("StatusCounts")).Items.Count != 5 ||
                    ((TextBlock)grid.FindName("PassRateText")).Text != complete.PassRate)
                    failures.Add($"{size} 下未显示各状态数量、通过率和网络指标");
                var counters = Children<Button>((ItemsControl)grid.FindName("StatusCounts")).ToArray();
                if (counters.Length != 5 || counters.Any(button => button.Tag is not CheckFilter filter ||
                    button.ActualWidth < 46 || !button.IsEnabled || button.DataContext is not DashboardView.Counter counter ||
                    dashboardSnapshot.SelectRows(filter, null).Rows.Count != counter.Count))
                    failures.Add($"{size} 下状态计数按钮应能打开对应的检测结果");
                if (Children<Button>(strip).Count(button => button.IsEnabled && button.Tag is string id &&
                    items.Any(item => item.Id == id)) != 4)
                    failures.Add($"{size} 下网络指标应直接定位到相关检测项");
                tabs.SelectedItem = details;
                var banner = (Border)grid.FindName("TripBanner");
                var summaryText = (TextBlock)grid.FindName("TripSummary");
                var reasonPanel = (StackPanel)grid.FindName("TripDetails");
                var reasonText = (TextBlock)grid.FindName("TripReasonText");
                var reasonButton = Children<Button>(banner).Single();
                summaryText.Text = "Claude 保护 · 12-20 14:30:00　中断原因：路由变化，无法继续确认 Claude 使用指定出口";
                reasonText.Text = string.Join("\n", Enumerable.Repeat(summaryText.Text, 48));
                banner.Visibility = reasonPanel.Visibility = Visibility.Visible;
                var evidenceTabs = (TabControl)grid.FindName("EvidenceTabs");
                evidenceTabs.SelectedItem = grid.FindName("EvidenceLiveTab");
                grid.UpdateLayout();
                if (summaryText.ActualWidth < 200 || reasonButton.ActualWidth < 80 ||
                    summaryText.TranslatePoint(new Point(summaryText.ActualWidth, 0), reasonButton).X > 0 ||
                    banner.TranslatePoint(new Point(0, banner.ActualHeight), checkButton).Y > 0)
                    failures.Add($"{size} 下中断摘要或查看完整原因按钮被遮挡");
                if (udpStatus.ActualHeight == 0 || webRtcStatus.ActualHeight == 0 ||
                    webRtcStatus.TranslatePoint(new Point(), udpStatus).Y < udpStatus.ActualHeight)
                    failures.Add($"{size} 下 Claude UDP 阻断和 WebRTC 检测状态应分行显示");
                if (((TextBox)grid.FindName("NetworkHistoryBox")).ActualWidth < 100 ||
                    ((ComboBox)grid.FindName("HistoryRangeBox")).Items.Count != 3 ||
                    ((TextBlock)grid.FindName("WfpDetailText")).ActualWidth < 100)
                    failures.Add($"{size} 下实时证据中的网络历史或 WFP 状态不可用");
                evidenceTabs.SelectedItem = grid.FindName("EvidenceDetailTab");
                grid.UpdateLayout();
                var scroll = (ScrollViewer)grid.FindName("EvidenceScroll");
                if (reasonText.ActualWidth < 100 || reasonText.TextWrapping != TextWrapping.Wrap ||
                    reasonText.TranslatePoint(new Point(), scroll).Y >= scroll.ActualHeight ||
                    reasonText.TranslatePoint(new Point(0, reasonText.ActualHeight), evidenceBox).Y > 0 || scroll.ScrollableHeight <= 0)
                    failures.Add($"{size} 下中断原因应位于当前项详情顶部，长原因可滚动查看");
                banner.Visibility = reasonPanel.Visibility = Visibility.Collapsed;
                list.ScrollIntoView(httpsRow);
                grid.UpdateLayout();
                if (!Children<TextBlock>(list).Any(block => block.Text == httpsRow.Reading &&
                    block.TextWrapping == TextWrapping.Wrap && block.ActualWidth > 50) ||
                    evidenceBox.VerticalContentAlignment != VerticalAlignment.Top || evidenceBox.ActualHeight < 82)
                    failures.Add($"{size} 下 HTTPS 原因应能换行，详情应从顶部显示");
                list.ScrollIntoView(dashboardSnapshot.Rows[0]);
                grid.UpdateLayout();
                if (((TextBlock)grid.FindName("RoutingScopeText")).ActualWidth < 100)
                    failures.Add($"{size} 下保护范围不可用");
                var detailsHighlight = (Border)details.Template.FindName("TabSelection", details);
                if (!WaitForRender(() => homeHighlight.Opacity == 0 && detailsHighlight.Opacity == 1))
                    failures.Add($"{size} 下侧栏选中背景未随页面切换");
                var segments = Children<ListBoxItem>(filters).ToArray();
                if (segments.Length != CheckFilter.Options.Count || segments.Any(segment =>
                    segment.ActualHeight < 24 || segment.ActualWidth < 40 ||
                    segment.TranslatePoint(new Point(segment.ActualWidth, 0), filters).X > filters.ActualWidth + 0.5))
                    failures.Add($"{size} 下分段筛选项缺失或被裁切");
                filters.SelectedItem = CheckFilter.Issues;
                grid.UpdateLayout();
                var selectedSegment = (ListBoxItem)filters.ItemContainerGenerator.ContainerFromItem(CheckFilter.Issues);
                var highlight = (Border)selectedSegment.Template.FindName("Selection", selectedSegment);
                if (!WaitForRender(() => highlight.Opacity == 1)) failures.Add($"{size} 下选中的筛选项未高亮");
                filters.SelectedItem = CheckFilter.All;
                if (!WaitForRender(() => highlight.Opacity == 0)) failures.Add($"{size} 下旧的筛选项仍然高亮");
                var toggle = (CheckBox)grid.FindName("IgnoreWebRtcCheckBox");
                var thumb = (FrameworkElement)toggle.Template.FindName("Thumb", toggle);
                toggle.IsChecked = true;
                if (!WaitForRender(() => ((TranslateTransform)thumb.RenderTransform).X == 13))
                    failures.Add($"{size} 下开启时滑块没有移至右侧");
                toggle.IsChecked = false;
                if (!WaitForRender(() => ((TranslateTransform)thumb.RenderTransform).X == 0))
                    failures.Add($"{size} 下关闭时滑块没有返回左侧");
                var buttons = Children<Button>(list).Where(button => button.Content?.ToString() == "复检").ToArray();
                if (buttons.Length == 0 || buttons.Any(button => button.TranslatePoint(new Point(button.ActualWidth, 0), list).X > list.ActualWidth + 0.5))
                    failures.Add($"{size} 下复检按钮不可见或超出列表");
                if (buttons.Length > 0)
                {
                    var retest = buttons[0];
                    var width = retest.ActualWidth;
                    ButtonVisuals.SetIsBusy(retest, true);
                    grid.UpdateLayout();
                    if (retest.IsEnabled || retest.ActualWidth != width || ButtonVisuals.GetIcon(retest) is null)
                        failures.Add($"{size} 下复检时应保留按钮宽度并禁用重复点击");
                    ButtonVisuals.SetIsBusy(retest, false);
                    if (!retest.IsEnabled) failures.Add("复检完成后按钮仍被禁用");
                }
                foreach (var button in new[] { "CheckButton", "RecoverButton", "BtnLaunchClaude", "BtnCopyEvidence" })
                {
                    var control = (Button)grid.FindName(button);
                    var end = control.TranslatePoint(new Point(control.ActualWidth, control.ActualHeight), grid);
                    if (control.ActualWidth < 24 || end.X > grid.ActualWidth + 0.5 || end.Y > grid.ActualHeight + 0.5)
                        failures.Add($"{size} 下 {button} 被裁切，末端 {end.X:R}, {end.Y:R}，容器 {grid.ActualWidth:R}, {grid.ActualHeight:R}");
                }
                tabs.SelectedItem = grid.FindName("AccountsTab");
                grid.UpdateLayout();
                if (((Button)grid.FindName("BtnRefreshAccounts")).ActualWidth < 70)
                    failures.Add($"{size} 下刷新槽位按钮被裁切");
                tabs.SelectedItem = grid.FindName("SettingsTab");
                grid.UpdateLayout();
                if (grid.FindName("BtnVerifyTelemetry") is not Button { Tag: ClaudeDamnCheckIds.LiveRoutes, ActualWidth: > 40 } ||
                    grid.FindName("TelemetryCheckBox") is not CheckBox { ActualHeight: > 0, ToolTip: not null } ||
                    grid.FindName("TelemetryStatusText") is not TextBlock { ActualHeight: > 0, TextWrapping: TextWrapping.Wrap })
                    failures.Add($"{size} 下桌面遥测开关、复检入口或核验结果未正确显示");
                if (!Children<TextBlock>(policy).Any(text => text.Text == policyTitle) ||
                    policy.ToolTip?.ToString()?.Contains(policyTitle) != true)
                    failures.Add($"{size} 下未显示下拉框中的完整选项名称");
                var disclosure = Children<Expander>(grid).Single();
                var domainList = (TextBlock)grid.FindName("DomainListText");
                var disclosureButton = Children<System.Windows.Controls.Primitives.ToggleButton>(disclosure).Single();
                disclosureButton.IsChecked = true;
                grid.UpdateLayout();
                if (!disclosure.IsExpanded || domainList.ActualHeight <= 0)
                    failures.Add($"{size} 下域名清单无法展开");
                disclosureButton.IsChecked = false;
                if (disclosure.IsExpanded) failures.Add($"{size} 下域名清单无法收起");
                var settingsScroll = (ScrollViewer)grid.FindName("SettingsScroll");
                var saveButton = (Button)grid.FindName("BtnSaveSettings");
                settingsScroll.ScrollToTop();
                grid.UpdateLayout();
                if (saveButton.TranslatePoint(new Point(0, saveButton.ActualHeight), grid).Y > grid.ActualHeight + 0.5 ||
                    saveButton.TranslatePoint(new Point(), settingsScroll).Y < settingsScroll.ActualHeight)
                    failures.Add($"{size} 下保存设置栏应固定在设置页底部，滚动到顶部时仍可见");
                if (((Button)grid.FindName("BtnSaveSettings")).ActualWidth < 120 ||
                    ((Button)grid.FindName("BtnPreviousSettings")).ActualWidth < 70 ||
                    ((Button)grid.FindName("BtnPreviewDraft")).ActualWidth < 120 ||
                    ((TextBox)grid.FindName("ClaudeDomainsBox")).ActualWidth < 50 ||
                    ((TextBox)grid.FindName("RoutingKeyBox")).ActualWidth < 100 ||
                    ((TextBox)grid.FindName("ClashProxyGroupBox")).ActualWidth < 50)
                    failures.Add($"{size} 下防护设置控件宽度不足");
                tabs.SelectedItem = grid.FindName("ToolsTab");
                grid.UpdateLayout();
                var tools = (ScrollViewer)grid.FindName("ToolScroll");
                var toolButtons = Children<Button>(tools).ToArray();
                if (toolButtons.Length != 17)
                    failures.Add($"{size} 下维护工具应包含 17 个操作按钮，实际为 {toolButtons.Length} 个");
                foreach (var button in toolButtons)
                {
                    if (button.ToolTip is not string tip || string.IsNullOrWhiteSpace(tip) ||
                        tip == button.Content?.ToString() || !ToolTipService.GetShowOnDisabled(button))
                        failures.Add($"维护工具“{button.Content}”缺少可在禁用时查看的操作提示");
                }
                var actions = toolButtons.Where(button => button.Style == resources["ToolActionStyle"]).ToArray();
                if (actions.Length != 13 ||
                    actions.Any(button => ButtonVisuals.GetIcon(button) is null ||
                    Children<ContentPresenter>(button).Any(presenter =>
                        presenter.TranslatePoint(new Point(presenter.ActualWidth, 0), button).X > button.ActualWidth + 0.5)))
                    failures.Add($"{size} 下维护工具的图标或操作名称缺失");
                var console = (TextBox)grid.FindName("ToolOutputTextBox");
                tools.ScrollToEnd();
                grid.UpdateLayout();
                var bottom = console.TranslatePoint(new Point(0, console.ActualHeight), tools).Y;
                if (console.ActualHeight < 36 || bottom > tools.ActualHeight + 0.5)
                    failures.Add($"{size} 下维护工具的输出区域不可读，高度 {console.ActualHeight}，底部 {bottom}，可见高度 {tools.ActualHeight}");
                tabs.SelectedItem = details;
                grid.UpdateLayout();
            }
            var brushNames = new[] { "Ok", "Warn", "Error", "Unknown", "Skip" };
            for (var index = 0; index < mixed.Length; index++)
            {
                var badge = Children<TextBlock>(list).First(block => block.Text == mixed[index].StatusLabel);
                var key = "Status" + brushNames[index];
                if (badge.Foreground != resources[key + "Brush"] || badge.Parent is not Border border ||
                    border.Background != resources[key + "BackgroundBrush"])
                    failures.Add($"{mixed[index].StatusLabel} 的前景或背景未应用对应状态颜色");
            }
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static bool WaitForRender(Func<bool> ready)
    {
        if (ready()) return true;
        var frame = new DispatcherFrame();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (ready() || elapsed.ElapsedMilliseconds > 1500) frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return ready();
    }

    private static IEnumerable<Target> Children<Target>(DependencyObject parent) where Target : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is Target match) yield return match;
            foreach (var descendant in Children<Target>(child)) yield return descendant;
        }
    }
}
