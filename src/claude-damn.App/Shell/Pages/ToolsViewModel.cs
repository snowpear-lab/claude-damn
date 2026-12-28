using System.ComponentModel;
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
    public Func<Task> Run { get; }

    /// <summary>Consequences shown before running; null runs without asking.</summary>
    public string? Confirm { get; }

    public string ActionText { get; }

    public string RiskText => Risk switch
    {
        ToolRisk.ReadOnly => "只读",
        ToolRisk.Changes => "修改系统",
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

internal sealed record ToolGroup(string Title, string Description, IReadOnlyList<ToolItem> Tools);

/// <summary>The tools page: grouped tools, those that take input, and the output panel.</summary>
internal sealed partial class ToolsViewModel : ObservableObject, IDisposable
{
    public const string DefaultRouteHost = "claude.ai";
    public const string DefaultBrowserUrl = "https://browserleaks.com/webrtc";
    public const string DefaultProxyUrl = "http://127.0.0.1:7897";

    private readonly ProtectionCoordinator _coordinator;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<string?> _pickProxyConfig;
    private readonly Func<string?> _pickExportFile;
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
        Func<string?> pickProxyConfig, Func<string?> pickExportFile)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _pickProxyConfig = pickProxyConfig;
        _pickExportFile = pickExportFile;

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
        _groups =
        [
            new("修复", "异常时使用。可能改动系统设置，完成后自动复检。",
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
            new("代理规则与 WFP", "修复 Clash 置顶规则，管理 Claude 的内核出站锁。",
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
            ]),
            new("实时隐私监控", "默认关闭。选择一种模式，重启会话后核对。",
            [
                new("privacy-status", "配置与最近提醒", "核对已配置的模式，查看本次运行收到的脱敏提醒。没有提醒不代表没有敏感操作。",
                    SymbolRegular.History24, ToolRisk.ReadOnly, () => coordinator.PrivacyGuardAsync("status"), actionText: "查看"),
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
            ]),
            new("诊断", "只读体检与导出，不改动系统。",
            [
                new("session-audit", "本地隐私审计",
                    "扫描最近 24 小时默认目录和 T3 专用目录的 Claude Code 会话，检查工具调用与返回中的隐私线索。仅在本机分析，不保存报告，也不拦截操作。",
                    SymbolRegular.ShieldLock24, ToolRisk.ReadOnly, coordinator.ShowPrivacyAuditAsync, actionText: "扫描"),
                new("block-history", "阻断记录",
                    "列出近 7 天每次阻断的时间、原因和相关程序。解除阻断后仍可查看。",
                    SymbolRegular.History24, ToolRisk.ReadOnly, coordinator.ShowBlockHistoryAsync, actionText: "查看"),
                new("t3-check", "T3 Code 体检",
                    "首页显示「待配置」或「未登录」时，逐项查看 Claude 提供方哪里不对。",
                    SymbolRegular.ClipboardTaskListLtr24, ToolRisk.ReadOnly, coordinator.CheckT3Async, actionText: "体检"),
                new("direct-attempts", "直连拦截记录",
                    "列出 Claude 没走独立网关的连接，包括目标地址、次数和对应的本机服务。这些连接都已被拦下。",
                    SymbolRegular.ShieldTask24, ToolRisk.ReadOnly, coordinator.ShowDirectAttemptsAsync, actionText: "查看"),
                new("cli-info", "CLI 体检",
                    "找不到 claude 命令或怀疑重复安装时，查看每份 Claude Code 的版本、终端运行的是哪一份，以及哪些进程受保护。",
                    SymbolRegular.WindowConsole20, ToolRisk.ReadOnly, coordinator.CliInfoAsync, actionText: "体检"),
                new("export-diagnostics", "导出脱敏诊断包",
                    "脱敏配置、检查结果和日志打包为 ZIP。要包含最新结果，先运行完整检查；分享前请核对内容。",
                    SymbolRegular.ArrowDownload24, ToolRisk.ReadOnly, ExportDiagnosticsAsync, actionText: "导出")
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

    public ToolItem RouteTool { get; }

    public ToolItem BrowserTool { get; }

    public ToolItem ProxyTool { get; }

    /// <summary>Every tool, including those the current mode hides.</summary>
    public IEnumerable<ToolItem> AllTools => _groups.SelectMany(group => group.Tools).Concat([RouteTool, BrowserTool, ProxyTool]);

    public bool HasOutput => Output.Length > 0;

    public bool IsRunning => _running is not null;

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
        foreach (var tool in AllTools) tool.CanRun = idle;
        OnPropertyChanged(nameof(IsRunning));
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.IsBusy) or nameof(AppState.Exiting)) RefreshAvailability();
        else if (e.PropertyName == nameof(AppState.Config)) OnPropertyChanged(nameof(Groups));
    }

    private void Coordinator_ToolOutput(ToolOutputEvent output)
    {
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
        if (tool.Confirm is { } consequences && !_confirm(tool.Title, consequences)) return;

        _running = _silent = tool;
        tool.IsRunning = true;
        RefreshAvailability();
        try
        {
            await tool.Run();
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
        Output = string.Empty;
        OutputTitle = "输出";
        OutputTime = string.Empty;
    }

    public void Dispose()
    {
        _coordinator.ToolOutput -= Coordinator_ToolOutput;
        _coordinator.State.PropertyChanged -= State_PropertyChanged;
    }
}
