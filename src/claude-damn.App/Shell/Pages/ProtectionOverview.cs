using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using Wpf.Ui.Controls;

namespace ClaudeDamn.App.Shell.Pages;

internal sealed record ClientStatus(string Label, string Detail, string Action, Tone Tone,
    bool CanLaunch = false)
{
    public static ClientStatus Compose(ClaudeDamnReport? report, BlockNotice? trip, bool cli, AppState state)
    {
        if (trip is not null)
            return new(trip.Unconfirmed ? "未确认" : "已阻断",
                trip.At is { } at ? at.ToLocalTime().ToString(at.LocalDateTime.Date == DateTime.Today ? "HH:mm:ss" : "MM-dd HH:mm") : "请手动复检",
                cli ? "检查并恢复 CLI" : "检查并解除阻断", trip.Unconfirmed ? Tone.Error : Tone.Warn);
        if (cli && !state.Config.ProtectCli)
            return new("未接入", state.Config.IndependentGatewayEnabled ? "启动时自动配置" : "需独立网关", "接入 T3 Code", Tone.Neutral,
                state.Config.IndependentGatewayEnabled);
        if (report is null) return new("待检测", "等待首次检查", "完整检查", Tone.Neutral);
        var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(report, false, state.IgnoreWebRtc);
        if (!gate.Allowed)
        {
            if (ProtectionPolicyEvaluator.PendingExit(state.Config, report.Network.IndependentGateway) is not null)
                return new("已暂停", "出口 IP 已变化", "确认新出口", Tone.Warn);
            var waiting = state.GatewayWaiting && ProtectionPolicyEvaluator.CanWaitForGateway(state.Config, report, DateTimeOffset.UtcNow);
            return new(waiting ? "已暂停" : "有风险", waiting ? "等待上游恢复" :
                (gate.BlockingFailures.FirstOrDefault()?.Title ?? "网关检查") + "未通过", "重新检查", waiting ? Tone.Warn : Tone.Error);
        }
        if (cli && state.Config.GatewayT3Only && report.Network.T3SettingsVerified != true)
            return new("待配置", "启动时自动配置", "配置并启动", Tone.Warn, true);
        var count = report.ProtectedProcesses.Count;
        if (cli && count == 0 && state.Config.GatewayT3Only && state.T3SignedOut == true)
            return new("未登录", "启动时打开官方登录", "登录并启动", Tone.Warn, true);
        var connections = report.Network.TcpEndpoints?.Count ?? report.Network.ActiveConnections.Count;
        var detail = count > 0 ? $"{count} 进程 · TCP {connections} 条" : "未运行 · 启动前复检";
        return new(count > 0 ? "运行中" : "就绪", detail, cli ? "启动 T3 Code" : "安全启动", Tone.Ok, true);
    }
}

/// <summary>The headline reflects both groups. Neither group's button uses the other's launch decision.</summary>
internal sealed record ProtectionOverview(string Title, string Detail, Tone Tone, ClientStatus Desktop, ClientStatus Cli,
    string? BlockDetails)
{
    public bool ShowBlock => BlockDetails is not null;
    public SymbolRegular Symbol => Tone switch
    {
        Tone.Ok => SymbolRegular.ShieldCheckmark24,
        Tone.Error or Tone.Warn => SymbolRegular.Warning24,
        _ => SymbolRegular.Shield24
    };

    internal static ProtectionOverview Compose(AppState state, StatusView view)
    {
        var desktop = ClientStatus.Compose(state.Presented, state.Trip, false, state);
        var cli = ClientStatus.Compose(state.Presented?.Cli, state.CliTrip, true, state);
        var dual = state.Config.ProtectCli;
        var (title, detail, tone) = (view.Title, view.Detail, view.Tone);
        string? reason = null;
        if (state.Blocked || state.CliBlocked)
        {
            var who = state.Blocked && state.CliBlocked ? "双端" : state.CliBlocked ? "Claude CLI " : "Desktop ";
            var unconfirmed = state.Trip?.Unconfirmed == true || state.CliTrip?.Unconfirmed == true;
            title = who + (unconfirmed ? "阻断未确认" : "已阻断");
            tone = unconfirmed ? Tone.Error : Tone.Warn;
            detail = "请先排除异常，再单独恢复受影响的会话";
            var lines = new List<string>();
            if (state.Trip is { } d) lines.Add("Desktop  ·  " + d.Reason);
            if (state.CliTrip is { } c) lines.Add("Claude CLI  ·  " + c.Reason);
            reason = string.Join("\n\n", lines);
        }
        else if (ProtectionPolicyEvaluator.PendingExit(state.Config, state.Presented?.Network.IndependentGateway) is { } exit)
            (title, detail, tone) = ("出口 IP 已变化", $"新出口 {exit.Ip}（{exit.Country}），确认前 Claude 保持断网", Tone.Warn);
        else if (state.GatewayWaiting)
            (title, detail, tone) = ("等待网关恢复", "上游暂时中断，已暂停转发和启动", Tone.Warn);
        else if (dual && state.Presented is { } report)
        {
            if (desktop.Tone == Tone.Ok && cli.Tone == Tone.Ok)
            {
                var prompts = view.Issues.Count;
                (title, detail, tone) = ("双端防护正常",
                    prompts == 0 ? "两端均通过启动检查" : $"两端均通过启动检查，另有 {prompts} 项提示", Tone.Ok);
            }
            else if (desktop.Tone == Tone.Ok)
            {
                title = report.Cli is null ? "等待 CLI 检查" : cli.CanLaunch ? "T3 Code " + cli.Label : "Claude CLI 暂不可用";
                detail = report.Cli?.BlockingFailures.FirstOrDefault()?.Detail ?? cli.Detail;
                tone = cli.Tone;
            }
            else if (cli.Tone == Tone.Ok) title = "Desktop 暂不可用";
        }
        return new(title, detail, tone, desktop, cli, reason);
    }
}
