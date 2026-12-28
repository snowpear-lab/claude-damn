using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClaudeDamn.Core;

namespace ClaudeDamn.Helper;

internal sealed record HelperFirewallStatus(
    bool ApiOk,
    int ActiveRuleCount,
    string Detail,
    bool? PolicyEffective = null,
    HelperTcpOnlyStatus? TcpOnly = null);

internal sealed record HelperTcpOnlyStatus(string State, string Detail, int RuleCount = 0);

internal sealed record HelperWfpStatus(
    string State,
    string Detail,
    int ExecutableCount);

internal sealed record HelperWfpEnableResult(
    bool Success,
    string Detail,
    int PathCount,
    int TerminatedCount,
    int RemainingCount);

internal sealed record HelperRequest(
    string Token,
    string Command,
    IReadOnlyList<string>? Paths = null,
    IReadOnlyList<int>? ProcessIds = null,
    string? TimezoneId = null,
    string? AdapterGuid = null,
    bool AllowLoopback = false,
    IReadOnlyList<string>? AdapterNames = null,
    int? AppProcessId = null);

internal interface IHelperSystemExecutor
{
    string CurrentUserSid { get; }
    int CurrentProcessId { get; }
    string GetExpectedToken();
    IReadOnlyList<string> DiscoverClaudeExecutablePaths();
    bool IsAllowedClaudePath(string path);
    IReadOnlyList<ProcessInfo> FindCurrentUserClaudeProcesses();
    Task<string> ReadTimezoneAsync();
    Task SetTimezoneAsync(string timezoneId);
    HelperFirewallStatus QueryFirewallGroupStatus(string groupName);
    Task ClearFirewallGroupAsync(string groupName);
    Task ClearAllClaudeDamnFirewallRulesAsync(string rulePrefix);
    Task AddFirewallBlockRuleAsync(string ruleName, string groupName, string programPath);
    Task AddFirewallPackageBlockRuleAsync(string groupName) => Task.CompletedTask;
    Task<(int Terminated, int Remaining)> TerminateProcessesAsync(IReadOnlyList<int> processIds);
    // The standalone CLI side (T3 Code), always separate from the Desktop processes above.
    IReadOnlyList<string> DiscoverCliExecutablePaths() => [];
    Task<(int Terminated, int Remaining)> TerminateCliProcessesAsync(bool t3Only) => Task.FromResult((0, 0));
    HelperWfpStatus QueryWfpDetailedSafe(string? adapterGuid, bool allowLoopback);
    HelperWfpStatus QueryWfpDetailed(string? adapterGuid, bool allowLoopback);
    Task<HelperWfpEnableResult> EnableWfpAsync(string? adapterGuid, IReadOnlyList<string> extraPaths, bool allowLoopback);
    Task<string?> TestWfpLoopbackAsync();
    void DisableWfp();
    void BlockGatewayTraffic(bool desktopOnly);
    Task FlushDnsAsync();
    Task DisableIpv6AdaptersAsync(IReadOnlyList<string> adapterNames);
    HelperTcpOnlyStatus QueryTcpOnlyStatus(string groupName);
    Task<HelperTcpOnlyStatus> EnableTcpOnlyAsync(string groupName);
    Task DisableTcpOnlyAsync(string groupName);
}

internal sealed class HelperCommandDispatcher
{
    public static readonly string RulePrefix = InstallationIdentity.Id + ".";

    private readonly IHelperSystemExecutor _executor;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly object _statusGate = new();
    private Task<HelperFirewallStatus>? _firewallRead;
    private string? _readingGroup;
    private Guid? _readingSession;

    // Concurrent CLI and monitor polls share an in-flight COM scan. Never reuse
    // a completed scan, even when the previous request was only milliseconds ago.
    private Task<HelperFirewallStatus> ReadFirewallAsync(string group, Guid? pending)
    {
        lock (_statusGate)
        {
            // Never use a scan started before a transport failure to release its hold.
            if (_readingGroup == group && _readingSession == pending && _firewallRead is { IsCompleted: false })
                return _firewallRead;
            _readingGroup = group;
            _readingSession = pending;
            return _firewallRead = Task.Run(() => _executor.QueryFirewallGroupStatus(group));
        }
    }
    private readonly SemaphoreSlim _testLock = new(1, 1);
    private int _tcpOnlyRefreshPending = 1;

    private HelperTcpOnlyStatus TcpOnlyStatus(string group, HelperTcpOnlyStatus? sampled = null)
    {
        var status = sampled ?? _executor.QueryTcpOnlyStatus(group);
        return status.State == "active" && Volatile.Read(ref _tcpOnlyRefreshPending) != 0
            ? status with { State = "stale", Detail = "助手重启或刷新尚未完成，需要重新应用并验证旧会话退出" } : status;
    }

    private readonly IManagedGateway? _gateway;
    private readonly Action<int>? _followApp;

    public HelperCommandDispatcher(IHelperSystemExecutor executor, IManagedGateway? gateway = null, Action<int>? followApp = null)
    {
        _followApp = followApp;
        _executor = executor;
        _gateway = gateway;
    }

    public async Task<int> RunCleanupAllAsync(string? statePath)
    {
        var hadError = false;
        try
        {
            _executor.DisableWfp();
        }
        catch
        {
            hadError = true;
        }

        try
        {
            await _executor.ClearAllClaudeDamnFirewallRulesAsync(RulePrefix);
        }
        catch
        {
            hadError = true;
        }

        try
        {
            var store = new ClaudeDamnStateStore(statePath);
            var state = store.Load();
            if (state.TimezoneOverrideActive &&
                !string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone) &&
                WindowsTimezoneMapper.IsKnownWindowsId(state.OriginalWindowsTimezone))
            {
                await _executor.SetTimezoneAsync(state.OriginalWindowsTimezone);
                store.Save(state.WithoutCliBlock() with
                {
                    Blocked = false,
                    TripReason = string.Empty,
                    BlockedAt = null,
                    TimezoneOverrideActive = false,
                    OriginalWindowsTimezone = null,
                    AppliedWindowsTimezone = null,
                    TimezoneOverrideAt = null
                });
            }
            else if (state.Blocked || state.CliBlocked)
            {
                store.Save(state.WithoutCliBlock() with { Blocked = false, TripReason = string.Empty, BlockedAt = null });
            }
        }
        catch
        {
            hadError = true;
        }

        return hadError ? 1 : 0;
    }

    public async Task<object> HandleLineAsync(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return new { ok = false, error = "空命令" };
        }

        try
        {
            var request = JsonSerializer.Deserialize<HelperRequest>(
                line,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var expectedToken = _executor.GetExpectedToken();
            if (request is null ||
                !ConstantTimeEquals(request.Token, expectedToken) ||
                request.Command is not (
                    "status" or
                    "apply-block" or
                    "clear-block" or
                    "terminate-tree" or
                    "cli-block" or
                    "cli-block-t3" or
                    "cli-clear-block" or
                    "get-timezone" or
                    "apply-timezone" or
                    "restore-timezone" or
                    "wfp-loopback-test" or
                    "wfp-status" or
                    "wfp-enable" or
                    "wfp-disable" or
                    "gateway-start" or
                    "gateway-start-claude" or
                    "gateway-status" or
                    "gateway-flow" or
                    "gateway-probe" or
                    "gateway-recheck" or
                    "gateway-status-retry" or
                    "gateway-stop" or
                    "gateway-disable" or
                    "tcp-only-enable" or
                    "tcp-only-refresh" or
                    "tcp-only-status" or
                    "tcp-only-disable" or
                    "flush-dns" or
                    "disable-ipv6-adapters"))
            {
                return new { ok = false, error = "未知命令或认证失败" };
            }

            if (request.AppProcessId is { } app) _followApp?.Invoke(app);

            var sid = string.IsNullOrWhiteSpace(_executor.CurrentUserSid) ? "unknown" : _executor.CurrentUserSid;
            var groupName = RulePrefix + sid.Replace('\\', '_');

            // Read-only commands execute immediately without waiting behind slow mutating commands
            if (request.Command == "gateway-flow")
            {
                var relay = _gateway?.Independent;
                return new { ok = relay?.Online == true, supportsGatewayRouteGuard = true,
                    flow = relay?.Online == true ? relay.Snapshot() : null };
            }
            if (request.Command is "gateway-probe" or "gateway-recheck")
            {
                var relay = _gateway?.Independent;
                // The app may see an expired reading before the gateway's own watch does. Pause first, then probe.
                relay?.RevalidateExit();
                var health = relay is null ? new GatewayHealth(false, "独立网关未启动")
                    : await relay.ProbeAsync(recheckOnly: request.Command == "gateway-recheck");
                return new { ok = health.Ready, supportsGatewayRouteGuard = true, health };
            }
            if (request.Command == "gateway-status")
            {
                if (_gateway?.Independent is { } relay)
                {
                    var verified = relay.Verified(out var t3OnlyBound);
                    var snapshot = relay.Snapshot();
                    return new { ok = verified && snapshot.Health?.Ready == true, mode = "claude-only", online = relay.Online,
                        supportsGatewayRouteGuard = true, supportsGatewayCli = true, supportsCliBlock = true,
                        supportsGatewayTools = true, supportsT3Only = true, t3OnlyBound,
                        wfpState = verified ? "active" : "unavailable", flow = snapshot };
                }
                if (_gateway?.IndependentRequested == true)
                    return new { ok = false, mode = "claude-only", online = false, detail = "独立网关未启动，请重新启用" };
                var id = _gateway?.Adapter?.ToString();
                var online = _gateway?.Matches(id, false) == true;
                var state = _executor.QueryWfpDetailedSafe(id, false);
                return new { ok = online && state.State == "active", online, adapterGuid = id,
                    wfpState = state.State, detail = online ? state.Detail : "托管网关未就绪" };
            }
            if (request.Command is "status" or "gateway-status-retry")
            {
                var relay = _gateway?.Independent;
                var retry = request.Command == "gateway-status-retry";
                if (retry && relay == null)
                    return new { ok = false, error = "独立网关未运行，无法暂停复核" };
                var started = Stopwatch.GetTimestamp();
                var pending = retry ? relay!.PauseForStatus() : relay?.PendingStatus;
                var scan = ReadFirewallAsync(groupName, pending);
                if (pending.HasValue) await scan;
                var t3OnlyBound = false;
                var wfp = relay != null
                    ? relay.Verified(out t3OnlyBound) ? new HelperWfpStatus("active", "独立网关 · 仅专用回环 TCP 端口", 0)
                        : new HelperWfpStatus("unavailable", "独立网关的 WFP 绑定未通过复核，已暂停转发", 0)
                    : _executor.QueryWfpDetailedSafe(request.AdapterGuid, request.AllowLoopback);
                var fw = await scan;
                var tcpOnly = TcpOnlyStatus(groupName + ".TcpOnly", fw.TcpOnly);
                var timezone = await _executor.ReadTimezoneAsync();
                if (pending is { } session && wfp.State == "active" && fw.ApiOk && fw.PolicyEffective == true)
                {
                    if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(retry ? 3 : 5))
                        return new { ok = false, error = "防护复核超时，保持暂停转发" };
                    if (relay != _gateway?.Independent || !relay!.ConfirmStatus(session))
                        return new { ok = false, error = "防护复核期间网关会话已变化" };
                }
                return new
                {
                    ok = true,
                    command = request.Command,
                    group = groupName,
                    timezoneId = timezone,
                    wfpState = wfp.State,
                    wfpDetail = wfp.Detail,
                    supportsGatewayMonitoring = true,
                    supportsGatewayRouteGuard = true,
                    supportsGatewayCli = true,
                    supportsCliBlock = true,
                    supportsGatewayTools = true, supportsT3Only = true,
                    t3OnlyBound,
                    desktopBlocked = relay?.DesktopBlocked == true,
                    cliBlocked = relay?.CliBlocked == true,
                    gatewayReady = _gateway?.Matches(request.AdapterGuid, request.AllowLoopback) == true,
                    firewallApiOk = fw.ApiOk,
                    firewallActiveRuleCount = fw.ActiveRuleCount,
                    firewallDetail = fw.Detail,
                    firewallPolicyEffective = fw.PolicyEffective,
                    tcpOnlyState = tcpOnly.State,
                    tcpOnlyDetail = tcpOnly.Detail,
                    helperDetail = $"受限命名管道在线（PID={_executor.CurrentProcessId}，版本 {typeof(HelperCommandDispatcher).Assembly.GetName().Version}，观测于 {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}）"
                };
            }

            if (request.Command == "tcp-only-status")
            {
                var status = TcpOnlyStatus(groupName + ".TcpOnly");
                return new { ok = true, tcpOnlyState = status.State, tcpOnlyDetail = status.Detail, detail = status.Detail };
            }

            if (request.Command == "get-timezone")
            {
                return new
                {
                    ok = true,
                    command = request.Command,
                    timezoneId = await _executor.ReadTimezoneAsync()
                };
            }

            if (request.Command == "wfp-status")
            {
                var wfp = _executor.QueryWfpDetailed(request.AdapterGuid, request.AllowLoopback);
                return new
                {
                    ok = true,
                    command = request.Command,
                    wfpState = wfp.State,
                    detail = wfp.Detail,
                    paths = wfp.ExecutableCount
                };
            }

            if (request.Command == "wfp-loopback-test")
            {
                // A diagnostic must never delay an emergency block.
                if (!_testLock.Wait(0)) return new { ok = false, error = "WFP 自测正在运行" };
                try
                {
                    var error = await _executor.TestWfpLoopbackAsync();
                    return new { ok = error is null, error, detail = error ?? "助手 IPv4 / IPv6 回环先连通、再拒绝、最后恢复" };
                }
                finally { _testLock.Release(); }
            }

            // Mutating commands are serialized to prevent concurrent firewall/WFP/timezone races
            await _mutationLock.WaitAsync();
            try
            {
                if (request.Command is "gateway-start" or "gateway-start-claude" or "gateway-stop" or "gateway-disable")
                    return await ChangeGatewayAsync(request.Command);
                if (request.Command is "cli-block" or "cli-block-t3")
                    return await BlockCliAsync(groupName + ".Cli", request.Command == "cli-block-t3");
                if (request.Command == "cli-clear-block")
                {
                    // Keep refusing the CLI if its rules could not be removed.
                    await _executor.ClearFirewallGroupAsync(groupName + ".Cli");
                    _gateway?.Independent?.BlockCli(false);
                    return new { ok = true, detail = "已解除 Claude CLI 阻断" };
                }
                if (request.Command is "wfp-enable" or "wfp-disable" &&
                    _gateway is not null && (_gateway.HasSession || _gateway.Requested || _gateway.IndependentRequested) &&
                    (request.Command == "wfp-disable" || !_gateway.Matches(request.AdapterGuid, request.AllowLoopback)))
                    return new { ok = false, error = "托管网关禁止解绑、回环或切换到其他网卡，请先执行 gateway-disable" };
                if (request.Command == "tcp-only-refresh")
                {
                    var group = groupName + ".TcpOnly";
                    bool Running() => _executor.FindCurrentUserClaudeProcesses().Any(p =>
                        string.IsNullOrEmpty(p.UserSid) || string.Equals(p.UserSid, sid, StringComparison.OrdinalIgnoreCase));
                    var before = TcpOnlyStatus(group);
                    if (before.State != "stale" || Running())
                        return new { ok = before.State == "active", tcpOnlyState = before.State, detail = before.Detail };
                    Interlocked.Exchange(ref _tcpOnlyRefreshPending, 1);
                    var applied = await _executor.EnableTcpOnlyAsync(group);
                    var verified = _executor.QueryTcpOnlyStatus(group);
                    var success = applied.State == "active" && verified.State == "active" && !Running();
                    if (success) Interlocked.Exchange(ref _tcpOnlyRefreshPending, 0);
                    return new { ok = success, tcpOnlyState = success ? "active" : "stale", detail = verified.Detail };
                }
                if (request.Command == "tcp-only-enable")
                {
                    Interlocked.Exchange(ref _tcpOnlyRefreshPending, 1);
                    var existing = _executor.FindCurrentUserClaudeProcesses()
                        .Where(process => string.IsNullOrEmpty(process.UserSid) ||
                                          string.Equals(process.UserSid, sid, StringComparison.OrdinalIgnoreCase))
                        .Select(process => process.ProcessId).ToArray();
                    var (_, oldRemaining) = await _executor.TerminateProcessesAsync(existing);
                    if (oldRemaining > 0)
                        return new { ok = false, error = "既有 Claude 会话未退出，TCP-only 刷新已中止", tcpOnlyState = "stale" };
                    var status = await _executor.EnableTcpOnlyAsync(groupName + ".TcpOnly");
                    var pids = _executor.FindCurrentUserClaudeProcesses()
                        .Where(process => string.IsNullOrEmpty(process.UserSid) ||
                                          string.Equals(process.UserSid, sid, StringComparison.OrdinalIgnoreCase))
                        .Select(process => process.ProcessId).ToArray();
                    var (_, remaining) = status.State == "active"
                        ? await _executor.TerminateProcessesAsync(pids) : (0, 0);
                    var after = _executor.QueryTcpOnlyStatus(groupName + ".TcpOnly");
                    var succeeded = status.State == "active" && after.State == "active" && remaining == 0;
                    if (succeeded)
                        Interlocked.Exchange(ref _tcpOnlyRefreshPending, 0);
                    return new
                    {
                        ok = succeeded,
                        tcpOnlyState = remaining > 0 ? "stale" : after.State,
                        tcpOnlyDetail = after.Detail,
                        error = succeeded ? "" : remaining > 0 ? "既有 Claude 会话未退出，拒绝宣称 TCP-only 已完成" : after.Detail,
                        detail = after.Detail
                    };
                }
                if (request.Command == "tcp-only-disable")
                {
                    await _executor.DisableTcpOnlyAsync(groupName + ".TcpOnly");
                    var after = _executor.QueryTcpOnlyStatus(groupName + ".TcpOnly");
                    var disabled = after.State == "off";
                    return new
                    {
                        ok = disabled,
                        tcpOnlyState = after.State,
                        tcpOnlyDetail = after.Detail,
                        detail = after.Detail,
                        error = disabled ? "" : "TCP-only 托管规则未能清理"
                    };
                }
                var paths = (request.Paths ?? Array.Empty<string>())
                    .Where(_executor.IsAllowedClaudePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (request.Command == "apply-block")
                {
                    // The gateway first: it ends open streams at once, whatever the firewall does with loopback.
                    _gateway?.Independent?.BlockDesktop(true);
                    var discovered = _executor.DiscoverClaudeExecutablePaths();
                    var allBlockPaths = paths
                        .Concat(discovered)
                        .Where(_executor.IsAllowedClaudePath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    // Idempotent clear before re-adding so repeated triggers never pile up duplicate rules
                    await _executor.ClearFirewallGroupAsync(groupName);
                    foreach (var path in allBlockPaths)
                    {
                        var ruleName = groupName + "." + HashPath(path);
                        await _executor.AddFirewallBlockRuleAsync(ruleName, groupName, path);
                    }
                    await _executor.AddFirewallPackageBlockRuleAsync(groupName);

                    return new { ok = true, command = request.Command, paths = allBlockPaths.Length, group = groupName };
                }

                if (request.Command == "clear-block")
                {
                    // Keep refusing Desktop if its rules could not be removed.
                    await _executor.ClearFirewallGroupAsync(groupName);
                    _gateway?.Independent?.BlockDesktop(false);
                    return new { ok = true, command = request.Command, paths = 0, group = groupName };
                }

                if (request.Command == "terminate-tree")
                {
                    var requestedIds = (request.ProcessIds ?? Array.Empty<int>()).Distinct().ToHashSet();
                    var ownedClaudeProcesses = _executor.FindCurrentUserClaudeProcesses();
                    var allowedIds = ownedClaudeProcesses
                        .Where(p =>
                            requestedIds.Contains(p.ProcessId) &&
                            (string.IsNullOrEmpty(p.UserSid) || string.Equals(p.UserSid, sid, StringComparison.OrdinalIgnoreCase)))
                        .Select(p => p.ProcessId)
                        .Distinct()
                        .ToArray();
                    var rejectedCount = requestedIds.Count - allowedIds.Length;
                    var (terminated, remaining) = await _executor.TerminateProcessesAsync(allowedIds);
                    return new
                    {
                        ok = true,
                        command = request.Command,
                        terminated,
                        remaining,
                        rejected = rejectedCount
                    };
                }

                if (request.Command is "apply-timezone" or "restore-timezone")
                {
                    var timezoneId = request.TimezoneId?.Trim() ?? string.Empty;
                    if (!WindowsTimezoneMapper.IsKnownWindowsId(timezoneId))
                    {
                        return new { ok = false, error = "未知或不支持的 Windows 时区 ID" };
                    }

                    await _executor.SetTimezoneAsync(timezoneId);
                    return new
                    {
                        ok = true,
                        command = request.Command,
                        timezoneId = await _executor.ReadTimezoneAsync()
                    };
                }

                if (request.Command == "wfp-enable")
                {
                    var result = await _executor.EnableWfpAsync(request.AdapterGuid, paths, request.AllowLoopback);
                    if (!result.Success)
                    {
                        return new { ok = false, error = result.Detail };
                    }

                    return new
                    {
                        ok = true,
                        command = request.Command,
                        wfpState = "active",
                        paths = result.PathCount,
                        allowLoopback = request.AllowLoopback,
                        terminatedCount = result.TerminatedCount,
                        remainingCount = result.RemainingCount,
                        detail = result.Detail
                    };
                }

                if (request.Command == "wfp-disable")
                {
                    _executor.DisableWfp();
                    return new
                    {
                        ok = true,
                        command = request.Command,
                        wfpState = "off",
                        detail = "WFP 内核出站锁已移除"
                    };
                }

                if (request.Command == "flush-dns")
                {
                    await _executor.FlushDnsAsync();
                    return new
                    {
                        ok = true,
                        command = request.Command,
                        detail = "系统 DNS 解析缓存已刷新"
                    };
                }

                if (request.Command == "disable-ipv6-adapters")
                {
                    var adapterNames = (request.AdapterNames ?? Array.Empty<string>())
                        .Select(name => name?.Trim() ?? string.Empty)
                        .Where(IsSafeAdapterName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (adapterNames.Length == 0)
                    {
                        return new { ok = false, error = "未提供需要禁用 IPv6 绑定的网卡名称" };
                    }

                    await _executor.DisableIpv6AdaptersAsync(adapterNames);
                    return new
                    {
                        ok = true,
                        command = request.Command,
                        disabled = adapterNames.Length,
                        detail = $"已禁用 {adapterNames.Length} 个非 VPN 网卡的 IPv6 绑定：{string.Join("、", adapterNames)}"
                    };
                }

                return new { ok = false, error = "未知命令" };
            }
            finally
            {
                _mutationLock.Release();
            }
        }
        catch (Exception exception)
        {
            return new { ok = false, error = exception.GetType().Name + ": " + exception.Message };
        }
    }

    // Cuts the standalone CLI only. Desktop's rules, processes and gateway streams are not touched.
    private async Task<object> BlockCliAsync(string group, bool t3Only)
    {
        // The gateway first: it ends open streams at once and refuses a session T3 Code restarts.
        _gateway?.Independent?.BlockCli(true);
        // Read before ending them, because a copy only T3 Code knows is found by its running process.
        string[] paths = t3Only ? [T3CodeLauncher.DedicatedExecutable]
            : _executor.DiscoverCliExecutablePaths().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var (terminated, _) = await _executor.TerminateCliProcessesAsync(t3Only);
        await _executor.ClearFirewallGroupAsync(group);
        foreach (var path in paths)
            await _executor.AddFirewallBlockRuleAsync(group + "." + HashPath(path), group, path);
        var (late, remaining) = await _executor.TerminateCliProcessesAsync(t3Only);
        return new
        {
            ok = remaining == 0, terminated = terminated + late, remaining, paths = paths.Length,
            error = remaining == 0 ? "" : $"仍有 {remaining} 个 Claude CLI 进程未退出"
        };
    }

    private async Task<object> ChangeGatewayAsync(string command)
    {
        if (_gateway is null || (!_gateway.Requested && !_gateway.IndependentRequested && !_gateway.HasSession))
            return new { ok = false, error = "尚未选择托管网关模式" };
        if ((command == "gateway-start-claude" && (!_gateway.IndependentRequested || _gateway.Requested)) ||
            (command == "gateway-start" && (!_gateway.Requested || _gateway.IndependentRequested)))
            return new { ok = false, error = "启动命令与当前网关模式不一致，已取消切换" };
        // Independent mode authorizes existing Desktop and bundled Claude Code
        // processes by current-user ownership and their live 127.0.0.1:37429
        // endpoint. System TUN startup still requires a clean process tree.
        if (command != "gateway-start-claude" && _executor.FindCurrentUserClaudeProcesses().Count != 0)
            return new { ok = false, error = "请完全退出 Claude 后再切换网关" };
        if (command == "gateway-disable")
        {
            _gateway.Dispose();
            _executor.DisableWfp();
            return new { ok = true, detail = "托管网关已退出，WFP 已移除" };
        }

        var desktopOnly = command == "gateway-start-claude" || _gateway.IndependentRequested || _gateway.Independent != null;
        if (_gateway.Independent != null) _gateway.Dispose();
        if (command == "gateway-stop")
        {
            try { _executor.BlockGatewayTraffic(desktopOnly); }
            finally { _gateway.Dispose(); }
            return new { ok = true, detail = "托管网关已停止，保留 WFP 全阻断" };
        }

        _executor.BlockGatewayTraffic(desktopOnly);
        try
        {
            if (command == "gateway-start-claude")
            {
                await _gateway.StartIndependentAsync();
                return new { ok = true, mode = "claude-only", detail = "独立网关已启动，出口复核通过前暂停转发" };
            }
            var id = (await _gateway.StartAsync()).ToString();
            if (!_gateway.Matches(id, false)) throw new InvalidOperationException("托管接口未就绪");
            var result = await _executor.EnableWfpAsync(id, [], false);
            if (!result.Success || result.RemainingCount != 0 || !_gateway.Matches(id, false) ||
                _executor.QueryWfpDetailed(id, false).State != "active")
                throw new InvalidOperationException("未能确认托管网关与 WFP 绑定或旧连接未退出：" + result.Detail);
            return new { ok = true, adapterGuid = id, detail = "托管 TUN 与 WFP 已绑定，请执行完整体检确认上游出口" };
        }
        catch
        {
            try { _executor.BlockGatewayTraffic(desktopOnly); }
            finally { _gateway.Dispose(); }
            throw;
        }
    }

    public static string HashPath(string path)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        return Convert.ToHexString(bytes)[..16];
    }

    public static bool IsSafeAdapterName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.Length <= 256 &&
        !name.Any(char.IsControl);

    private static bool ConstantTimeEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }
}

internal sealed partial class WindowsHelperSystemExecutor : IHelperSystemExecutor
{
    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool DnsFlushResolverCache();

    public string CurrentUserSid => WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
    public int CurrentProcessId => Environment.ProcessId;
    public string GetExpectedToken() => new PipeTokenStore().GetOrCreate();
    public IReadOnlyList<string> DiscoverClaudeExecutablePaths() => ClaudeInstallDiscovery.Discover(forceRefresh: true).ExecutablePaths;
    public bool IsAllowedClaudePath(string path) => ClaudeInstallDiscovery.IsAllowedClaudeProgramPath(path);
    public IReadOnlyList<ProcessInfo> FindCurrentUserClaudeProcesses() => new WindowsProcessInspector().FindClaudeProcessTree();

    public Task<string> ReadTimezoneAsync()
    {
        TimeZoneInfo.ClearCachedData();
        return Task.FromResult(TimeZoneInfo.Local.Id);
    }

    public Task SetTimezoneAsync(string timezoneId) =>
        RunProcessAsync("tzutil.exe", "/s", timezoneId);

    public HelperFirewallStatus QueryFirewallGroupStatus(string groupName)
    {
        // One COM enumeration per status request. Both decisions must refer to
        // the same live policy, with separate counts for the two rule groups.
        var tcpGroup = groupName + ".TcpOnly";
        var evidence = _firewall.Read(groupName, tcpGroup);
        var active = evidence.Rules.Count(rule => rule.Enabled &&
            string.Equals(rule.Group, groupName, StringComparison.OrdinalIgnoreCase));
        return new(evidence.Readable, active, evidence.Detail, evidence.Effective, QueryTcpOnlyStatus(tcpGroup, evidence));
    }

    public Task ClearFirewallGroupAsync(string groupName)
    {
        var policy = _firewall.Read(groupName);
        if (!policy.Readable) throw new InvalidOperationException(policy.Detail);
        foreach (var rule in policy.Rules.Where(rule => IsManagedBlockRule(rule.Name, groupName)))
            _firewall.Remove(rule.Name);
        return Task.CompletedTask;
    }

    public async Task ClearAllClaudeDamnFirewallRulesAsync(string rulePrefix)
    {
        var group = rulePrefix + CurrentUserSid.Replace('\\', '_');
        await ClearFirewallGroupAsync(group);
        await ClearFirewallGroupAsync(group + ".Cli");
        await DisableTcpOnlyAsync(group + ".TcpOnly");
    }

    public Task AddFirewallBlockRuleAsync(string ruleName, string groupName, string programPath)
    {
        _firewall.Add(new FirewallRuleEvidence(
            ruleName, groupName, programPath, "", true, 2, 0, 256, 7, "", "", "*", "*", "All", false, "",
            $"O:LSD:(A;;CC;;;{CurrentUserSid})"));
        return Task.CompletedTask;
    }

    public Task AddFirewallPackageBlockRuleAsync(string groupName)
    {
        var install = _discoverTcpOnly();
        if (string.IsNullOrWhiteSpace(install.PackageFamilyName)) return Task.CompletedTask;
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(install.PackageFamilyName, out var pointer));
        string packageSid;
        try { packageSid = new SecurityIdentifier(pointer).Value; }
        finally { FreeSid(pointer); }
        var ruleName = groupName + "." + HelperCommandDispatcher.HashPath("|" + packageSid);
        _firewall.Add(new FirewallRuleEvidence(
            ruleName, groupName, "", packageSid, true, 2, 0, 256, 7, "", "", "*", "*", "All", false, "",
            $"O:LSD:(A;;CC;;;{CurrentUserSid})"));
        return Task.CompletedTask;
    }

    public async Task<(int Terminated, int Remaining)> TerminateProcessesAsync(IReadOnlyList<int> processIds)
    {
        var terminated = 0;
        var requested = processIds.ToHashSet();
        foreach (var item in FindCurrentUserClaudeProcesses())
            if (requested.Contains(item.ProcessId) && WindowsProcessInspector.TryTerminateOwned(item)) terminated++;

        if (terminated > 0)
        {
            await Task.Delay(250);
        }

        var remaining = 0;
        var stillRunning = FindCurrentUserClaudeProcesses().Select(p => p.ProcessId).ToHashSet();
        foreach (var pid in processIds.Distinct())
        {
            if (stillRunning.Contains(pid))
            {
                remaining++;
            }
        }

        return (terminated, remaining);
    }

    public IReadOnlyList<string> DiscoverCliExecutablePaths() =>
        ClaudeInstallDiscovery.SelectedCliPaths().Concat(new WindowsProcessInspector().FindCliProcessTree()
            .Where(p => p.UserSid == CurrentUserSid && Path.IsPathFullyQualified(p.Path) &&
                Path.GetFileName(p.Path).Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Path)).ToArray();

    // One by one instead of whole trees: a Desktop opened from a CLI session belongs to the other side.
    public async Task<(int Terminated, int Remaining)> TerminateCliProcessesAsync(bool t3Only)
    {
        var inspector = new WindowsProcessInspector();
        var terminated = 0;
        for (var pass = 0; ; pass++)
        {
            var running = t3Only ? inspector.FindT3ProcessTree() : inspector.FindCliProcessTree();
            if (running.Count == 0 || pass == 3) return (terminated, running.Count);
            foreach (var item in running)
                if (WindowsProcessInspector.TryTerminateOwned(item)) terminated++;
            await Task.Delay(200);
        }
    }

    public HelperWfpStatus QueryWfpDetailedSafe(string? adapterGuidText, bool allowLoopback)
    {
        try
        {
            return QueryWfpDetailed(adapterGuidText, allowLoopback);
        }
        catch (Exception ex)
        {
            return new HelperWfpStatus("unknown", $"无法读取 WFP 状态：{ex.Message}", 0);
        }
    }

    public HelperWfpStatus QueryWfpDetailed(string? adapterGuidText, bool allowLoopback)
    {
        var install = ClaudeInstallDiscovery.Discover();
        ulong luid = 0;
        if (TryParseAdapterGuid(adapterGuidText, out var guid))
        {
            try
            {
                luid = WfpNetworkPolicy.InterfaceLuid(guid);
            }
            catch
            {
                luid = 0;
            }
        }

        using var policy = new WfpNetworkPolicy();
        var state = policy.Status(
            install.PackageFamilyName,
            install.NetworkPaths,
            luid,
            allowLoopback);
        if (state == "stale" && luid != 0)
        {
            install = ClaudeInstallDiscovery.Discover(forceRefresh: true);
            state = policy.Status(
                install.PackageFamilyName,
                install.NetworkPaths,
                luid,
                allowLoopback);
        }
        var detail = state switch
        {
            "active" => $"WFP 内核出站锁生效中（覆盖 {install.NetworkPaths.Count} 个程序" +
                        (allowLoopback ? "，允许回环" : "，严格 TUN-only") + "）",
            "stale" => "WFP 子层存在，但绑定的 TUN 网卡、Claude 版本或回环策略已过期（建议刷新 WFP）",
            _ => "WFP 内核出站锁未启用"
        };
        return new HelperWfpStatus(state, detail, install.NetworkPaths.Count);
    }

    public async Task<HelperWfpEnableResult> EnableWfpAsync(
        string? adapterGuidText,
        IReadOnlyList<string> extraPaths,
        bool allowLoopback)
    {
        if (!TryParseAdapterGuid(adapterGuidText, out var adapterGuid))
        {
            return new HelperWfpEnableResult(false, "缺少有效的 VPN/TUN 网卡 GUID，无法绑定 WFP 策略", 0, 0, 0);
        }

        var luid = WfpNetworkPolicy.InterfaceLuid(adapterGuid);
        if (luid == 0)
        {
            return new HelperWfpEnableResult(false, "无法将 VPN/TUN 网卡 GUID 转换为接口 LUID", 0, 0, 0);
        }

        var install = ClaudeInstallDiscovery.Discover(forceRefresh: true);
        var targetPaths = ClaudeInstallDiscovery.ResolveWfpTargetPaths(install.NetworkPaths, extraPaths);
        if (targetPaths.Count == 0)
        {
            return new HelperWfpEnableResult(false, "未发现已安装的 Claude Desktop 可执行文件（EXE 或 MSIX），无法应用 WFP 出站锁", 0, 0, 0);
        }

        using var policy = new WfpNetworkPolicy();
        policy.Apply(install.PackageFamilyName, targetPaths, luid, allowLoopback);
        var verifiedState = policy.Status(install.PackageFamilyName, targetPaths, luid, allowLoopback);
        if (!string.Equals(verifiedState, "active", StringComparison.OrdinalIgnoreCase))
        {
            return new HelperWfpEnableResult(
                false,
                $"WFP 规则已写入但立即复核状态为 {verifiedState}，请检查 Claude 安装路径与 TUN 接口",
                targetPaths.Count,
                0,
                0);
        }

        // Close pre-existing current-user Claude Desktop processes and verify exit so old sockets cannot bypass ALE_AUTH_CONNECT
        var existingPids = FindCurrentUserClaudeProcesses().Select(p => p.ProcessId).ToArray();
        var (terminated, remaining) = existingPids.Length > 0
            ? await TerminateProcessesAsync(existingPids)
            : (0, 0);

        var modeDesc = allowLoopback ? "TUN-only + 允许回环" : "严格 TUN-only";
        var pkgSuffix = string.IsNullOrWhiteSpace(install.PackageFamilyName) ? "）" : $" + MSIX {install.PackageFamilyName}）";
        var killSuffix = terminated > 0
            ? remaining > 0
                ? $"；已尝试关闭 {terminated} 个旧 Claude 进程，但仍有 {remaining} 个残留，请手动退出旧实例"
                : $"；已关闭 {terminated} 个旧 Claude 进程并确认退出"
            : string.Empty;
        return new HelperWfpEnableResult(
            true,
            $"WFP 内核出站锁已启用（{modeDesc}，覆盖 {targetPaths.Count} 个可执行文件{pkgSuffix}{killSuffix}",
            targetPaths.Count,
            terminated,
            remaining);
    }

    public void BlockGatewayTraffic(bool desktopOnly)
    {
        var install = ClaudeInstallDiscovery.Discover(forceRefresh: true);
        using var policy = new WfpNetworkPolicy();
        if (desktopOnly && !GatewayTools.FilesValid(install.GatewayToolPaths)) throw new InvalidOperationException(GatewayTools.NotBound);
        policy.BlockAll(install.PackageFamilyName, desktopOnly ? install.GatewayPaths : install.NetworkPaths);
    }

    public void DisableWfp()
    {
        using var policy = new WfpNetworkPolicy();
        policy.Remove();
    }

    public async Task FlushDnsAsync()
    {
        var flushed = false;
        try
        {
            flushed = DnsFlushResolverCache();
        }
        catch
        {
        }

        if (!flushed)
        {
            await RunProcessAsync("ipconfig.exe", "/flushdns");
        }
    }

    public async Task DisableIpv6AdaptersAsync(IReadOnlyList<string> adapterNames)
    {
        var lines = new List<string> { "$ErrorActionPreference = 'Stop'" };
        foreach (var name in adapterNames)
        {
            var escaped = EscapePowerShellString(name);
            lines.Add($"Disable-NetAdapterBinding -Name '{escaped}' -ComponentID ms_tcpip6 -ErrorAction Stop");
        }

        await RunPowerShellEncodedAsync(string.Join(Environment.NewLine, lines));
    }

    private static bool TryParseAdapterGuid(string? raw, out Guid guid)
    {
        guid = Guid.Empty;
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out guid) && guid != Guid.Empty;
    }

    private static Task<string> RunPowerShellEncodedAsync(string script) =>
        RunProcessAsync(
            "powershell.exe",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

    private static string EscapePowerShellString(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static Task<string> RunProcessAsync(string fileName, params string[] arguments) =>
        RunProcessWithTimeoutAsync(fileName, 15_000, arguments);

    internal static async Task<string> RunProcessWithTimeoutAsync(
        string fileName,
        int timeoutMs,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException($"无法启动 {fileName}");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(Math.Max(100, timeoutMs));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{fileName} 执行超时（>{timeoutMs} ms），已强制终止子进程");
        }

        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                ProcessDiagnostics.FormatFailure(fileName, process.ExitCode, output, error));
        }

        return output;
    }
}
