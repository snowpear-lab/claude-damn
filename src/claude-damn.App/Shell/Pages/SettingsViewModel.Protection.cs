using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell.Pages;

internal sealed record ProtectionSummary(bool Wfp, bool TcpOnly, bool Loopback,
    string WfpStatus, string TcpStatus, string LoopbackStatus);

internal sealed partial class SettingsViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuickNotice), nameof(HasQuickNotice))]
    private string _quickError = string.Empty;

    public string QuickNotice => IsDirty ? "设置页有未保存的更改，请先保存或放弃更改。" : QuickError;
    public bool HasQuickNotice => QuickNotice.Length > 0;

    /// <summary>The independent gateway sets WFP and loopback itself and has no use for the Clash and TUN settings.</summary>
    public bool GatewayMode => _coordinator.State.Config.IndependentGatewayEnabled;

    private static string? LockReason(ClaudeDamnConfig config) =>
        config.IndependentGatewayEnabled || config.ManagedGatewayEnabled ? "网关要求" :
        config.ClaudeRoutingEnabled ? "指定出口要求" : null;

    // The switches show saved preferences. The captions describe the latest policy evidence.
    public ProtectionSummary Quick
    {
        get
        {
            var state = _coordinator.State;
            var config = state.Config;
            var network = state.Presented?.Network;
            var reason = LockReason(config);
            var wfp = network?.WfpPolicyState switch
            {
                "active" => config.WfpStrictEnabled ? "已生效" : "规则仍生效",
                "off" => config.WfpStrictEnabled ? "未生效" : "未开启",
                "stale" => "需重新绑定",
                _ => "待核验"
            };
            wfp = state.Monitor?.Caption(ClaudeDamnCheckIds.WfpPolicy, wfp) ?? "等待检查";
            var tcp = network?.TcpOnlyState == "active" ? "规则仍生效" : "未开启";
            if (config.TcpOnlyEnabled)
            {
                var source = state.Presented?.Checks.FirstOrDefault(c => c.Id == ClaudeDamnCheckIds.TcpOnlyPolicy)
                    ?.Evidence.GetValueOrDefault("udp_source");
                tcp = source == "tcp-only" && state.Monitor != null
                    ? state.Monitor.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy).Text : "等待检查";
            }
            var loopback = reason is not null ? reason + "关闭" :
                !config.WfpStrictEnabled ? "需先开启 WFP" : config.WfpAllowLoopback ? "允许本机服务" : "限制本机服务";
            return new(config.WfpStrictEnabled, config.TcpOnlyEnabled, config.WfpAllowLoopback,
                reason is null ? wfp : $"{reason} · {wfp}", tcp, loopback);
        }
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(QuickNotice));
        OnPropertyChanged(nameof(HasQuickNotice));
        ToggleProtectionCommand.NotifyCanExecuteChanged();
    }

    private bool CanToggleProtection(string? key)
    {
        var config = _coordinator.State.Config;
        return Idle && !IsDirty && key switch
        {
            "Wfp" => LockReason(config) is null || !config.WfpStrictEnabled,
            "Loopback" => LockReason(config) is null && config.WfpStrictEnabled,
            "TcpOnly" => true,
            _ => false
        };
    }

    [RelayCommand(CanExecute = nameof(CanToggleProtection))]
    private async Task ToggleProtectionAsync(string? key)
    {
        // Restore the one-way toggle until confirmation and a successful write.
        OnPropertyChanged(nameof(Quick));
        if (!CanToggleProtection(key)) return;
        QuickError = string.Empty;
        var config = _coordinator.State.Config;
        var (candidate, title, message) = key switch
        {
            "Wfp" => (config with { WfpStrictEnabled = !config.WfpStrictEnabled },
                config.WfpStrictEnabled ? "关闭 WFP 出站锁" : "开启 WFP 出站锁",
                config.WfpStrictEnabled ? "将移除 Claude 的出站锁，关闭严格检查。Claude 可能通过其他网卡直连。"
                    : "将绑定当前 VPN/TUN 网卡，可能关闭正在运行的 Claude。规则未生效时将阻止启动。"),
            "Loopback" => (config with { WfpAllowLoopback = !config.WfpAllowLoopback },
                config.WfpAllowLoopback ? "限制本机回环" : "允许本机回环",
                (config.WfpAllowLoopback ? "本机 MCP 和代理可能无法使用。" : "Claude 将能访问本机服务，包括可转发流量的代理。") +
                "重新绑定 WFP 可能关闭正在运行的 Claude。"),
            _ => (config with { TcpOnlyEnabled = !config.TcpOnlyEnabled },
                config.TcpOnlyEnabled ? "关闭仅限 TCP" : "开启仅限 TCP",
                config.TcpOnlyEnabled ? "将移除独立的 UDP 阻断规则，其他网关和防火墙限制仍然有效。"
                    : "将关闭现有 Claude 会话并阻断出站 UDP，可能影响通话和 QUIC。")
        };
        if (!_confirm(title, message + "\n\n保存并重新检查吗？")) return;
        await _coordinator.SaveSettingsAsync(candidate, config, false, result =>
        {
            if (result.ToneKey is "StatusErrorBrush" or "StatusWarnBrush") QuickError = result.Text;
        }, quickProtection: true);
    }
}
