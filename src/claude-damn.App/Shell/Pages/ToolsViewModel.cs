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

/// <summary>The tools page: grouped tools, the two input tools, and the output panel.</summary>
internal sealed partial class ToolsViewModel : ObservableObject, IDisposable
{
    public const string DefaultBrowserUrl = "https://browserleaks.com/webrtc";
    public const string DefaultProxyUrl = "http://127.0.0.1:7897";

    private readonly ProtectionCoordinator _coordinator;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<string?> _pickProxyConfig;
    private readonly Func<string?> _pickExportFile;
    private readonly IReadOnlyList<ToolGroup> _groups;
    private ToolItem? _running;

    [ObservableProperty] private string _output = string.Empty;
    [ObservableProperty] private string _outputTitle = "输出";
    [ObservableProperty] private string _outputTime = string.Empty;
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

        BrowserTool = new ToolItem("safe-browser", "一次性安全隔离浏览器",
            "禁用扩展与非代理 UDP（防 WebRTC 泄露），关闭窗口后自动销毁临时配置。先开启代理和 TUN。",
            SymbolRegular.Globe24, ToolRisk.ReadOnly, () =>
            {
                _coordinator.OpenSafeBrowser(BrowserUrl);
                return Task.CompletedTask;
            }, actionText: "安全打开");
        ProxyTool = new ToolItem("diagnose-proxy", "独立代理传输诊断",
            "只测指定代理，不改系统代理。支持 http、https、socks5、socks5h（需显式端口），或含 proxy_url 的 JSON 配置文件。",
            SymbolRegular.PlugConnected24, ToolRisk.ReadOnly, () => _coordinator.DiagnoseProxyAsync(ProxyUrl), actionText: "运行诊断");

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
                    SymbolRegular.PlugConnected24, ToolRisk.Changes, coordinator.ReconnectHelperAsync, actionText: "连接"),
                new("adapt-region", "重新适配出口地区",
                    "换到其他国家的节点后使用：保存新的目标国家和地区格式，并调整 Windows 时区和区域格式。",
                    SymbolRegular.Earth24, ToolRisk.Changes, coordinator.AdaptRegionAsync,
                    "将按当前出口保存新的目标国家和地区格式，并修改 Windows 时区和当前用户的区域格式。\n\n请先确认当前出口正确。继续吗？", "适配"),
                new("sync-locale", "同步地区 Locale",
                    "地区格式不匹配时，按目标地区更新当前用户的日期和数字格式。部分应用重启后生效。",
                    SymbolRegular.LocalLanguage24, ToolRisk.Changes, coordinator.SyncLocaleAsync, actionText: "同步")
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
            new("诊断", "只读体检与导出，不改动系统。",
            [
                new("clash-status", "Clash 规则状态",
                    "查看 Clash Verge 或 FlClash 的运行模式和前 18 条内核规则，不改动配置。",
                    SymbolRegular.TextBulletListLtr24, ToolRisk.ReadOnly, coordinator.ClashStatusAsync, actionText: "查看"),
                new("fingerprint", "设备指纹体检",
                    "字体、显卡、分辨率和地区等信息。",
                    SymbolRegular.Fingerprint24, ToolRisk.ReadOnly, coordinator.FingerprintAsync, actionText: "体检"),
                new("cli-info", "CLI 体检",
                    "找不到 claude 命令或怀疑重复安装时，查看 Claude Code 的路径、版本和配置目录。",
                    SymbolRegular.WindowConsole20, ToolRisk.ReadOnly, coordinator.CliInfoAsync, actionText: "体检"),
                new("disconnect-test", "断线模拟与 WFP 自测",
                    "模拟断线，并用临时规则测试助手的 IPv4 和 IPv6 回环阻断。需要保持代理连接并启动助手。",
                    SymbolRegular.PlugDisconnected24, ToolRisk.ReadOnly, coordinator.DisconnectTestAsync, actionText: "自测"),
                new("export-diagnostics", "导出脱敏诊断包",
                    "脱敏配置、检查结果和日志打包为 ZIP。要包含最新结果，先运行完整检查；分享前请核对内容。",
                    SymbolRegular.ArrowDownload24, ToolRisk.ReadOnly, ExportDiagnosticsAsync, actionText: "导出")
            ])
        ];

        coordinator.ToolOutput += Coordinator_ToolOutput;
        coordinator.State.PropertyChanged += State_PropertyChanged;
        RefreshAvailability();
    }

    // The independent gateway refuses these or replaces what they set up. It leaves only the user's locale
    // to sync, which region adaptation already covers in the other modes.
    private static readonly HashSet<string> WithoutGateway = ["one-click-fix", "adapt-region", "write-clash-rules", "enable-wfp", "disable-wfp"];
    private static readonly HashSet<string> WithGateway = ["sync-locale"];

    /// <summary>The tools that work in the current mode.</summary>
    public IReadOnlyList<ToolGroup> Groups
    {
        get
        {
            var hidden = _coordinator.State.Config.IndependentGatewayEnabled ? WithoutGateway : WithGateway;
            return _groups.Select(group => group with { Tools = group.Tools.Where(tool => !hidden.Contains(tool.Key)).ToArray() })
                .Where(group => group.Tools.Count > 0).ToArray();
        }
    }

    public ToolItem BrowserTool { get; }

    public ToolItem ProxyTool { get; }

    /// <summary>Every tool, including those the current mode hides.</summary>
    public IEnumerable<ToolItem> AllTools => _groups.SelectMany(group => group.Tools).Append(BrowserTool).Append(ProxyTool);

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
        if (!output.Append || Output.Length == 0) Output = output.Text;
        else Output = Output + Environment.NewLine + output.Text;
        OutputTime = DateTime.Now.ToString("HH:mm:ss");
    }

    [RelayCommand]
    private async Task RunToolAsync(ToolItem? tool)
    {
        if (tool is null || !Idle) return;
        if (tool.Confirm is { } consequences && !_confirm(tool.Title, consequences)) return;

        _running = tool;
        tool.IsRunning = true;
        OutputTitle = tool.Title;
        RefreshAvailability();
        try
        {
            await tool.Run();
        }
        finally
        {
            tool.IsRunning = false;
            _running = null;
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
            System.Windows.Clipboard.SetText(Output);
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
