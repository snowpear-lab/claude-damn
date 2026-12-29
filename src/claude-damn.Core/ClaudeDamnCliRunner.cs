using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed class ClaudeDamnCliContext
{
    public ClaudeDamnConfigStore ConfigStore { get; init; } = new();
    public ClaudeDamnStateStore StateStore { get; init; } = new();
    public AccountSlotManager AccountManager { get; init; } = new();
    public ClaudeDamnLogger Logger { get; init; } = new();
    public IEnvironmentProbe Probe { get; init; } = new WindowsEnvironmentProbe(helperStatusProvider: ClaudeDamnHelperClient.QueryStatusAsync);
    public Func<string, CancellationToken, Task<JsonElement>> SendHelper { get; init; } =
        (command, token) => ClaudeDamnHelperClient.SendAsync(command, token);
    public Func<string, CancellationToken, Task<JsonElement>>? ApplyTimezone { get; init; }
    public IProcessInspector ProcessInspector { get; init; } = new WindowsProcessInspector();
    public ClashInspector ClashInspector { get; init; } = new();
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;
    public TextReader In { get; init; } = Console.In;
    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;
    public Func<IReadOnlyList<string>> FindClaudeCli { get; init; } = ClaudeCliLauncher.InstalledPaths;
    public Func<bool, bool, IReadOnlyList<string>> CheckT3Providers { get; init; } = T3CodeLauncher.CheckProviders;
    public Func<ClaudeDamnConfig, string?, bool, CancellationToken, Task<(bool Success, string Text)>> CheckT3 { get; init; } = T3CodeCheck.RunAsync;
    public Func<bool> UsesLocalApi { get; init; } = ClaudeCliLauncher.UsesLocalApi;
    internal Func<int, CancellationToken, (bool Complete, string Text)> PrivacyAudit { get; init; } = PrivacyTranscriptReader.Read;
    /// <summary>Writes the telemetry switch to the user settings of Claude Code, or takes it back.</summary>
    public Action<bool> SyncClaudeCode { get; init; } = ClaudeCodeTelemetry.Sync;
    public ISystemProxy SystemProxy { get; init; } = new WindowsSystemProxy();
    public ClaudeSshConfig Ssh { get; init; } = ClaudeSshConfig.ForUser();
    public Func<GatewayFlow, GatewayRouteCheck?> GuardWindow { get; init; } = ClaudeWindow.Guard;
    public Func<string, ClaudeDamnConfig, GatewayFlow?, Func<GatewayFlow, GatewayRouteCheck?>, CancellationToken, Task<(bool Success, string Text)>>
        QueryRoute { get; init; } = RouteQuery.RunAsync;
    public Action<Uri, ClaudeDamnConfig> OpenWindow { get; init; } = (url, config) => ClaudeWindow.Open(url, config);
    internal Func<bool> StartedByClaude { get; init; } = ClaudeSsh.StartedByClaude;
    internal Func<System.Diagnostics.ProcessStartInfo, CancellationToken, Task<int>> RunClaude { get; init; } = ClaudeCliLauncher.RunAsync;
}

/// <summary>
/// Testable command-line dispatcher implementing the claude-switcher (Windows) CLI surface
/// directly on top of claude-damn.Core (excluding GitHub auto-update commands).
/// </summary>
public static class ClaudeDamnCliRunner
{
    private static async Task<GatewayFlow?> ReadFlowAsync(ClaudeDamnCliContext ctx, ClaudeDamnConfig config, CancellationToken token)
    {
        if (!config.IndependentGatewayEnabled) return null;
        var reply = await ctx.SendHelper("gateway-flow", token);
        return reply.TryGetProperty("flow", out var value) && value.ValueKind == JsonValueKind.Object
            ? value.Deserialize<GatewayFlow>() : null;
    }

    private static bool CliGatewayReady(JsonElement reply, ClaudeDamnConfig config)
    {
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            GatewayHealth.CliIssue(reply) != null || !GatewayHealth.SupportsRouteGuard(reply) ||
            config.GatewayT3Only && !GatewayHealth.T3OnlyBound(reply) ||
            !reply.TryGetProperty("flow", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("CliBlocked", out var blocked) || blocked.ValueKind != JsonValueKind.False ||
            value.Deserialize<GatewayFlow>() is not { Health: { Ready: true } health } flow) return false;
        return GatewayTools.Ready(health, config) && flow.Session != Guid.Empty && flow.Session == health.Session && health.IsFresh(DateTimeOffset.UtcNow) &&
            (!config.RequiresGatewayTelemetry || health.Telemetry?.Matches(config) == true) &&
            health.MatchesPolicy(config) && (!config.ExitIpAllowlistEnabled || health.SupportsExitIpAllowlist);
    }

    public static async Task<int> RunAsync(
        string[] args,
        ClaudeDamnCliContext? context = null,
        CancellationToken cancellationToken = default)
    {
        // A hook must not load the network probe, credentials, settings or logs on every tool call.
        if (args.Length > 0 && args[0] == PrivacyHook.Command)
            return PrivacyHook.Run(args, context?.In ?? Console.In, context?.Out ?? Console.Out, context == null);
        var ctx = context ?? new ClaudeDamnCliContext();
        if (args.Length == 0)
        {
            WriteUsage(ctx.Out);
            return 1;
        }

        // Tools that let the user choose a browser start it with nothing but the link.
        if (args is [var link] && Uri.TryCreate(link.Trim().Trim('"'), UriKind.Absolute, out var page) &&
            (page.Scheme == Uri.UriSchemeHttps || page.Scheme == Uri.UriSchemeHttp)) args = ["browser", link];
        var command = args[0].Trim().ToLowerInvariant();
        if (command is "-h" or "--help" or "help")
        {
            WriteUsage(ctx.Out);
            return 0;
        }

        // OpenSSH starts these itself, see ClaudeSsh.Config. They write no log and only ssh-config has output.
        if (command is "ssh-check" or "ssh-tunnel" or "ssh-config")
            return await ClaudeSsh.RunAsync(command, args[1..], ctx, cancellationToken);

        // Standalone proxy diagnostics: NEVER writes client logs or creates account/config state
        if (command == "diagnose-proxy")
        {
            return await RunDiagnoseProxyAsync(args[1..], ctx, cancellationToken);
        }

        if (command == "privacy-guard")
        {
            if (args.Length > 2) { ctx.Error.WriteLine(PrivacyGuard.Help); return 2; }
            var result = PrivacyGuard.Configure(args.ElementAtOrDefault(1) ?? "status");
            (result.Ok ? ctx.Out : ctx.Error).WriteLine(result.Text);
            return result.Ok ? 0 : 2;
        }

        if (command == "desktop-privacy")
        {
            if (args is not ([_] or [_, "--save-baseline"]))
            {
                ctx.Error.WriteLine("用法: desktop-privacy [--save-baseline]");
                return 2;
            }
            try
            {
                var path = DesktopPrivacyAudit.BaselinePath(ctx.ConfigStore);
                var audit = DesktopPrivacyAudit.Check(ctx.ConfigStore);
                ctx.Out.WriteLine(audit.Text);
                if (!audit.CanSave) return 1;
                if (args.Length == 2)
                {
                    audit.SaveBaseline(path);
                    ctx.Out.WriteLine("已保存对比基准。");
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                ctx.Error.WriteLine("无法完成 Desktop 隐私检查或保存基准。");
                return 2;
            }
        }

        if (command == "session-audit")
        {
            if (args.Length > 2 || !int.TryParse(args.ElementAtOrDefault(1) ?? "1", out var period) || period is not (1 or 7 or 30))
            {
                ctx.Error.WriteLine("session-audit [1|7|30]");
                return 2;
            }
            try
            {
                var report = ctx.PrivacyAudit(period, cancellationToken);
                ctx.Out.WriteLine(report.Text);
                return report.Complete ? 0 : 2;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.Error.WriteLine("[失败] 无法完成本地隐私审计，请检查会话目录的读取权限。");
                return 2;
            }
        }

        if (command is "network-history" or "block-history")
        {
            var blocks = command == "block-history";
            if (args.Length > 2 || !int.TryParse(args.ElementAtOrDefault(1) ?? (blocks ? "7" : "1"), out var days) ||
                days is not (1 or 7 or 30))
            {
                ctx.Error.WriteLine($"{command} [1|7|30]");
                return 2;
            }
            var history = new NetworkHistory(ctx.Logger);
            var recent = history.Recent(days);
            if (blocks) ctx.Out.WriteLine(BlockHistory.Report(BlockHistory.Read(recent, ctx.Logger.ReadBlocks()), $"近 {days} 天"));
            else
            {
                ctx.Out.WriteLine($"过去 {days} 天 · {recent.Count} 条事件");
                foreach (var item in recent) ctx.Out.WriteLine(item);
            }
            if (history.StorageUnavailable) ctx.Error.WriteLine("历史文件不可读");
            return history.StorageUnavailable ? 2 : 0;
        }

        if (command == "routing-acceptance")
            return await RoutingAcceptance.RunAsync(args, ctx.Out, cancellationToken);

        if (command == "routing-simulate")
        {
            if (args.Length is not (2 or 3))
            {
                ctx.Error.WriteLine("用法: routing-simulate <当前规则.json> [拟议规则.json]");
                return 2;
            }
            try
            {
                var current = await File.ReadAllTextAsync(args[1], cancellationToken);
                var proposed = args.Length == 3 ? await File.ReadAllTextAsync(args[2], cancellationToken) : null;
                return RoutingPresentation.PrintSimulation(ctx.Out, ctx.ConfigStore.Load(), current, proposed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                ctx.Error.WriteLine("无法读取模拟输入，请检查文件路径、mode、rules 和 proxies。");
                return 2;
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exitCode = 0;
        var config = ctx.ConfigStore.Load(out var configFingerprint);
        IReadOnlyList<CheckResult>? checks = null;

        try
        {
            switch (command)
            {
                case "gateway-start":
                case "gateway-status":
                case "gateway-flow":
                case "gateway-stop":
                case "gateway-disable":
                {
                    if (command == "gateway-start" ? args is not [_, "--system-tun" or "--claude-only"] : args.Length != 1)
                        throw new ArgumentException("请选择 --claude-only（仅 Claude）或 --system-tun（影响系统路由和 DNS）。其他命令不接受参数。");
                    if (command is not ("gateway-status" or "gateway-flow"))
                    {
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置不可读或已变更，请重试");
                        if (ctx.ProcessInspector.FindClaudeProcessTree().Count != 0)
                            throw new InvalidOperationException("请完全退出 Claude 后再切换网关");
                    }
                    if (command == "gateway-start")
                    {
                        var independent = args[1] == "--claude-only";
                        if (independent ? config.ManagedGatewayEnabled : config.IndependentGatewayEnabled)
                            throw new InvalidOperationException("请先执行 gateway-disable 停用当前模式");
                        if (independent && config.GatewayToolPaths is { Count: > 0 } selected)
                        {
                            ctx.Out.WriteLine(GatewayTools.Warning);
                            foreach (var path in selected) ctx.Out.WriteLine(path);
                            if (!GatewayTools.FilesValid(selected) ||
                                !GatewayTools.Supported(await ctx.SendHelper("status", cancellationToken)) ||
                                !ctx.ConfigStore.IsCurrent(configFingerprint))
                                throw new InvalidOperationException(GatewayTools.NotBound);
                        }
                        ctx.ConfigStore.Save(config with
                        {
                            ManagedGatewayEnabled = !independent, IndependentGatewayEnabled = independent,
                            WfpStrictEnabled = true, WfpAllowLoopback = false
                        }, preserveExistingApiKeyIfEmpty: true);
                        ctx.Out.WriteLine(independent ? "已选择 Claude 独立网关，仅允许代理 TCP，阻断 UDP 和直连。"
                            : "已选择系统 TUN，失败时保留启动门禁。退出托管模式请用 gateway-disable。");
                    }
                    var helperCommand = command == "gateway-start" && args[1] == "--claude-only" ? "gateway-start-claude" : command;
                    if (helperCommand == "gateway-start-claude")
                    {
                        var status = await ctx.SendHelper("status", cancellationToken);
                        if (!status.TryGetProperty("ok", out var connected) || connected.ValueKind != JsonValueKind.True)
                            throw new InvalidOperationException("管理员助手未就绪，请重连后重试。");
                        if (!GatewayHealth.SupportsRouteGuard(status))
                            throw new InvalidOperationException(GatewayHealth.UpdateHelper);
                        if (config.CliScope != GatewayCliScope.Off && GatewayHealth.CliIssue(status) is { } issue)
                            throw new InvalidOperationException(issue);
                        if (config.GatewayToolPaths is { Count: > 0 } && !GatewayTools.Supported(status))
                            throw new InvalidOperationException(GatewayTools.NotBound);
                        if (config.GatewayT3Only && !GatewayHealth.SupportsT3Only(status))
                            throw new InvalidOperationException(GatewayHealth.UpdateHelperForT3Only);
                    }
                    var response = await ctx.SendHelper(helperCommand, cancellationToken);
                    var ok = response.TryGetProperty("ok", out var result) && result.ValueKind == JsonValueKind.True;
                    if (ok && command == "gateway-disable")
                    {
                        await ClearCliBlockAsync(ctx, cancellationToken);
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置已变更，未写回停用状态，请重试");
                        ctx.ConfigStore.Save(config with { ManagedGatewayEnabled = false, IndependentGatewayEnabled = false }, preserveExistingApiKeyIfEmpty: true);
                        if (config.GatewayBrowserEnabled) new BrowserRoute(ctx.SystemProxy).Remove();
                    }
                    if (ok && config.GatewaySshEnabled == true && (command == "gateway-disable" || helperCommand == "gateway-start-claude"))
                    {
                        // The gateway has changed already, so this only adds a warning.
                        try { ctx.Ssh.Sync(command != "gateway-disable"); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                        { ctx.Error.WriteLine($"ssh 配置未更新：{ex.Message}"); }
                    }
                    ctx.Out.WriteLine(response.GetRawText());
                    exitCode = ok ? 0 : 1;
                    break;
                }
                case "gateway-tools":
                {
                    exitCode = await GatewayTools.CommandAsync(args, ctx, config, configFingerprint, cancellationToken);
                    break;
                }
                case "gateway-cli":
                {
                    var action = args.Length == 1 ? "status" : args[1].Trim().ToLowerInvariant();
                    if (args.Length > 2 || action is not ("on" or "t3" or "off" or "status"))
                        throw new ArgumentException("用法: gateway-cli [on|t3|off|status]");
                    var installed = ctx.FindClaudeCli();
                    if (action == "t3" && !installed.Contains(T3CodeLauncher.DedicatedExecutable, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidOperationException(T3CodeLauncher.MissingCopy);
                    if (action == "on" && installed.Count == 0)
                        throw new InvalidOperationException(ClaudeCliLauncher.NotFound);
                    if ((action is "on" or "t3") && config.IndependentGatewayEnabled)
                    {
                        var status = await ctx.SendHelper("status", cancellationToken);
                        if (!status.TryGetProperty("ok", out var connected) || connected.ValueKind != JsonValueKind.True)
                            throw new InvalidOperationException("管理员助手未就绪，请重连后重试。");
                        if (GatewayHealth.CliIssue(status) is { } issue)
                            throw new InvalidOperationException(issue);
                        if (action == "t3" && !GatewayHealth.SupportsT3Only(status))
                            throw new InvalidOperationException(GatewayHealth.UpdateHelperForT3Only);
                        if (config.ProtectCli && config.GatewayT3Only != (action == "t3") &&
                            (ctx.StateStore.Load().CliBlocked || status.TryGetProperty("cliBlocked", out var blocked) &&
                                blocked.ValueKind == JsonValueKind.True))
                            throw new InvalidOperationException("请先在首页检查并恢复 CLI，再切换防护范围。");
                    }
                    if (action != "status")
                    {
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置不可读或已变更，请重试");
                        if (action == "off") await ClearCliBlockAsync(ctx, cancellationToken);
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置不可读或已变更，请重试");
                        config = config.WithCliScope(action switch
                        {
                            "t3" => GatewayCliScope.T3Only, "on" => GatewayCliScope.All, _ => GatewayCliScope.Off
                        });
                        ctx.ConfigStore.Save(config, preserveExistingApiKeyIfEmpty: true);
                    }
                    if (config.GatewayT3Only)
                    {
                        ctx.Out.WriteLine("独立 CLI 走网关：仅 T3 Code");
                        ctx.Out.WriteLine(T3CodeLauncher.DedicatedNotice);
                        ctx.Out.WriteLine($"程序：{T3CodeLauncher.DedicatedExecutable}");
                        ctx.Out.WriteLine($"配置目录：{T3CodeLauncher.ProfileRoot}\\<提供方 ID>");
                        ctx.Out.WriteLine(ClaudeCliLauncher.VariableText(config.DisableCliTelemetry));
                        if (!config.IndependentGatewayEnabled) ctx.Out.WriteLine("启用独立网关后生效。");
                        if (action == "status")
                        {
                            var missing = ctx.CheckT3Providers(config.DisableCliTelemetry, true);
                            var ready = config.ProtectCli &&
                                CliGatewayReady(await ctx.SendHelper("gateway-status", cancellationToken), config) &&
                                !ctx.StateStore.Load().CliBlocked && ctx.ConfigStore.IsCurrent(configFingerprint) &&
                                installed.Contains(T3CodeLauncher.DedicatedExecutable, StringComparer.OrdinalIgnoreCase);
                            ctx.Out.WriteLine(ready ? "专用程序 WFP 已核验，网关就绪" : "专用程序未就绪、已阻断或 WFP 未核验");
                            ctx.Out.WriteLine(missing.Count == 0 ? "T3 Code 提供方设置已核对"
                                : $"请检查以下 Claude 提供方的设置：{string.Join("、", missing)}。运行 t3-check 可查看是哪一项");
                            exitCode = ready && missing.Count == 0 ? 0 : 1;
                        }
                        break;
                    }
                    ctx.Out.WriteLine($"独立 CLI 走网关：{(config.GatewayCliEnabled ? "已启用" : "未启用")}" +
                        (config.GatewayCliEnabled && !config.IndependentGatewayEnabled ? "，将在启用独立网关后生效" : ""));
                    if (ctx.StateStore.Load().CliBlocked) ctx.Out.WriteLine("Claude CLI 已阻断，请在首页检查并恢复 CLI。");
                    foreach (var path in installed) ctx.Out.WriteLine(path);
                    if (installed.Count == 0) ctx.Out.WriteLine(ClaudeCliLauncher.NotFound);
                    if (config.GatewayCliEnabled) ctx.Out.WriteLine(ClaudeCliLauncher.EnableNotice(ctx.UsesLocalApi(), config.DisableCliTelemetry));
                    break;
                }
                case "t3-check":
                {
                    if (args.Length != 1) throw new ArgumentException("用法: t3-check");
                    if (!config.ProtectCli) throw new InvalidOperationException("请先启用独立网关和 Claude CLI 防护。");
                    var blocked = ctx.StateStore.Load().CliBlocked;
                    var issue = blocked ? "Claude CLI 已阻断，请在首页检查并恢复"
                        : CliGatewayReady(await ctx.SendHelper("gateway-status", cancellationToken), config) ? null : "未就绪，或 WFP 规则未通过核验";
                    var (healthy, text) = await ctx.CheckT3(config, issue, blocked, cancellationToken);
                    ctx.Out.WriteLine(text);
                    exitCode = healthy ? 0 : 1;
                    break;
                }
                case "direct-attempts":
                {
                    if (args.Length != 1) throw new ArgumentException("用法: direct-attempts");
                    if (!config.IndependentGatewayEnabled) throw new InvalidOperationException("请先启用独立网关，直连拦截记录由它保存。");
                    ctx.Out.WriteLine(DirectWatch.RunReport(await ReadFlowAsync(ctx, config, cancellationToken)));
                    break;
                }
                case "route":
                {
                    if (args.Length != 2) throw new ArgumentException("用法: route <域名或网址>");
                    var (healthy, text) = await ctx.QueryRoute(args[1], config, await ReadFlowAsync(ctx, config, cancellationToken),
                        ctx.GuardWindow, cancellationToken);
                    ctx.Out.WriteLine(text);
                    exitCode = healthy ? 0 : 1;
                    break;
                }
                case "gateway-browser":
                {
                    var action = args.Length == 1 ? "status" : args[1].Trim().ToLowerInvariant();
                    if (args.Length > 2 || action is not ("on" or "off" or "status"))
                        throw new ArgumentException("用法: gateway-browser [on|off|status]");
                    var route = new BrowserRoute(ctx.SystemProxy);
                    if (action == "on" && await ReadFlowAsync(ctx, config, cancellationToken) is { Browser: null })
                        throw new InvalidOperationException(BrowserRoute.UpdateHelper);
                    if (action != "status")
                    {
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置不可读或已变更，请重试");
                        config = config with { GatewayBrowserEnabled = action == "on" };
                        ctx.ConfigStore.Save(config, preserveExistingApiKeyIfEmpty: true);
                    }
                    ctx.Out.WriteLine($"浏览器访问 Claude 走网关：{(config.GatewayBrowserEnabled ? "已启用" : "未启用")}" +
                        (config is { GatewayBrowserEnabled: true, IndependentGatewayEnabled: false } ? "，将在启用独立网关后生效" : ""));
                    var flow = await ReadFlowAsync(ctx, config, cancellationToken);
                    var state = route.Sync(config, flow);
                    // The helper opens the entrance within a second of the change.
                    for (var tries = 0; action == "on" && flow != null && state == BrowserRouteState.Waiting && tries < 6; tries++)
                    {
                        await Task.Delay(500, cancellationToken);
                        flow = await ReadFlowAsync(ctx, config, cancellationToken);
                        state = route.Sync(config, flow);
                    }
                    if (config.GatewayBrowserEnabled) ctx.Out.WriteLine(BrowserRoute.Describe(state, flow));
                    if (action == "on" && config.IndependentGatewayEnabled && state != BrowserRouteState.Applied) exitCode = 1;
                    break;
                }
                case "gateway-ssh":
                {
                    var action = args.Length == 1 ? "status" : args[1].Trim().ToLowerInvariant();
                    if (args.Length > 2 || action is not ("on" or "off" or "status"))
                        throw new ArgumentException("用法: gateway-ssh [on|off|status]");
                    if (action != "status")
                    {
                        if (!ctx.ConfigStore.IsCurrent(configFingerprint))
                            throw new InvalidOperationException("配置不可读或已变更，请重试");
                        ctx.Ssh.Sync(action == "on" && config.IndependentGatewayEnabled);
                        config = config with { GatewaySshEnabled = action == "on" };
                        ctx.ConfigStore.Save(config, preserveExistingApiKeyIfEmpty: true);
                    }
                    var on = config.GatewaySshEnabled == true;
                    ctx.Out.WriteLine($"Claude 里的 ssh 走网关：{(on ? "已启用" : "未启用")}" +
                        (on && !config.IndependentGatewayEnabled ? "，将在启用独立网关后生效" : ""));
                    ctx.Out.WriteLine(ctx.Ssh.IsSet() ? "ssh 配置：已写入" : "ssh 配置：未写入");
                    if (on && ctx.Ssh.OtherProxies() is > 0 and var others) ctx.Out.WriteLine(ClaudeSshConfig.OtherProxyNote(others));
                    break;
                }
                case "browser":
                {
                    if (args.Length > 2) throw new ArgumentException("用法: browser [网址]");
                    var url = args.Length == 2 ? ClaudeWindow.Parse(args[1]) : ClaudeWindow.Home;
                    var flow = await ReadFlowAsync(ctx, config, cancellationToken);
                    if (ClaudeWindow.Issue(config, flow) is { } issue) throw new InvalidOperationException(issue);
                    // The notice is about signing in. It asks Clash directly, which counts as a stray connection below Claude.
                    if (args.Length == 1 && !ctx.StartedByClaude() &&
                        await ClaudeWindow.RouteNoticeAsync(ctx.GuardWindow(flow!), cancellationToken) is { } notice) ctx.Error.WriteLine(notice);
                    ctx.OpenWindow(url, config);
                    ctx.Out.WriteLine("已打开 Claude 专用窗口，窗口内的所有网站都走独立网关。");
                    break;
                }
                case "claude":
                {
                    if (config.GatewayT3Only)
                        throw new InvalidOperationException("仅 T3 Code 专用程序已接入。请在 T3 Code 的 Claude 提供方登录和新建会话。");
                    if (config is not { IndependentGatewayEnabled: true, GatewayCliEnabled: true })
                        throw new InvalidOperationException("请先启用独立网关，再执行 gateway-cli on。");
                    if (ctx.StateStore.Load().CliBlocked)
                        throw new InvalidOperationException("Claude CLI 已被 claude-damn 断开。请在 claude-damn 首页检查并恢复后再启动。");
                    var executable = ctx.FindClaudeCli().FirstOrDefault(p =>
                        !p.Equals(T3CodeLauncher.DedicatedExecutable, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(ClaudeCliLauncher.NotFound);
                    var gateway = await ctx.SendHelper("gateway-status", cancellationToken);
                    if (!gateway.TryGetProperty("ok", out var ready) || ready.ValueKind != JsonValueKind.True)
                        throw new InvalidOperationException("独立网关未就绪，未启动 Claude。请先执行完整检查。");
                    if (GatewayHealth.CliIssue(gateway) is { } issue) throw new InvalidOperationException(issue);
                    if (!CliGatewayReady(gateway, config) ||
                        ctx.StateStore.Load().CliBlocked || !ctx.ConfigStore.IsCurrent(configFingerprint))
                        throw new InvalidOperationException("CLI 已阻断，或网关出口与设置未通过复核。请在首页检查后再启动。");
                    var start = ClaudeCliLauncher.CreateStartInfo(executable, args[1..], config.DisableCliTelemetry);
                    if (args is not [_, "auth", "login", ..]) ClaudeWindow.UseForLinks(start.Environment);
                    else if (await ClaudeWindow.CanSignInAsync(config,
                        await ReadFlowAsync(ctx, config, cancellationToken), ctx.GuardWindow, cancellationToken))
                        start.Environment["BROWSER"] = ClaudeWindow.Opener;
                    exitCode = await ctx.RunClaude(start, cancellationToken);
                    break;
                }
                case "wfp-loopback-test":
                {
                    var response = await ctx.SendHelper("wfp-loopback-test", cancellationToken);
                    var passed = response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
                    ctx.Out.WriteLine(passed ? "助手 IPv4 / IPv6 回环阻断和恢复已验证"
                        : response.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                            ? detail.GetString() : "未能核实 WFP 回环阻断，请检查助手版本或权限");
                    exitCode = passed ? 0 : 1;
                    break;
                }
                case "disconnect-test":
                {
                    var test = await DisconnectTest.RunAsync(cancellationToken);
                    ctx.Out.WriteLine(test.Text);
                    exitCode = test.Success ? 0 : 1;
                    break;
                }
                case "live-audit" when config.IndependentGatewayEnabled:
                {
                    var requireT3 = args is [_, "--t3"];
                    if (args.Length != 1 && !requireT3) throw new ArgumentException("用法: live-audit [--t3]");
                    if (requireT3 && !config.GatewayT3Only)
                        throw new InvalidOperationException("请先启用仅 T3 Code 防护。");
                    var reply = await ctx.SendHelper("gateway-status", cancellationToken);
                    if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
                        !GatewayHealth.SupportsRouteGuard(reply) || !reply.TryGetProperty("flow", out var value) ||
                        value.Deserialize<GatewayFlow>() is not { Health: { } health } flow || flow.Session != health.Session)
                    {
                        ctx.Error.WriteLine("未核验独立网关会话，请执行完整检查");
                        return 1;
                    }
                    if (config.ProtectCli && (GatewayHealth.CliIssue(reply) != null || flow.CliPorts == null))
                    {
                        ctx.Error.WriteLine("助手未提供双端连接核验所需的信息，请更新并重启管理员助手。");
                        return 1;
                    }
                    if (config.GatewayT3Only && (!CliGatewayReady(reply, config) ||
                        ctx.StateStore.Load().CliBlocked || ctx.CheckT3Providers(config.DisableCliTelemetry, true).Count != 0))
                    {
                        ctx.Error.WriteLine("T3 Code 的专用程序、代理或账号隔离设置未核验，或 CLI 已阻断。请执行 gateway-cli status。");
                        return 1;
                    }
                    var desktop = ctx.ProcessInspector.FindClaudeProcessTree();
                    IReadOnlyList<ProcessInfo> cli = config.ProtectCli ? ctx.ProcessInspector.FindCliProcessTree() : [];
                    IReadOnlyList<ProcessInfo> processes = [.. desktop, .. cli];
                    var (table, _) = ctx.Probe.CaptureConnections(processes, DateTimeOffset.UtcNow);
                    var audit = LiveRouteAudit.ForGateway(config, health, DateTimeOffset.UtcNow);
                    ctx.Out.WriteLine(audit.Summary);
                    if (!GatewayTools.Ready(health, config)) throw new InvalidOperationException(GatewayTools.NotBound);
                    ctx.Out.WriteLine(config.GatewayToolPaths is { Count: > 0 } tools ? $"严格模式已核验 {tools.Count} 个工具路径。其他工具只检查当前连接。" :
                        "工具严格模式未开启。共享程序只检查当前连接。");
                    if (audit.GatewaySample is { Services: not null } counts)
                        ctx.Out.WriteLine($"Desktop 活跃 {counts.Sentry + counts.Analytics - counts.CliActive} · 拦截 {counts.Blocked - counts.CliBlocked}，CLI 活跃 {counts.CliActive} · 拦截 {counts.CliBlocked}");
                    ctx.Out.WriteLine(config.DisableCliTelemetry ? "Claude Code 的用量统计和错误上报设为关闭，用 privacy-audit 核对" : "Claude Code 沿用原遥测设置");
                    if (!table.Observation.Succeeded)
                    {
                        ctx.Error.WriteLine("进程端点表未采集");
                        return 1;
                    }
                    var matched = table.Tcp.Count(t =>
                        desktop.Any(p => p.ProcessId == t.ProcessId) && flow.MatchesClient(t, false) ||
                        cli.Any(p => p.ProcessId == t.ProcessId) && flow.MatchesClient(t, true));
                    ctx.Out.WriteLine($"受保护进程 {processes.Count} · 网关已匹配 {matched}/{table.Tcp.Count} 条 TCP · UDP 绑定 {table.Udp.Count}");
                    if (config.ProtectCli)
                    {
                        var cliMatched = table.Tcp.Count(t => cli.Any(p => p.ProcessId == t.ProcessId) && flow.MatchesClient(t, true));
                        static string Sample(int count) => count == 0 ? "未采到匹配连接" : $"匹配 {count} 条 TCP";
                        ctx.Out.WriteLine($"Desktop {Sample(matched - cliMatched)} · CLI {Sample(cliMatched)}");
                    }
                    if (requireT3 && !table.Tcp.Any(t => flow.MatchesClient(t, true) &&
                        cli.Any(p => p.ProcessId == t.ProcessId && p.Path.Equals(T3CodeLauncher.DedicatedExecutable, StringComparison.OrdinalIgnoreCase))))
                    {
                        ctx.Error.WriteLine("未采到专用 Claude 程序的网关连接，请在 T3 Code 的 Claude 会话联网时复检。");
                        return 1;
                    }
                    exitCode = audit.Status == CheckStatus.Ok && !cli.Any(p => p.UncoveredCli) &&
                        matched > 0 && matched == table.Tcp.Count &&
                        health.MatchesPolicy(config) && (!config.ExitIpAllowlistEnabled || health.SupportsExitIpAllowlist) ? 0 : 1;
                    break;
                }
                case "live-audit":
                {
                    if (args.Length != 1) throw new ArgumentException("请先启用独立网关和仅 T3 Code 防护再执行 live-audit --t3。");
                    var processes = ctx.ProcessInspector.FindClaudeProcessTree();
                    var table = new NativeNetworkEvidence().CaptureConnections(processes, DateTimeOffset.UtcNow);
                    if (!table.Observation.Succeeded)
                    {
                        ctx.Error.WriteLine("进程端点表未采集");
                        return 1;
                    }
                    var client = WindowsEnvironmentProbe.DetectProxyClient(config.ProxyClientMode);
                    var audit = await ClashInspector.AuditLiveAsync(config, table.Tcp, cancellationToken, client.ClientName);
                    ctx.Out.WriteLine($"受保护进程 {processes.Count} · UDP 绑定 {table.Udp.Count}");
                    ctx.Out.WriteLine(audit?.Summary ?? "未发现受支持的 Mihomo 客户端");
                    exitCode = audit is { Status: CheckStatus.Ok, Total: > 0 } ? 0 : 1;
                    break;
                }
                case "routing-preview":
                    if (args.Length > 2) throw new ArgumentException("routing-preview 只接受一个可选 JSON 草稿");
                    var draft = args.Length == 2 ? ApplyCheckConfigPatch(config, args[1]) : config;
                    var preview = ClaudeDamnConfigStore.SanitizeAndValidate(draft with { ClaudeRoutingEnabled = false }, true);
                    ctx.Out.WriteLine(await RoutingPresentation.PreviewAsync(
                        preview with { ClaudeRoutingEnabled = draft.ClaudeRoutingEnabled }, cancellationToken, args.Length == 2));
                    break;
                case "domain-audit":
                case "routing-scope":
                case "check":
                case "checkdetail":
                {
                    var engine = new ClaudeDamnCheckEngine(ctx.Probe, ctx.ProcessInspector);
                    var report = await engine.RunAsync(config, full: true, cancellationToken);
                    checks = report.AllChecks;
                    var blocking = ProtectionPolicyEvaluator.GetEffectiveBlockingFailures(
                        report with { Checks = checks }, ctx.StateStore.Load().IgnoreWebRtc);
                    exitCode = blocking.Count == 0 && !report.Network.ProxyPathSkipped ? 0 : 1;
                    if (command == "domain-audit")
                    {
                        var check = checks.Single(c => c.Id == ClaudeDamnCheckIds.ClaudeDomains);
                        ctx.Out.WriteLine(check.Detail);
                        foreach (var line in ClaudeHttpsResult.DetailLines(check.HttpsResults ?? [],
                            check.Evidence.GetValueOrDefault("route_sample"))) ctx.Out.WriteLine(line);
                        exitCode = check.HttpsResults is { Count: > 0 } items &&
                            items.All(row => row.ExitMatches == true && row.Status == CheckStatus.Ok) ? 0 : 1;
                    }
                    else if (command == "routing-scope")
                    {
                        ctx.Out.WriteLine(RoutingPresentation.Coverage(config, report, DateTimeOffset.UtcNow));
                    }
                    else if (command == "checkdetail")
                    {
                        foreach (var c in checks)
                        {
                            var statuses = c.Id == ClaudeDamnCheckIds.ClaudeDomains && c.Evidence.TryGetValue("statuses", out var codes)
                                ? $" · {codes}" : "";
                            ctx.Out.WriteLine($"{c.Id}={c.Status.ToString().ToLowerInvariant()}:{c.Detail}{statuses}");
                        }
                    }
                    else
                    {
                        ctx.Out.WriteLine(exitCode == 0 ? "OK" : $"FAIL:{ProtectionPolicyEvaluator.FormatTripReason(blocking)}");
                    }

                    break;
                }
                case "check-item":
                {
                    if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
                    {
                        ctx.Error.WriteLine("用法: check-item <check-id>");
                        return 1;
                    }

                    var targetId = args[1].Trim().ToLowerInvariant();
                    var engine = new ClaudeDamnCheckEngine(ctx.Probe, ctx.ProcessInspector);
                    var baseline = new ClaudeDamnReport(
                        DateTimeOffset.UtcNow,
                        Array.Empty<CheckResult>(),
                        new NetworkSnapshot(
                            string.Empty, string.Empty, string.Empty, string.Empty,
                            string.Empty, string.Empty, string.Empty, string.Empty,
                            Array.Empty<string>(), Array.Empty<StunResult>(),
                            Array.Empty<string>(), false, new Dictionary<string, string>()),
                        Array.Empty<ProcessInfo>());
                    var report = await engine.RunSingleCheckAsync(baseline, targetId, config, cancellationToken);
                    var found = report.AllChecks.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
                    if (found is null)
                    {
                        ctx.Error.WriteLine($"未知检查项：{args[1]}");
                        return 1;
                    }

                    var cli = report.AllChecks.FirstOrDefault(c => c.Id == "cli-" + found.Id);
                    checks = cli is null ? [found] : [found, cli];
                    ctx.Out.WriteLine($"{found.Id}={found.Status.ToString().ToLowerInvariant()}:{found.Detail}");
                    if (found.HttpsResults is { } results)
                        foreach (var line in ClaudeHttpsResult.DetailLines(results, found.Evidence.GetValueOrDefault("route_sample")))
                            ctx.Out.WriteLine(line);
                    if (found.Id == ClaudeDamnCheckIds.ClaudeRouting && report.Network.ClaudeEgress is { } evidence)
                        ctx.Out.WriteLine(RoutingPresentation.Details(evidence, config.ExpectedExitIp));
                    if (cli is not null) ctx.Out.WriteLine($"{cli.Id}={cli.Status.ToString().ToLowerInvariant()}:{cli.Detail}");
                    exitCode = checks.Any(c => c.Blocking && c.Status is CheckStatus.Fail or CheckStatus.Unknown) ? 1 : 0;
                    break;
                }
                case "status":
                {
                    var current = ctx.AccountManager.GetCurrentSlot();
                    ctx.Out.WriteLine($"current={(string.IsNullOrEmpty(current) ? "none" : current)}");
                    foreach (var slot in ctx.AccountManager.ListSlots())
                    {
                        ctx.Out.WriteLine($"slot.{slot.Slot}={slot.StatusText}");
                    }

                    break;
                }
                case "switch":
                {
                    if (args.Length < 2 || !AccountSlotManager.IsValidSlot(args[1]))
                    {
                        ctx.Error.WriteLine("用法: switch <A|B|C|D>");
                        return 1;
                    }

                    var state = ctx.StateStore.Load();
                    if (state.Blocked)
                    {
                        ctx.Error.WriteLine("FAIL:当前处于阻断锁定状态，请先修复环境并解除阻断");
                        return 1;
                    }

                    var engine = new ClaudeDamnCheckEngine(ctx.Probe, ctx.ProcessInspector);
                    var report = await engine.RunAsync(config, full: true, cancellationToken);
                    checks = report.Checks;
                    var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(report, state.Blocked, state.IgnoreWebRtc);
                    var launch = !args.Any(a => string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase));
                    var res = ctx.AccountManager.SwitchToSlot(args[1], gate.Allowed, gate.Reason, launchAfterSwitch: launch,
                        canLaunch: () => !ctx.StateStore.Load().Blocked && ctx.ConfigStore.IsCurrent(configFingerprint) &&
                            ProtectionPolicyEvaluator.RoutingEvidenceCurrent(config, report, DateTimeOffset.UtcNow));
                    if (res.Success)
                    {
                        ctx.Out.WriteLine($"OK:{res.Message}");
                        exitCode = 0;
                    }
                    else
                    {
                        ctx.Error.WriteLine($"FAIL:{res.Message}");
                        exitCode = 1;
                    }

                    break;
                }
                case "get-client":
                {
                    ctx.Out.WriteLine(ProxyClientModes.Normalize(config.ProxyClientMode));
                    break;
                }
                case "set-client":
                {
                    if (args.Length != 2 || !ProxyClientModes.IsValid(args[1]))
                    {
                        ctx.Error.WriteLine($"不支持的代理客户端模式；可选：{string.Join(" | ", ProxyClientModes.All)}");
                        return 1;
                    }

                    var updated = ctx.ConfigStore.Save(config with { ProxyClientMode = ProxyClientModes.Normalize(args[1]) }, preserveExistingApiKeyIfEmpty: true);
                    ctx.Out.WriteLine($"OK:proxy_client_mode={updated.ProxyClientMode}");
                    break;
                }
                case "get-flclash-controller":
                {
                    ctx.Out.WriteLine(string.IsNullOrWhiteSpace(config.FlClashController) ? "auto" : config.FlClashController);
                    break;
                }
                case "set-flclash-controller":
                {
                    var raw = args.Length >= 2 ? args[1].Trim() : string.Empty;
                    var normalized = raw.Equals("auto", StringComparison.OrdinalIgnoreCase) ? string.Empty : raw;
                    var updated = ctx.ConfigStore.Save(config with { FlClashController = normalized }, preserveExistingApiKeyIfEmpty: true);
                    ctx.Out.WriteLine($"OK:flclash_controller={(string.IsNullOrWhiteSpace(updated.FlClashController) ? "auto" : updated.FlClashController)}");
                    break;
                }
                case "get-clash-folder":
                    ctx.Out.WriteLine(config.ClashFolder ?? "auto");
                    break;
                case "set-clash-folder":
                {
                    var folder = string.Join(' ', args.Skip(1)).Trim();
                    if (folder.Length == 0 || folder != "auto" && !Directory.Exists(folder))
                    {
                        ctx.Error.WriteLine("请指定存在的 Clash 配置文件夹，或用 auto 恢复自动查找。");
                        return 1;
                    }
                    var updated = ctx.ConfigStore.Save(config with { ClashFolder = folder == "auto" ? null : folder }, preserveExistingApiKeyIfEmpty: true);
                    ctx.Out.WriteLine($"OK:clash_folder={updated.ClashFolder ?? "auto"}");
                    break;
                }
                case "set-region":
                {
                    if (ctx.Probe is not WindowsEnvironmentProbe winProbe)
                    {
                        ctx.Error.WriteLine("FAIL:当前探测实现不支持地区自适应");
                        return 1;
                    }

                    var adapt = await winProbe.ProbeRegionForAdaptAsync(config, cancellationToken);
                    if (!adapt.Success)
                    {
                        ctx.Error.WriteLine($"FAIL:{adapt.Error}");
                        return 1;
                    }

                    ctx.ConfigStore.Save(
                        config with { ExpectedExitCountry = adapt.Country, ExpectedLocale = adapt.Locale },
                        preserveExistingApiKeyIfEmpty: true);
                    var tzSync = await SyncRegionTimezoneAsync(
                        adapt.WindowsTimezone,
                        ctx.StateStore,
                        ctx.ApplyTimezone ?? ((tzId, ct) => ClaudeDamnHelperClient.SendAsync("apply-timezone", ct, timezoneId: tzId)),
                        cancellationToken);
                    ctx.Out.WriteLine($"OK:region={adapt.Country} tz={adapt.IanaTimezone} win_tz={adapt.WindowsTimezone} locale={adapt.Locale} source={adapt.Source} tz_sync={tzSync}");
                    break;
                }
                case "rules-status":
                {
                    var audit = await ctx.ClashInspector.InspectAsync(config, cancellationToken);
                    ctx.Out.WriteLine($"mode={audit.Mode}");
                    ctx.Out.WriteLine($"status={audit.Status}");
                    ctx.Out.WriteLine($"webrtc_policy={WebRtcPolicies.Normalize(config.WebRtcPolicy)}");
                    ctx.Out.WriteLine($"pinned={(audit.PinnedRulesLoaded == true ? "yes" : audit.PinnedRulesLoaded == false ? "no" : "unknown")}");
                    if (!string.IsNullOrWhiteSpace(audit.EndpointBaseUrl))
                    {
                        ctx.Out.WriteLine($"api=source={audit.EndpointSource} endpoint={audit.EndpointBaseUrl}");
                    }

                    ctx.Out.WriteLine($"detail={audit.Detail}");
                    foreach (var rule in audit.HeadRules)
                    {
                        ctx.Out.WriteLine(rule);
                    }

                    exitCode = string.Equals(audit.Status, "fail", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    break;
                }
                case "privacy-audit":
                    ctx.Out.WriteLine(IsolationAudit.Report(ClaudeInstallDiscovery.Discover(forceRefresh: true), config,
                        DesktopPrivacyAudit.BaselinePath(ctx.ConfigStore)));
                    break;
                case "cli-info":
                {
                    ctx.Out.WriteLine(CliInspector.RunReport(config));
                    break;
                }
                case "open-safe":
                {
                    if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                    {
                        ctx.Error.WriteLine("用法: open-safe <http(s)://url>");
                        return 1;
                    }

                    var flow = await ReadFlowAsync(ctx, config, cancellationToken);
                    var refusal = flow == null ? null : await ClaudeWindow.RefusalAsync(ctx.GuardWindow(flow), args[1], cancellationToken);
                    var launched = refusal != null ? new(false, refusal) : SafeBrowserLauncher.Launch(args[1], config, null, flow);
                    if (launched.Success)
                    {
                        ctx.Out.WriteLine($"OK:{launched.Message}");
                    }
                    else
                    {
                        ctx.Error.WriteLine($"FAIL:{launched.Message}");
                        exitCode = 1;
                    }

                    break;
                }
                case "snapshot-export":
                {
                    if (args.Length < 3)
                    {
                        ctx.Error.WriteLine("用法: snapshot-export <A|B|C|D> <destination.csnap>（密码经 stdin 传入）");
                        return 1;
                    }

                    var password = (await ctx.In.ReadLineAsync(cancellationToken)) ?? string.Empty;
                    var res = ctx.AccountManager.ExportEncryptedSnapshot(args[1], args[2], password);
                    if (res.Success)
                    {
                        ctx.Out.WriteLine($"OK:{res.Message}");
                    }
                    else
                    {
                        ctx.Error.WriteLine($"FAIL:{res.Message}");
                        exitCode = 1;
                    }

                    break;
                }
                case "snapshot-import":
                {
                    if (args.Length < 3)
                    {
                        ctx.Error.WriteLine("用法: snapshot-import <source.csnap> <A|B|C|D>（密码经 stdin 传入）");
                        return 1;
                    }

                    var password = (await ctx.In.ReadLineAsync(cancellationToken)) ?? string.Empty;
                    var res = ctx.AccountManager.ImportEncryptedSnapshot(args[1], args[2], password);
                    if (res.Success)
                    {
                        ctx.Out.WriteLine($"OK:{res.Message}");
                    }
                    else
                    {
                        ctx.Error.WriteLine($"FAIL:{res.Message}");
                        exitCode = 1;
                    }

                    break;
                }
                case "get-check-config":
                {
                    // Never echo IP reputation API key; report only whether configured
                    var payload = new Dictionary<string, object?>
                    {
                        ["proxyClientMode"] = ProxyClientModes.Normalize(config.ProxyClientMode),
                        ["webrtcPolicy"] = WebRtcPolicies.Normalize(config.WebRtcPolicy),
                        ["disabled"] = config.DisabledOptionalChecks ?? Array.Empty<string>(),
                        ["allowOptionalFailures"] = config.AllowOptionalFailures,
                        ["blockOnWarning"] = config.BlockOnWarning,
                        ["logging"] = config.LoggingEnabled,
                        ["wfpStrictEnabled"] = config.WfpStrictEnabled,
                        ["managedGatewayEnabled"] = config.ManagedGatewayEnabled,
                        ["independentGatewayEnabled"] = config.IndependentGatewayEnabled,
                        ["gatewayCliEnabled"] = config.GatewayCliEnabled,
                        ["gatewayT3Only"] = config.GatewayT3Only,
                        ["gatewayBrowserEnabled"] = config.GatewayBrowserEnabled,
                        ["gatewaySshEnabled"] = config.GatewaySshEnabled,
                        ["wfpAllowLoopback"] = config.WfpAllowLoopback,
                        ["tcpOnlyEnabled"] = config.TcpOnlyEnabled,
                        ["blockDesktopTelemetry"] = config.BlockDesktopTelemetry,
                        ["blockGatewayAnalytics"] = config.BlockGatewayAnalytics,
                        ["disableCliTelemetry"] = config.DisableCliTelemetry,
                        ["claudeRoutingEnabled"] = config.ClaudeRoutingEnabled,
                        ["claudeDomains"] = config.ClaudeDomains ?? [],
                        ["routingGatewayKeyConfigured"] = !string.IsNullOrWhiteSpace(config.RoutingGatewayPublicKey),
                        ["exitIpAllowlistEnabled"] = config.ExitIpAllowlistEnabled,
                        ["exitIpAllowlistCount"] = config.ExitIpAllowlist?.Count ?? 0,
                        ["expectedExitIpConfigured"] = !string.IsNullOrWhiteSpace(config.ExpectedExitIp),
                        ["ipReputation"] = config.IpReputation is null
                            ? null
                            : new
                            {
                                url = config.IpReputation.Url,
                                configured = !string.IsNullOrWhiteSpace(config.IpReputation.Url),
                                keyConfigured = !string.IsNullOrWhiteSpace(config.IpReputation.Key),
                                threshold = config.IpReputation.Threshold,
                                cacheDays = config.IpReputation.EffectiveCacheHours / 24d,
                                cacheHours = config.IpReputation.EffectiveCacheHours,
                                crossValidate = config.IpReputation.CrossValidate,
                                queryIsc = config.IpReputation.QueryIsc
                            }
                    };
                    ctx.Out.WriteLine(JsonSerializer.Serialize(payload));
                    break;
                }
                case "set-check-config":
                {
                    if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                    {
                        ctx.Error.WriteLine("用法: set-check-config '<json>'");
                        return 1;
                    }

                    var updated = ClaudeDamnConfigStore.SanitizeAndValidate(ApplyCheckConfigPatch(config, args[1]), true);
                    if (config.TcpOnlyEnabled && !updated.TcpOnlyEnabled)
                    {
                        var response = await ctx.SendHelper("tcp-only-disable", cancellationToken);
                        if (!response.TryGetProperty("ok", out var disabled) || !disabled.GetBoolean())
                            throw new InvalidOperationException("TCP-only 托管规则未确认清理，未关闭该设置；请启动助手后重试");
                        ctx.ConfigStore.Save(updated, preserveExistingApiKeyIfEmpty: true);
                    }
                    else
                    {
                        ctx.ConfigStore.Save(updated, preserveExistingApiKeyIfEmpty: true);
                        if (!config.TcpOnlyEnabled && updated.TcpOnlyEnabled)
                        {
                            var response = await ctx.SendHelper("tcp-only-enable", cancellationToken);
                            if (!response.TryGetProperty("ok", out var applied) || !applied.GetBoolean())
                                throw new InvalidOperationException("设置已保存，但 TCP-only 策略未确认生效；请启动助手并显式修复");
                        }
                    }
                    if (config.DisableCliTelemetry || updated.DisableCliTelemetry)
                    {
                        try { ctx.SyncClaudeCode(updated.DisableCliTelemetry); }
                        catch (Exception ex) { throw new InvalidOperationException("检查设置已保存，但" + ex.Message, ex); }
                    }
                    if (config.DisableCliTelemetry != updated.DisableCliTelemetry)
                        ctx.Out.WriteLine("CLI 遥测设置适用于新启动的会话。T3 Code 请从 claude-damn 首页重新启动，以更新 Claude 提供方的环境变量。");
                    if (config.BlockGatewayAnalytics != updated.BlockGatewayAnalytics)
                        ctx.Out.WriteLine("分析服务阻断仅适用于独立网关，请用 live-audit 核验。");
                    ctx.Out.WriteLine(config.BlockDesktopTelemetry == updated.BlockDesktopTelemetry
                        ? "OK:检查设置已保存" : updated.IndependentGatewayEnabled
                        ? "OK:检查设置已保存，请用 live-audit 核验独立网关遥测阻断"
                        : "OK:检查设置已保存，请在工具中修复 Clash 置顶规则以应用遥测设置");
                    break;
                }
                case "tcp-only-enable":
                case "tcp-only-status":
                case "tcp-only-disable":
                {
                    if (command == "tcp-only-enable")
                        ctx.ConfigStore.Save(config with { TcpOnlyEnabled = true }, preserveExistingApiKeyIfEmpty: true);
                    var response = await ctx.SendHelper(command, cancellationToken);
                    var ok = response.TryGetProperty("ok", out var success) && success.GetBoolean();
                    if (command == "tcp-only-disable" && ok)
                        ctx.ConfigStore.Save(config with { TcpOnlyEnabled = false }, preserveExistingApiKeyIfEmpty: true);
                    ctx.Out.WriteLine(response.GetRawText());
                    exitCode = ok ? 0 : 1;
                    break;
                }
                case "export-diagnostics":
                {
                    if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                    {
                        ctx.Error.WriteLine("用法: export-diagnostics <output.zip>");
                        return 1;
                    }

                    DiagnosticsExporter.ExportZip(args[1], config, ctx.StateStore.Load(), null, ctx.Logger);
                    ctx.Out.WriteLine($"OK:诊断包已导出至 {args[1]}");
                    break;
                }
                default:
                {
                    ctx.Error.WriteLine($"未知命令：{args[0]}");
                    WriteUsage(ctx.Error);
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Error.WriteLine($"FAIL:{ex.Message}");
            exitCode = 1;
        }
        finally
        {
            sw.Stop();
            ctx.Logger.LogAction(
                "cli-" + command,
                exitCode == 0 ? "ok" : "fail",
                sw.ElapsedMilliseconds,
                checks,
                config.LoggingEnabled && command != "routing-preview");
        }

        return exitCode;
    }

    private static async Task<int> RunDiagnoseProxyAsync(
        string[] subArgs,
        ClaudeDamnCliContext ctx,
        CancellationToken cancellationToken)
    {
        string? explicitProxy = null;
        string? configPath = null;

        for (var i = 0; i < subArgs.Length; i++)
        {
            var arg = subArgs[i];
            if (string.Equals(arg, "--proxy", StringComparison.OrdinalIgnoreCase) && i + 1 < subArgs.Length)
            {
                explicitProxy = subArgs[++i];
            }
            else if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < subArgs.Length)
            {
                configPath = subArgs[++i];
            }
            else
            {
                var err = new ProxyDiagnosticsRunner.ProxyDiagnosticsReport(
                    1, "proxy_diagnostics", "configuration_error", string.Empty, 0, string.Empty, false,
                    Array.Empty<ProxyDiagnosticsRunner.TargetProbeResult>(),
                    $"不支持的参数：{arg}（用法：diagnose-proxy [--proxy <url> | --config <file.json>]）");
                ctx.Out.WriteLine(ProxyDiagnosticsRunner.FormatReportJson(err));
                return 2;
            }
        }

        var envProxy = ctx.GetEnvironmentVariable("CLAUDE_SWITCHER_PROXY_URL");
        var report = await ProxyDiagnosticsRunner.RunFromSourcesAsync(explicitProxy, configPath, envProxy, cancellationToken);
        ctx.Out.WriteLine(ProxyDiagnosticsRunner.FormatReportJson(report));
        return ProxyDiagnosticsRunner.GetExitCode(report);
    }

    private static ClaudeDamnConfig ApplyCheckConfigPatch(ClaudeDamnConfig current, string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("配置 JSON 必须是对象");
        }

        var root = doc.RootElement;
        var updated = current;
        if (root.TryGetProperty("claudeRoutingEnabled", out var routing))
            updated = updated with { ClaudeRoutingEnabled = routing.GetBoolean() };
        if (root.TryGetProperty("routingGatewayPublicKey", out var gatewayKey))
            updated = updated with { RoutingGatewayPublicKey = gatewayKey.GetString()?.Trim() };
        if (root.TryGetProperty("expectedExitIp", out var expectedExit))
            updated = updated with { ExpectedExitIp = expectedExit.GetString()?.Trim() };
        if (root.TryGetProperty("exitIpAllowlistEnabled", out var enabled))
        {
            if (enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("exitIpAllowlistEnabled 必须为布尔值");
            updated = updated with { ExitIpAllowlistEnabled = enabled.GetBoolean() };
        }
        if (root.TryGetProperty("exitIpAllowlist", out var ips))
        {
            if (ips.ValueKind != JsonValueKind.Array || ips.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.String))
                throw new ArgumentException("exitIpAllowlist 必须是 IPv4 字符串数组");
            updated = updated with { ExitIpAllowlist = ips.EnumerateArray().Select(i => i.GetString()!).ToArray() };
        }
        if (root.TryGetProperty("claudeDomains", out var claudeDomains))
        {
            if (claudeDomains.ValueKind != JsonValueKind.Array ||
                claudeDomains.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new ArgumentException("claudeDomains 必须是字符串数组");
            updated = updated with
            {
                ClaudeDomains = claudeDomains.EnumerateArray()
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToArray()
            };
        }

        if (root.TryGetProperty("tcpOnlyEnabled", out var tcpOnly))
        {
            if (tcpOnly.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("tcpOnlyEnabled 必须为布尔值");
            updated = updated with { TcpOnlyEnabled = tcpOnly.GetBoolean() };
        }

        if (root.TryGetProperty("proxyClientMode", out var clientModeProp))
        {
            if (clientModeProp.ValueKind != JsonValueKind.String)
                throw new ArgumentException("proxyClientMode 必须为字符串");
            updated = updated with { ProxyClientMode = clientModeProp.GetString() ?? ProxyClientModes.Auto };
        }

        bool Flag(string key, bool fallback)
        {
            if (!root.TryGetProperty(key, out var value)) return fallback;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException($"{key} 必须为布尔值");
            return value.GetBoolean();
        }
        updated = updated with
        {
            BlockDesktopTelemetry = Flag("blockDesktopTelemetry", current.BlockDesktopTelemetry),
            BlockGatewayAnalytics = Flag("blockGatewayAnalytics", current.BlockGatewayAnalytics),
            DisableCliTelemetry = Flag("disableCliTelemetry", current.DisableCliTelemetry)
        };

        if (root.TryGetProperty("wfpStrictEnabled", out var wfpStrictProp))
        {
            if (wfpStrictProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("wfpStrictEnabled 必须为布尔值");
            updated = updated with { WfpStrictEnabled = wfpStrictProp.GetBoolean() };
        }

        if (root.TryGetProperty("wfpAllowLoopback", out var wfpLoopbackProp))
        {
            if (wfpLoopbackProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("wfpAllowLoopback 必须为布尔值");
            updated = updated with { WfpAllowLoopback = wfpLoopbackProp.GetBoolean() };
        }

        if (root.TryGetProperty("blockOnWarning", out var blockWarnProp))
        {
            if (blockWarnProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("blockOnWarning 必须为布尔值");
            updated = updated with { BlockOnWarning = blockWarnProp.GetBoolean() };
        }

        if (root.TryGetProperty("disabled", out var disabledProp) && disabledProp.ValueKind == JsonValueKind.Array)
        {
            var list = disabledProp.EnumerateArray()
                .Where(el => el.ValueKind == JsonValueKind.String)
                .Select(el => el.GetString()!)
                .ToArray();
            updated = updated with { DisabledOptionalChecks = list };
        }

        if (root.TryGetProperty("allowOptionalFailures", out var allowProp) &&
            (allowProp.ValueKind == JsonValueKind.True || allowProp.ValueKind == JsonValueKind.False))
        {
            updated = updated with { AllowOptionalFailures = allowProp.GetBoolean() };
        }

        if (root.TryGetProperty("logging", out var logProp) &&
            (logProp.ValueKind == JsonValueKind.True || logProp.ValueKind == JsonValueKind.False))
        {
            updated = updated with { LoggingEnabled = logProp.GetBoolean() };
        }

        if (root.TryGetProperty("webrtcPolicy", out var policyProp) && policyProp.ValueKind == JsonValueKind.String)
        {
            updated = updated with { WebRtcPolicy = policyProp.GetString() ?? WebRtcPolicies.Proxy };
        }

        if (root.TryGetProperty("ipReputation", out var repProp))
        {
            if (repProp.ValueKind == JsonValueKind.Null)
            {
                updated = updated with { IpReputation = null };
            }
            else if (repProp.ValueKind == JsonValueKind.Object)
            {
                var url = repProp.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString() ?? string.Empty
                    : current.IpReputation?.Url ?? string.Empty;
                var key = repProp.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
                    ? k.GetString() ?? string.Empty
                    : string.Empty;
                var threshold = repProp.TryGetProperty("threshold", out var t) && t.TryGetDouble(out var tv)
                    ? tv
                    : current.IpReputation?.Threshold ?? 25;
                var rep = (current.IpReputation ?? new IpReputationConfig()) with { Url = url, Key = key, Threshold = threshold };
                if (repProp.TryGetProperty("crossValidate", out var cross))
                {
                    if (cross.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException("crossValidate 必须为布尔值");
                    rep = rep with { CrossValidate = cross.GetBoolean() };
                }
                if (repProp.TryGetProperty("queryIsc", out var isc))
                {
                    if (isc.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException("queryIsc 必须为布尔值");
                    rep = rep with { QueryIsc = isc.GetBoolean() };
                }
                if (repProp.TryGetProperty("cacheHours", out var hours))
                {
                    if (hours.ValueKind != JsonValueKind.Number || !hours.TryGetInt32(out var count) || count is < 1 or > 2160)
                        throw new ArgumentException("cacheHours 必须是 1–2160 的整数");
                    rep = rep.WithCacheHours(count);
                }
                else if (repProp.TryGetProperty("cacheDays", out var c))
                {
                    if (c.ValueKind != JsonValueKind.Number || !c.TryGetInt32(out var days) || days is < 1 or > 90)
                        throw new ArgumentException("cacheDays 必须是 1–90 的整数");
                    rep = rep.WithCacheHours(days * 24);
                }
                updated = updated with { IpReputation = rep };
            }
        }

        return updated;
    }

    internal static async Task<string> SyncRegionTimezoneAsync(
        string targetWindowsTimezone,
        ClaudeDamnStateStore stateStore,
        Func<string, CancellationToken, Task<JsonElement>> applyTimezone,
        CancellationToken cancellationToken,
        string? currentTimezoneOverride = null)
    {
        if (string.IsNullOrWhiteSpace(targetWindowsTimezone) ||
            !WindowsTimezoneMapper.IsKnownWindowsId(targetWindowsTimezone))
        {
            return "warn(未知Windows时区)";
        }

        string currentTz;
        if (string.IsNullOrWhiteSpace(currentTimezoneOverride))
        {
            TimeZoneInfo.ClearCachedData();
            currentTz = TimeZoneInfo.Local.Id;
        }
        else
        {
            currentTz = currentTimezoneOverride;
        }

        if (string.Equals(currentTz, targetWindowsTimezone, StringComparison.OrdinalIgnoreCase))
        {
            return "unchanged";
        }

        var state = stateStore.Load();
        var originalTz = state.TimezoneOverrideActive && !string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone)
            ? state.OriginalWindowsTimezone
            : currentTz;
        stateStore.Save(state with
        {
            TimezoneOverrideActive = true,
            OriginalWindowsTimezone = originalTz,
            AppliedWindowsTimezone = targetWindowsTimezone,
            TimezoneOverrideAt = DateTimeOffset.UtcNow
        });

        try
        {
            var response = await applyTimezone(targetWindowsTimezone, cancellationToken);
            if (response.TryGetProperty("ok", out var okProp) && okProp.GetBoolean())
            {
                return "ok";
            }

            var err = response.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                ? errProp.GetString() ?? "助手拒绝切换时区"
                : "助手拒绝切换时区";
            if (!state.TimezoneOverrideActive)
            {
                stateStore.Save(state);
            }

            return $"warn({err})";
        }
        catch (Exception ex)
        {
            if (!state.TimezoneOverrideActive)
            {
                stateStore.Save(state);
            }

            return $"warn({ex.Message})";
        }
    }

    // Nothing checks the CLI once it has left the gateway, so a block left behind could never be lifted.
    private static async Task ClearCliBlockAsync(ClaudeDamnCliContext ctx, CancellationToken token)
    {
        if (!ctx.StateStore.Load().CliBlocked) return;
        var response = await ctx.SendHelper("cli-clear-block", token);
        if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("未能解除 Claude CLI 阻断，请重连管理员助手后重试。");
        ctx.StateStore.Save(ctx.StateStore.Load().WithoutCliBlock());
    }

    private static void WriteUsage(TextWriter writer)
    {
        var sb = new StringBuilder();
        sb.AppendLine("claude-damn.Cli 用法：");
        sb.AppendLine("  check | checkdetail | check-item <check-id>   (cli- 开头的行只属于 Claude CLI)");
        sb.AppendLine("  routing-preview [json] | routing-scope | check-item claude-routing");
        sb.AppendLine("  routing-simulate <current.json> [proposed.json]");
        sb.AppendLine("  routing-acceptance <records.json>");
        sb.AppendLine("  live-audit [--t3] | disconnect-test | wfp-loopback-test");
        sb.AppendLine("  gateway-start --claude-only | gateway-start --system-tun (系统路由与 DNS) | gateway-status | gateway-flow | gateway-stop | gateway-disable");
        sb.AppendLine("  gateway-cli [on|t3|off|status] | claude [参数...]   (on 接入全部独立 CLI，t3 仅保护 T3 Code 专用程序)");
        sb.AppendLine("  gateway-ssh [on|off|status]   (Claude 里的 ssh 走独立网关，自动维护 ~/.ssh/config 末尾的几行)");
        sb.AppendLine("  ssh-config   (只输出这几行，供手动添加)");
        sb.AppendLine("  t3-check   (逐项检查 T3 Code 的 Claude 提供方)");
        sb.AppendLine("  gateway-browser [on|off|status]   (浏览器访问 Claude 相关域名时走独立网关)");
        sb.AppendLine("  browser [网址]   (打开 Claude 专用窗口，窗口内的所有网站都走独立网关。支持 https:// 网址和本机网页)");
        sb.AppendLine("  " + PrivacyGuard.Help);
        sb.AppendLine("  session-audit [1|7|30]   (只在本机分析 Claude Code 工具记录，默认近 24 小时)");
        sb.AppendLine("  network-history [1|7|30] | block-history [1|7|30]   (block-history 列出每次阻断的原因)");
        sb.AppendLine("  route <域名或网址>   (查询 Clash 命中的规则、节点，以及独立网关会不会拒绝)");
        sb.AppendLine("  direct-attempts   (列出 WFP 拒绝事件和拦截阶段)");
        sb.AppendLine("  gateway-tools status | set <Python 或 SSH 的完整路径>... [--confirm-shared] | off");
        sb.AppendLine("  status | switch <A|B|C|D> [--no-launch]");
        sb.AppendLine("  set-region | get-client | set-client <mode>");
        sb.AppendLine("  get-flclash-controller | set-flclash-controller <port|127.0.0.1:port|auto>");
        sb.AppendLine("  get-clash-folder | set-clash-folder <文件夹|auto>   (便携版 Clash 的配置文件夹)");
        sb.AppendLine("  rules-status | cli-info | privacy-audit | domain-audit | open-safe <http(s)://url>");
        sb.AppendLine("  desktop-privacy [--save-baseline]");
        sb.AppendLine("  diagnose-proxy [--proxy <url> | --config <file.json>]");
        sb.AppendLine("  snapshot-export <A|B|C|D> <file.csnap>   (密码经 stdin 传入)");
        sb.AppendLine("  snapshot-import <file.csnap> <A|B|C|D>   (密码经 stdin 传入)");
        sb.AppendLine("  get-check-config | set-check-config '<json>' | export-diagnostics <file.zip>");
        sb.AppendLine("  tcp-only-enable | tcp-only-status | tcp-only-disable");
        writer.Write(sb.ToString());
    }
}
