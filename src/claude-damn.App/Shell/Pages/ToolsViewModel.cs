using System.ComponentModel;
using System.IO;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Controls;

namespace ClaudeDamn.App.Shell.Pages;

/// <summary>What running a tool can do to the machine.</summary>
internal enum ToolRisk
{
    /// <summary>Only reads.</summary>
    ReadOnly,

    /// <summary>Changes system or proxy settings.</summary>
    Changes,

    /// <summary>May drop the network, restart the proxy or close Claude.</summary>
    Disruptive
}

/// <summary>One maintenance tool: what it does, what it risks, and how to run it.</summary>
internal sealed partial class ToolItem : ObservableObject
{
    public ToolItem(string key, string title, string description, SymbolRegular icon, ToolRisk risk, Func<Task> run,
        string? confirm = null, string actionText = "运行")
    {
        Key = key;
        Title = title;
        Description = description;
        Icon = icon;
        Risk = risk;
        Run = run;
        Confirm = confirm;
        ActionText = actionText;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public SymbolRegular Icon { get; }
    public ToolRisk Risk { get; }
    public bool ShowRisk => Risk != ToolRisk.ReadOnly;
    public Func<Task> Run { get; }

    /// <summary>Consequences shown before running; null runs without asking.</summary>
    public string? Confirm { get; }

    public string ActionText { get; }

    public string RiskText => Risk switch
    {
        ToolRisk.ReadOnly => "只读",
        ToolRisk.Changes => "修改设置",
        _ => "可能中断"
    };

    public Tone RiskTone => Risk switch
    {
        ToolRisk.ReadOnly => Tone.Neutral,
        ToolRisk.Changes => Tone.Warn,
        _ => Tone.Error
    };

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _canRun = true;
}

internal enum ToolArea { Diagnostics, Routes, Privacy, Plugins, Maintenance }
internal sealed partial class ToolTab(ToolArea area, string title, string hint) : ObservableObject
{
    public ToolArea Area { get; } = area;
    public string Title { get; } = title;
    public string Hint { get; } = hint;
    [ObservableProperty] private bool _isSelected = area == ToolArea.Diagnostics;
}
internal sealed record ToolGroup(ToolArea Area, string Title, IReadOnlyList<ToolItem> Tools);
internal sealed record PluginRow(string Id, string Detail, ToolItem Action, bool Locked);

/// <summary>The tools page: grouped tools, those that take input, and the output panel.</summary>
internal sealed partial class ToolsViewModel : ObservableObject, IDisposable
{
    public const string DefaultRouteHost = "claude.ai";
    public const string DefaultBrowserUrl = "https://browserleaks.com/webrtc";
    public const string DefaultProxyUrl = "http://127.0.0.1:7897";

    public IReadOnlyList<ToolTab> Tabs { get; } =
    [
        new(ToolArea.Diagnostics, "体检与记录", "先查看阻断原因，或检查本机程序并导出诊断包。"),
        new(ToolArea.Routes, "线路测试", "查询网站走哪条线路，或测试浏览器和代理的实际连接。"),
        new(ToolArea.Privacy, "隐私保护", "检查 Desktop 和 Claude Code 的隐私设置，管理工具调用监控。"),
        new(ToolArea.Plugins, "插件管理", "查看和管理已有插件。只有确认后才会更改开关。"),
        new(ToolArea.Maintenance, "修复与维护", "部分操作会更改系统设置或中断网络，执行前会提示影响。")
    ];
    public ToolTab CurrentTab => Tabs.First(tab => tab.IsSelected);
    public bool IsRoutes => CurrentTab.Area == ToolArea.Routes;
    public bool IsPrivacy => CurrentTab.Area == ToolArea.Privacy;
    public bool IsPluginTab => CurrentTab.Area == ToolArea.Plugins;
    public ToolItem PluginTool { get; }
    public IReadOnlyList<ToolItem> PrivacyModes { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsModeUnset), nameof(ModeHint))] private ToolItem? _pendingMode;
    public bool IsModeUnset => PendingMode == null;
    public string ModeHint => PendingMode?.Description ?? "选择模式并确认，重启 Claude Code 会话后生效。";
    private readonly ProtectionCoordinator _coordinator;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<string?> _pickProxyConfig;
    private readonly Func<string?> _pickExportFile;
    private readonly Func<string?> _pickPrivacyFile;
    private readonly Func<DesktopPrivacyAudit> _scanDesktop;
    private readonly CodePrivacy _codePrivacy;
    private readonly PluginPreferences _plugins;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlugins))]
    private IReadOnlyList<PluginRow> _pluginRows = [];
    [ObservableProperty] private string _pluginNotice = "";
    public bool HasPlugins => PluginRows.Count > 0;
    [ObservableProperty] private IReadOnlyList<ToolItem> _codeActions = [];
    private readonly string _baseline;
    [ObservableProperty] private DesktopPrivacyAudit? _desktopReport;
    [ObservableProperty] private string _privacyHint = "";
    public bool HasDesktopReport => DesktopReport != null;
    partial void OnDesktopReportChanged(DesktopPrivacyAudit? value)
    {
        PrivacyHint = "";
        OnPropertyChanged(nameof(HasDesktopReport));
    }
    private readonly IReadOnlyList<ToolGroup> _groups;
    private ToolItem? _running;
    private ToolItem? _silent;

    [ObservableProperty] private string _output = string.Empty;
    [ObservableProperty] private string _outputTitle = "输出";
    [ObservableProperty] private string _outputTime = string.Empty;
    [ObservableProperty] private string _routeHost = DefaultRouteHost;
    [ObservableProperty] private string _browserUrl = DefaultBrowserUrl;
    [ObservableProperty] private string _proxyUrl = DefaultProxyUrl;
    [ObservableProperty] private string _copyHint = string.Empty;

    /// <param name="confirm">Asks before a tool that changes the system (title, consequences).</param>
    /// <param name="pickProxyConfig">Chooses a JSON proxy config file; null when cancelled.</param>
    /// <param name="pickExportFile">Chooses where to save the diagnostics ZIP; null when cancelled.</param>
    public ToolsViewModel(ProtectionCoordinator coordinator, Func<string, string, bool> confirm,
        Func<string?> pickProxyConfig, Func<string?> pickExportFile, Func<string?> pickPrivacyFile,
        Func<DesktopPrivacyAudit>? scanDesktop = null, CodePrivacy? codePrivacy = null, PluginPreferences? plugins = null)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _pickProxyConfig = pickProxyConfig;
        _pickExportFile = pickExportFile;
        _pickPrivacyFile = pickPrivacyFile;
        _baseline = DesktopPrivacyAudit.BaselinePath(coordinator.ConfigStore);
        _scanDesktop = scanDesktop ?? (() => DesktopPrivacyAudit.Check(coordinator.ConfigStore));
        _codePrivacy = codePrivacy ?? new CodePrivacy();
        _plugins = plugins ?? new PluginPreferences();

        RouteTool = new ToolItem("route-query", "线路查询",
            "查看一个网站在 Clash 里命中的规则和所走的节点，以及独立网关会不会拒绝它。不访问该网站。",
            SymbolRegular.BranchFork24, ToolRisk.ReadOnly, () => _coordinator.QueryRouteAsync(RouteHost), actionText: "查询");
        BrowserTool = new ToolItem("safe-browser", "一次性安全隔离浏览器",
            "核对网站看到的出口 IP、DNS 和 WebRTC。独立网关开启时走网关，普通模式需要先开启代理和 TUN。不加载扩展，关闭窗口后自动删除临时配置。",
            SymbolRegular.Globe24, ToolRisk.ReadOnly, () => _coordinator.OpenSafeBrowserAsync(BrowserUrl), actionText: "安全打开");
        ProxyTool = new ToolItem("diagnose-proxy", "独立代理传输诊断",
            "测试指定的代理能不能连上 Claude，不改系统代理。支持 http、https、socks5、socks5h（需显式端口），或含 proxy_url 的 JSON 配置文件。",
            SymbolRegular.PlugConnected24, ToolRisk.ReadOnly, () => _coordinator.DiagnoseProxyAsync(ProxyUrl), actionText: "运行诊断");

        const string scope = "将修改默认和现有 T3 专用目录的 Claude Code 用户设置，重启会话后生效。请使用支持命令钩子的新版 Claude Code。";
        const string guard = "只匹配支持的工具参数。疑似含凭据的部分成功返回会请求遮盖。执行前检查失败时可能阻止普通调用。";
        PluginTool = new("plugins", "插件管理", "重新读取 Claude Code 和 LiteLoaderCC 的插件开关。",
            SymbolRegular.PlugConnected24, ToolRisk.ReadOnly, () => ShowPluginsAsync(), actionText: "刷新");
        PrivacyModes =
        [
            new("privacy-monitor", "仅提醒", "在 Claude Code 使用工具和返回结果时提示隐私线索，不改变执行权限。",
                SymbolRegular.ShieldTask24, ToolRisk.Changes, () => coordinator.PrivacyGuardAsync("monitor"),
                scope + "\n\n切换到仅提醒会停止逐次确认和直接拦截。继续吗？", "启用"),
            new("privacy-ask", "逐次确认", "匹配到凭据、语音库、在线配音、代理、设备或本机服务等敏感操作时，请求 Claude Code 先询问你。",
                SymbolRegular.ShieldLock24, ToolRisk.Changes, () => coordinator.PrivacyGuardAsync("ask"),
                scope + "\n\n" + guard + "\n\n切换到逐次确认吗？", "启用"),
            new("privacy-block", "直接拦截", "执行前拒绝匹配到的敏感操作，可能影响配音、开发和本机服务调用。普通用户路径仅提醒。",
                SymbolRegular.ShieldLock24, ToolRisk.Changes, () => coordinator.PrivacyGuardAsync("block"),
                scope + "\n\n" + guard + "\n\n切换到直接拦截吗？", "启用"),
            new("privacy-off", "关闭实时监控", "移除本程序的隐私钩子，保留其他钩子和手动审计功能。",
                SymbolRegular.ShieldDismiss24, ToolRisk.Changes, () => coordinator.PrivacyGuardAsync("off"),
                "将移除默认和现有 T3 专用目录中本程序的隐私钩子。重启会话后生效。继续吗？", "关闭")
        ];
        _groups =
        [
            new(ToolArea.Diagnostics, "连接记录",
            [
                new("block-history", "阻断记录",
                    "列出近 7 天每次阻断的时间、原因和相关程序。解除阻断后仍可查看。",
                    SymbolRegular.History24, ToolRisk.ReadOnly, coordinator.ShowBlockHistoryAsync, actionText: "查看"),
                new("direct-attempts", "直连拦截记录",
                    "列出 WFP 拒绝事件。巡检发现的已建立 TCP 连接请查看阻断记录。",
                    SymbolRegular.ShieldTask24, ToolRisk.ReadOnly, coordinator.ShowDirectAttemptsAsync, actionText: "查看")
            ]),
            new(ToolArea.Diagnostics, "体检与导出",
            [
                new("cli-info", "CLI 体检",
                    "查看已安装的 Claude Code 版本、终端实际使用的版本和受保护的进程。",
                    SymbolRegular.WindowConsole20, ToolRisk.ReadOnly, coordinator.CliInfoAsync, actionText: "体检"),
                new("t3-check", "T3 Code 体检",
                    "首页显示「待配置」或「未登录」时，逐项查看 Claude 提供方哪里不对。",
                    SymbolRegular.ClipboardTaskListLtr24, ToolRisk.ReadOnly, coordinator.CheckT3Async, actionText: "体检"),
                new("export-diagnostics", "导出脱敏诊断包",
                    "将配置、检查结果和日志打包为 ZIP。分享前请核对内容。",
                    SymbolRegular.ArrowDownload24, ToolRisk.ReadOnly, ExportDiagnosticsAsync, actionText: "导出")
            ]),
            new(ToolArea.Privacy, "隐私检查",
            [
                new("desktop-privacy", "Desktop 隐私检查",
                    "检查设备组件和代理冲突，比较版本变化或导出脱敏报告。",
                    SymbolRegular.ShieldTask24, ToolRisk.ReadOnly, ScanDesktopAsync, actionText: "检查"),
                new("code-privacy", "Claude Code 隐私",
                    "核对用量统计和错误上报，管理调查、反馈和非必要联网。",
                    SymbolRegular.ShieldLock24, ToolRisk.ReadOnly, () => ShowCodePrivacyAsync(), actionText: "查看"),
                new("session-audit", "本地隐私审计",
                    "在本机扫描最近 24 小时的 Claude Code 和 T3 会话，查找工具调用中的隐私线索。",
                    SymbolRegular.ShieldLock24, ToolRisk.ReadOnly, coordinator.ShowPrivacyAuditAsync, actionText: "扫描")
            ]),
            new(ToolArea.Privacy, "实时隐私监控",
            [
                new("privacy-status", "配置与最近提醒", "查看当前配置和本次运行收到的脱敏提醒。",
                    SymbolRegular.History24, ToolRisk.ReadOnly, () => coordinator.PrivacyGuardAsync("status"), actionText: "查看")
            ]),
            new(ToolArea.Maintenance, "环境与程序",
            [
                new("one-click-fix", "一键修复环境",
                    "刷新 DNS，按需同步时区、禁用旁路网卡的 IPv6 并修复规则。",
                    SymbolRegular.Wrench24, ToolRisk.Disruptive, coordinator.OneClickFixAsync,
                    "将刷新 DNS，按需同步时区、禁用旁路网卡的 IPv6 并修复 Clash 规则。\n\n修复可能重启 Clash Verge 或关闭 Claude。请先保存工作。\n\n现在修复吗？", "修复"),
                new("reconnect-helper", "启动 / 重连助手",
                    "助手离线时使用，按 Windows 提示授予管理员权限。已开启 TCP-only 时重连可能关闭 Claude。",
                    SymbolRegular.PlugConnected24, ToolRisk.Disruptive, coordinator.ReconnectHelperAsync,
                    "将连接管理员助手。助手没有运行时，Windows 会请求管理员权限。\n\n如果已开启 TCP-only，正在运行的 Claude 会被关闭，请先保存工作。现在连接吗？", "连接"),
                new("adapt-region", "重新适配出口地区",
                    "换到其他国家的节点后使用：保存新的目标国家和地区格式，并调整 Windows 时区和区域格式。",
                    SymbolRegular.Earth24, ToolRisk.Changes, coordinator.AdaptRegionAsync,
                    "将按当前出口保存新的目标国家和地区格式，并修改 Windows 时区和当前用户的区域格式。\n\n请先确认当前出口正确。继续吗？", "适配"),
                new("update-t3", "更新 T3 Code 专用 Claude",
                    "专用程序不会自动更新。从本机安装的 Claude Code 复制新版本，并核验 Anthropic 签名。",
                    SymbolRegular.ArrowCircleUp24, ToolRisk.Changes, coordinator.UpdateT3CopyAsync,
                    "将从本机安装的 Claude Code 复制新版本，替换 T3 Code 专用程序。账号和会话记录不变。\n\n请先退出 T3 Code。现在更新吗？", "更新")
            ]),
            new(ToolArea.Maintenance, "代理规则与 WFP",
            [
                new("write-clash-rules", "修复 Clash 置顶规则",
                    "规则模式下修复置顶规则，全局模式下同步桌面遥测 DNS 配置。",
                    SymbolRegular.ArrowSync24, ToolRisk.Disruptive, coordinator.WriteClashRulesAsync,
                    "将修改 Clash Verge 扩展脚本：规则模式修复置顶规则，全局模式同步遥测 DNS。\n\n可能重启 Clash Verge 并短暂断网，规则影响共享此配置的其他应用。请先退出 Claude。\n\n现在修复吗？", "修复"),
                new("enable-wfp", "启用 / 刷新 WFP 锁",
                    "把出站锁绑定到当前 TUN 网卡。先开启 TUN。",
                    SymbolRegular.ShieldLock24, ToolRisk.Disruptive, coordinator.EnableWfpAsync,
                    "将把 Claude 的 WFP 出站锁绑定到当前 TUN 网卡。\n\n启用或刷新时可能关闭正在运行的 Claude。请先保存工作。继续吗？", "启用"),
                new("disable-wfp", "移除 WFP 锁",
                    "立即移除 Claude 的内核出站锁，仅在需要解除 TUN 限制时使用。",
                    SymbolRegular.ShieldDismiss24, ToolRisk.Disruptive, coordinator.DisableWfpAsync,
                    "将立即移除 Claude 的 WFP 出站锁，Claude 不再被限制只能走 TUN 出站。\n\n严格模式下随后的复检可能触发阻断。确定移除吗？", "移除")
            ])
        ];

        coordinator.ToolOutput += Coordinator_ToolOutput;
        coordinator.State.PropertyChanged += State_PropertyChanged;
        RefreshAvailability();
    }

    private static bool Applies(string tool, ClaudeDamnConfig config) => tool switch
    {
        // The independent gateway refuses these or replaces what they set up.
        "one-click-fix" or "adapt-region" or "write-clash-rules" or "enable-wfp" or "disable-wfp" => !config.IndependentGatewayEnabled,
        // Only the independent gateway keeps this record.
        "direct-attempts" => config.IndependentGatewayEnabled,
        "t3-check" => config.ProtectCli,
        // Only this scope runs a copy of its own.
        "update-t3" => config is { ProtectCli: true, GatewayT3Only: true },
        _ => true
    };

    /// <summary>The tools that work in the current mode.</summary>
    public IReadOnlyList<ToolGroup> Groups =>
        _groups.Select(group => group with { Tools = group.Tools.Where(tool => Applies(tool.Key, _coordinator.State.Config)).ToArray() })
            .Where(group => group.Tools.Count > 0).ToArray();

    public IEnumerable<ToolGroup> VisibleGroups => Groups.Where(group => group.Area == CurrentTab.Area);

    // Results and their actions belong to the tab that produced them. Re-read plugin preferences on entry.
    private sealed record Result(string Title, string Text, string Time, DesktopPrivacyAudit? Report,
        string Hint, IReadOnlyList<ToolItem> Actions);
    private readonly Dictionary<ToolArea, Result> _results = [];
    private bool _startupChecked;
    private bool _disposed;

    // Keep startup reads independent of the active tool, its output and the launch gate.
    internal async Task CheckStartupPreferencesAsync()
    {
        bool Stopped() => _disposed || _coordinator.State.Exiting || _coordinator.ExitAllowed;
        if (_startupChecked || Stopped()) return;
        _startupChecked = true;
        var config = _coordinator.State.Config;
        DesktopPrivacyAudit? report;
        try { report = await Task.Run(_scanDesktop); }
        catch (Exception) { report = null; }
        if (Stopped()) return;

        if (config == _coordinator.State.Config)
        {
            var result = new Result("启动时的隐私检查",
                report?.Text ?? "无法完成 Desktop 隐私检查，请核对安装目录的读取权限。",
                DateTime.Now.ToString("HH:mm:ss"), report, "", []);
            if (!IsPrivacy) _results.TryAdd(ToolArea.Privacy, result);
            else if (!IsRunning && !HasOutput) ShowResult(result);
        }

        bool pluginIssue;
        try { pluginIssue = (await Task.Run(_plugins.Check)).HasReadIssues; }
        catch (Exception) { pluginIssue = true; }
        if (Stopped() || _coordinator.State.Blocked || _coordinator.State.CliBlocked) return;
        var privacyIssue = config == _coordinator.State.Config && (report == null || report.HasSettingsConflict);
        var message = (privacyIssue, pluginIssue) switch
        {
            (true, true) => "请在「诊断工具」中检查「隐私保护」和「插件管理」的提示。",
            (true, false) => "请在「诊断工具 → 隐私保护」查看启动检查结果。",
            (false, true) => "部分插件设置无法识别，请查看「诊断工具 → 插件管理」。",
            _ => null
        };
        if (message != null) _coordinator.Notifier?.Notify("启动检查需要关注", message, warning: true, timeoutMs: 6000);
    }

    private void ShowResult(Result saved)
    {
        DesktopReport = saved.Report;
        PrivacyHint = saved.Hint;
        CodeActions = saved.Actions;
        OutputTitle = saved.Title;
        OutputTime = saved.Time;
        Output = saved.Text;
        RefreshAvailability();
    }

    [RelayCommand]
    private async Task SelectTabAsync(ToolTab tab)
    {
        if (IsRunning || tab.IsSelected || !Tabs.Contains(tab)) return;
        var previous = CurrentTab;
        if (!IsPluginTab && HasOutput)
            _results[previous.Area] = new(OutputTitle, Output, OutputTime, DesktopReport, PrivacyHint, CodeActions);
        tab.IsSelected = true;
        previous.IsSelected = false;
        ClearOutput();
        PendingMode = null;
        OnPropertyChanged(nameof(CurrentTab));
        OnPropertyChanged(nameof(VisibleGroups));
        OnPropertyChanged(nameof(IsRoutes));
        OnPropertyChanged(nameof(IsPrivacy));
        OnPropertyChanged(nameof(IsPluginTab));
        if (_results.Remove(tab.Area, out var saved)) ShowResult(saved);
        if (IsPluginTab)
        {
            if (Idle) await RunToolAsync(PluginTool);
            else
            {
                OutputTitle = PluginTool.Title;
                Output = "当前操作完成后，点击「刷新」读取插件列表。";
            }
        }
    }

    public ToolItem RouteTool { get; }

    public ToolItem BrowserTool { get; }

    public ToolItem ProxyTool { get; }

    /// <summary>Every tool, including those the current mode hides.</summary>
    public IEnumerable<ToolItem> AllTools => _groups.SelectMany(group => group.Tools).Concat(PrivacyModes).Concat([RouteTool, BrowserTool, ProxyTool, PluginTool]);

    public bool HasOutput => Output.Length > 0;

    public bool IsRunning => _running is not null;
    public bool CanSwitchTabs => !IsRunning;

    partial void OnOutputChanged(string value)
    {
        OnPropertyChanged(nameof(HasOutput));
        CopyHint = string.Empty;
        CopyOutputCommand.NotifyCanExecuteChanged();
        ClearOutputCommand.NotifyCanExecuteChanged();
    }

    private bool Idle => !_coordinator.State.IsBusy && !_coordinator.State.Exiting && _running is null;

    private void RefreshAvailability()
    {
        var idle = Idle;
        foreach (var tool in AllTools.Concat(CodeActions).Concat(PluginRows.Select(row => row.Action))) tool.CanRun = idle;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanSwitchTabs));
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.IsBusy) or nameof(AppState.Exiting)) RefreshAvailability();
        else if (e.PropertyName == nameof(AppState.Config))
        {
            OnPropertyChanged(nameof(Groups));
            OnPropertyChanged(nameof(VisibleGroups));
        }
    }

    private void Coordinator_ToolOutput(ToolOutputEvent output)
    {
        DesktopReport = null;
        CodeActions = [];
        PluginRows = [];
        // The panel keeps the last result until the next tool has something to show.
        if (_silent is { } tool) (OutputTitle, Output, _silent) = (tool.Title, output.Text, null);
        else if (!output.Append || Output.Length == 0) Output = output.Text;
        else Output = Output + Environment.NewLine + output.Text;
        OutputTime = DateTime.Now.ToString("HH:mm:ss");
    }

    [RelayCommand]
    private async Task RunToolAsync(ToolItem? tool)
    {
        if (tool is null || !Idle) return;
        if (PrivacyModes.Contains(tool) && PendingMode != tool) return;
        if (tool.Confirm is { } consequences && !_confirm(tool.Title, consequences)) return;

        _running = _silent = tool;
        tool.IsRunning = true;
        RefreshAvailability();
        try
        {
            await tool.Run();
            if (tool == PendingMode) PendingMode = null;
        }
        finally
        {
            tool.IsRunning = false;
            _running = _silent = null;
            RefreshAvailability();
        }
    }

    [RelayCommand]
    private void PickProxyConfig()
    {
        if (_pickProxyConfig() is { } file) ProxyUrl = file;
    }

    private Task ExportDiagnosticsAsync() =>
        _pickExportFile() is { } file ? _coordinator.ExportDiagnosticsAsync(file) : Task.CompletedTask;

    private async Task ShowPluginsAsync(PluginPreferences.Entry? change = null)
    {
        Coordinator_ToolOutput(new("正在读取插件配置…", false));
        OutputTitle = "插件管理";
        var notice = change == null ? "" : await Task.Run(() => _plugins.Toggle(change)) + "\n\n";
        var result = await Task.Run(_plugins.Check);
        PluginNotice = notice + result.Notice;
        PluginRows = result.Entries.Select(entry =>
        {
            var detail = string.Join(" · ", new[] { entry.Source, entry.Version, entry.Status }.Where(s => s.Length > 0));
            var label = entry.Enabled ? "停用插件" : "启用插件";
            var message = entry.Enabled ? "只修改此插件的开关，保留插件文件和设置。继续吗？"
                : "插件可以运行本地代码。仅启用你信任的插件。继续吗？";
            var action = new ToolItem(entry.Source + "/" + entry.Id, label, message, SymbolRegular.PlugConnected24,
                ToolRisk.Changes, () => ShowPluginsAsync(entry), entry.Source + " · " + entry.Id + "\n\n" + message, label);
            return new PluginRow(entry.Id, detail, action, entry.Locked);
        }).ToArray();
        Output = HasPlugins ? PluginNotice + "\n\n" + string.Join("\n", PluginRows.Select(r => r.Id + " · " + r.Detail))
            : PluginNotice;
    }

    private async Task ShowCodePrivacyAsync(CodePrivacyAction? change = null)
    {
        Coordinator_ToolOutput(new("正在核对 Claude Code 隐私设置…", false));
        OutputTitle = "Claude Code 隐私";
        var notice = "";
        try
        {
            if (change != null)
                notice = await Task.Run(() => _codePrivacy.Change(change))
                    ? "已更新用户设置。请重启 Claude Code 会话后核对。"
                    : "设置已变化，请核对最新状态后重试。";
            var result = await Task.Run(_codePrivacy.Check);
            CodeActions = result.Actions.Select(action => new ToolItem(action.Key, action.Label, action.Confirmation,
                SymbolRegular.ShieldLock24, ToolRisk.Changes, () => ShowCodePrivacyAsync(action),
                action.Confirmation, action.Label)).ToArray();
            Output = notice.Length == 0 ? result.Text : notice + "\n\n" + result.Text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Output = "无法完成隐私设置操作，请检查文件权限并重新查看。";
        }
    }

    private async Task ScanDesktopAsync()
    {
        Coordinator_ToolOutput(new("正在检查 Desktop 组件和本地标记…", false));
        try
        {
            var report = await Task.Run(_scanDesktop);
            DesktopReport = report;
            Output = report.Text;
        }
        catch (Exception) { Output = "无法完成 Desktop 隐私检查，请核对安装目录的读取权限。"; }
    }

    [RelayCommand]
    private async Task SavePrivacyBaselineAsync()
    {
        if (DesktopReport is not { CanSave: true } report ||
            !_confirm("保存对比基准", "在本机保存版本、组件元数据、标记、使用事件、隐私开关和其他代理的配置状态。不保存代理地址。替换原有基准吗？")) return;
        try
        {
            await Task.Run(() => report.SaveBaseline(_baseline));
            if (DesktopReport == report) PrivacyHint = "已保存基准，下次检查时自动对比。";
        }
        catch (Exception) { if (DesktopReport == report) PrivacyHint = "基准保存失败，请检查写入权限。"; }
    }

    [RelayCommand]
    private async Task ExportPrivacyAsync()
    {
        if (DesktopReport is not { } report || _pickPrivacyFile() is not { } file) return;
        try
        {
            // Never export the shared output pane: other tools can show paths and process details.
            await File.WriteAllTextAsync(file, UiText.Show(report.Text));
            if (DesktopReport == report) PrivacyHint = "已导出脱敏隐私报告。";
        }
        catch (Exception) { if (DesktopReport == report) PrivacyHint = "报告导出失败，请检查保存位置。"; }
    }

    [RelayCommand(CanExecute = nameof(HasOutput))]
    private void CopyOutput()
    {
        try
        {
            System.Windows.Clipboard.SetText(UiText.Show(Output));
            CopyHint = "已复制";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            CopyHint = "剪贴板被占用，请重试";
        }
    }

    [RelayCommand(CanExecute = nameof(HasOutput))]
    private void ClearOutput()
    {
        DesktopReport = null;
        CodeActions = [];
        PluginRows = [];
        Output = string.Empty;
        OutputTitle = "输出";
        OutputTime = string.Empty;
    }

    public void Dispose()
    {
        _disposed = true;
        _coordinator.ToolOutput -= Coordinator_ToolOutput;
        _coordinator.State.PropertyChanged -= State_PropertyChanged;
    }
}
