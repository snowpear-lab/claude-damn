using System.Net;

namespace ClaudeDamn.Core;

public enum ProtectionAction
{
    None,
    ApplyBlockAndTerminate,
    EnforceExistingBlockTerminateOnly,
    ClearBlock,
    StayBlocked
}

public sealed record ProtectionDecision(
    ProtectionAction Action,
    string TripReason,
    IReadOnlyList<CheckResult> BlockingFailures);

/// <summary>
/// Pure, testable Fail-Closed protection state machine.
/// Never auto-clears a block when Claude exits or on a lightweight tick;
/// recovery requires an explicit full-check pass (allowClearBlock=true).
/// </summary>
public static class ProtectionPolicyEvaluator
{
    internal static bool GatewayEvidenceCurrent(ClaudeDamnConfig config, NetworkSnapshot network, DateTimeOffset now) =>
        network.IndependentGateway is { Ready: true } health && health.Session != Guid.Empty &&
        health.IsFresh(now) && health.MatchesPolicy(config) &&
        (!config.ExitIpAllowlistEnabled || health.SupportsExitIpAllowlist) &&
        health.Ip == network.ExitIp && health.Country == network.ExitCountry &&
        config.WfpStrictEnabled && !config.WfpAllowLoopback && !config.ManagedGatewayEnabled &&
        !config.ClaudeRoutingEnabled && network.WfpPolicyState == "active";

    public static bool RoutingEvidenceCurrent(ClaudeDamnConfig config, ClaudeDamnReport? report, DateTimeOffset now) =>
        config.IndependentGatewayEnabled
            ? report is not null && GatewayEvidenceCurrent(config, report.Network, now) &&
              (!config.RequiresGatewayTelemetry || report.Network.IndependentGateway?.Telemetry?.Matches(config) == true) &&
              !report.Network.ProxyPathSkipped && GetEffectiveBlockingFailures(report).Count == 0
            : !config.ClaudeRoutingEnabled || (report is not null &&
            report.Checks.Any(item => item.Id == ClaudeDamnCheckIds.ClaudeRouting && item.Status == CheckStatus.Ok &&
                !item.Evidence.ContainsKey("stale")) &&
            ClaudeEgress.Evaluate(config, report.Network, now).Passed);

    public static TimeSpan RoutingValidity => ClaudeEgress.Validity;

    public static IReadOnlyList<CheckResult> GetEffectiveBlockingFailures(
        ClaudeDamnReport report,
        bool ignoreWebRtc = false) =>
        report.BlockingFailures
            .Where(check =>
                check.Id != ClaudeDamnCheckIds.WebRtc ||
                check.Status == CheckStatus.Fail)
            .ToArray();

    public static bool HasEffectiveUiStatus(
        ClaudeDamnReport report,
        CheckStatus status,
        bool ignoreWebRtc) =>
        report.Checks.Any(check =>
            check.Blocking &&
            check.Status == status &&
            !(ignoreWebRtc &&
              check.Id == ClaudeDamnCheckIds.WebRtc &&
              check.Status == CheckStatus.Unknown));

    public static string FormatTripReason(IReadOnlyList<CheckResult> failures) =>
        string.Join(
            "；",
            failures.Select(check =>
                $"{check.Title}（{check.Status}）：{check.Detail}"));

    /// <summary>
    /// The exit the gateway refuses only because the user has not confirmed it. Null when it breaks another rule too,
    /// such as the expected country: no confirmation may lift that.
    /// </summary>
    public static GatewayHealth? PendingExit(ClaudeDamnConfig config, GatewayHealth? health) =>
        config is { IndependentGatewayEnabled: true, ExitIpAllowlistEnabled: true } &&
        health is { Ready: false, Ip.Length: > 0 } && !config.AllowsExitIp(health.Ip) &&
        (health with { Ready = true }).MatchesPolicy(config with { ExitIpAllowlistEnabled = false }) ? health : null;

    /// <summary>
    /// The gateway has already stopped forwarding because its upstream dropped or its exit awaits confirmation, WFP and
    /// the firewall read back healthy and no connection bypasses the gateway. Claude is offline, so closing it can wait.
    /// </summary>
    public static bool CanWaitForGateway(ClaudeDamnConfig config, ClaudeDamnReport report, DateTimeOffset now) =>
        config is { IndependentGatewayEnabled: true, WfpStrictEnabled: true } &&
        report.Network is
        {
            HelperAlive: true, WfpPolicyState: "active", FirewallApiOk: true, FirewallPolicyEffective: true,
            IndependentGateway: { Ready: false } health
        } &&
        (health is { Recoverable: true, Ip: "" } && health.IsFresh(now) || PendingExit(config, health) is not null) &&
        GetEffectiveBlockingFailures(report).All(check => check.Id is ClaudeDamnCheckIds.ProxyClient or
            ClaudeDamnCheckIds.DefaultRoute or ClaudeDamnCheckIds.EgressIp);

    public static ProtectionDecision Evaluate(
        ClaudeDamnReport report,
        bool currentlyBlocked,
        bool ignoreWebRtc,
        bool allowClearBlock = false)
    {
        var failures = GetEffectiveBlockingFailures(report, ignoreWebRtc);
        var reason = FormatTripReason(failures);
        var hasClaude = report.ProtectedProcesses.Count > 0;

        if (!currentlyBlocked)
        {
            return failures.Count > 0 && hasClaude
                ? new ProtectionDecision(ProtectionAction.ApplyBlockAndTerminate, reason, failures)
                : new ProtectionDecision(ProtectionAction.None, reason, failures);
        }

        if (hasClaude && (!allowClearBlock || failures.Count > 0))
        {
            return new ProtectionDecision(ProtectionAction.EnforceExistingBlockTerminateOnly, reason, failures);
        }

        if (allowClearBlock && failures.Count == 0)
        {
            return new ProtectionDecision(ProtectionAction.ClearBlock, string.Empty, failures);
        }

        return new ProtectionDecision(ProtectionAction.StayBlocked, reason, failures);
    }

    public static bool ShouldAutoRefreshStaleWfp(ClaudeDamnConfig config, ClaudeDamnReport report) =>
        config.WfpStrictEnabled &&
        report.Network.HelperAlive &&
        (!report.Network.ProxyPathSkipped || report.Network.LocalPolicyPending) &&
        !string.IsNullOrWhiteSpace(report.Network.AdapterGuid) &&
        string.Equals(report.Network.WfpPolicyState, "stale", StringComparison.OrdinalIgnoreCase) &&
        report.ProtectedProcesses.Count == 0;

    public static (bool RefreshWfp, bool RefreshTcpOnly) NeedsRecoveryPolicyRefresh(
        ClaudeDamnConfig config,
        ClaudeDamnReport report)
    {
        if (!report.Network.HelperAlive || (report.Network.ProxyPathSkipped && !report.Network.LocalPolicyPending))
        {
            return (false, false);
        }

        var refreshWfp = config.WfpStrictEnabled &&
                         !string.IsNullOrWhiteSpace(report.Network.AdapterGuid) &&
                         (string.Equals(report.Network.WfpPolicyState, "stale", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(report.Network.WfpPolicyState, "off", StringComparison.OrdinalIgnoreCase));
        var refreshTcpOnly = config.TcpOnlyEnabled &&
                             (string.Equals(report.Network.TcpOnlyState, "stale", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(report.Network.TcpOnlyState, "off", StringComparison.OrdinalIgnoreCase));
        return (refreshWfp, refreshTcpOnly);
    }

    public static (bool RestoreStaleTimezone, bool RunFullCheck) PlanHelperReconnect(
        bool timezoneRecoveryReady,
        ClaudeDamnReport? lastReport) =>
        (!timezoneRecoveryReady,
         !timezoneRecoveryReady ||
         lastReport is null ||
         string.IsNullOrWhiteSpace(lastReport.Network.ExitWindowsTimezone));

    public static bool ShouldSyncTimezoneAfterReconnect(
        bool timezoneRecoveryReady,
        ClaudeDamnConfig config,
        ClaudeDamnReport? report) =>
        timezoneRecoveryReady &&
        report is not null &&
        !report.Network.ProxyPathSkipped &&
        report.Network.HelperAlive &&
        !config.IsCheckDisabled(ClaudeDamnCheckIds.Timezone) &&
        !string.IsNullOrWhiteSpace(report.Network.ExitWindowsTimezone) &&
        !string.Equals(
            report.Network.CurrentWindowsTimezone,
            report.Network.ExitWindowsTimezone,
            StringComparison.OrdinalIgnoreCase);

    public static LaunchGateDecision EvaluateLaunchGate(
        ClaudeDamnReport? report,
        bool currentlyBlocked,
        bool ignoreWebRtc)
    {
        if (currentlyBlocked)
        {
            return new LaunchGateDecision(
                false,
                "当前处于防火墙阻断锁定中，请先点击「检查并解除阻断」确认恢复后再启动 Claude",
                report is null ? Array.Empty<CheckResult>() : GetEffectiveBlockingFailures(report, ignoreWebRtc));
        }

        if (report is null)
        {
            return new LaunchGateDecision(
                false,
                "尚未完成环境检查，请先执行完整检查后再启动 Claude",
                Array.Empty<CheckResult>());
        }

        if (report.Network.ProxyPathSkipped)
        {
            var skippedFailures = GetEffectiveBlockingFailures(report, ignoreWebRtc);
            return new LaunchGateDecision(
                false,
                report.Network.IndependentGateway?.Detail ??
                skippedFailures.FirstOrDefault(check => check.Id == ClaudeDamnCheckIds.ClaudeRouting)?.Detail ??
                    "代理客户端或 VPN/TUN 网卡未就绪，已拒绝启动 Claude 以防直连暴露",
                skippedFailures);
        }

        var failures = GetEffectiveBlockingFailures(report, ignoreWebRtc);
        if (failures.Count > 0)
        {
            return new LaunchGateDecision(
                false,
                FormatTripReason(failures),
                failures);
        }

        return new LaunchGateDecision(
            true,
            "环境安全检查全部通过，允许启动 Claude Desktop",
            Array.Empty<CheckResult>());
    }
}

public sealed class ClaudeDamnCheckEngine
{
    private readonly IEnvironmentProbe _probe;
    private readonly IProcessInspector _processInspector;
    private readonly IWebRtcBrowserProbe? _browserProbe;
    private readonly IClaudeDamnClock _clock;
    internal TimeSpan ConnectionRecheckDelay { get; init; } = TimeSpan.FromSeconds(1);
    private WebRtcBrowserResult? _lastBrowserWebRtc;
    private bool _hasCompletedFullCheck;
    private bool _connectNeedsRecheck;

    public ClaudeDamnCheckEngine(
        IEnvironmentProbe probe,
        IProcessInspector processInspector,
        IClaudeDamnClock? clock = null)
        : this(probe, processInspector, null, clock)
    {
    }

    public ClaudeDamnCheckEngine(
        IEnvironmentProbe probe,
        IProcessInspector processInspector,
        IWebRtcBrowserProbe? browserProbe,
        IClaudeDamnClock? clock = null)
    {
        _probe = probe;
        _processInspector = processInspector;
        _browserProbe = browserProbe;
        _clock = clock ?? new SystemClaudeDamnClock();
    }

    public async Task<ClaudeDamnReport> RunAsync(
        ClaudeDamnConfig config,
        bool full,
        CancellationToken cancellationToken)
    {
        var processes = await Task.Run(_processInspector.FindClaudeProcessTree, cancellationToken);
        var network = await Task.Run(
            () => _probe.CaptureNetworkAsync(config, processes, full, cancellationToken), cancellationToken);

        if (network.ContextChanged) _lastBrowserWebRtc = null;
        var runBrowserWebRtc = (full || network.ContextChanged) &&
                               _browserProbe is not null &&
                               !network.ProxyPathSkipped &&
                               CanProbeBrowser(network) &&
                               !config.IsCheckDisabled(ClaudeDamnCheckIds.WebRtc);
        if (runBrowserWebRtc)
        {
            var browserWebRtc = await _browserProbe!.ProbeAsync(
                config.EffectiveStunUrls,
                cancellationToken);
            _lastBrowserWebRtc = browserWebRtc;
            network = network with { BrowserWebRtc = browserWebRtc };
        }
        else if (!full && !network.ContextChanged && _lastBrowserWebRtc is not null && !network.ProxyPathSkipped && CanProbeBrowser(network))
        {
            network = network with { BrowserWebRtc = _lastBrowserWebRtc };
        }

        network = await RecheckRoutingAsync(config, network, cancellationToken);
        network = await CheckGlobalTelemetryAsync(config, network, full, cancellationToken);
        if (full || network.ContextChanged)
        {
            _hasCompletedFullCheck = true;
        }

        var includeFullChecks = full || network.ContextChanged || _hasCompletedFullCheck;
        return await BuildReportAsync(config, network, processes, includeFullChecks, cancellationToken);
    }

    // A local peer that cannot be identified is usually a program Claude started after the tree was read, or
    // one that has just closed. Read both again, then once more a moment later. A connection that leaves
    // this PC or reaches a program outside Claude never gets that second look.
    private async Task<(NetworkSnapshot Network, IReadOnlyList<ProcessInfo> Processes)> ConfirmConnectionsAsync(
        ClaudeDamnConfig config, NetworkSnapshot network, IReadOnlyList<ProcessInfo> processes,
        Func<IReadOnlyList<ProcessInfo>> readTree, CancellationToken cancellationToken)
    {
        if (!config.IndependentGatewayEnabled) return (network, processes);
        foreach (var delay in new[] { TimeSpan.Zero, ConnectionRecheckDelay })
        {
            var unexpected = network.TcpEndpoints?.Where(t => !t.UsesGateway).ToArray() ?? [];
            if (!Collected(network, ClaudeDamnCheckIds.ActiveConnections) || unexpected.Length == 0 ||
                unexpected.Any(t => !t.IsLoopback || t.PeerName.Length > 0)) break;
            await Task.Delay(delay, cancellationToken);
            try
            {
                var (tree, table, pairs) = await Task.Run(() =>
                {
                    var current = readTree();
                    var sample = _probe.CaptureConnections(current, _clock.UtcNow);
                    return (current, sample.Table, sample.InternalPairs);
                }, cancellationToken);
                // Without a new sample the first one stands, and it blocks.
                if (!table.Observation.Succeeded) break;
                processes = tree;
                network = network with
                {
                    TcpEndpoints = table.Tcp,
                    UdpEndpoints = table.Udp,
                    InternalSocketPairs = pairs,
                    ActiveConnections = table.Tcp.Select(t => $"{t.RemoteAddress}:{t.RemotePort}").ToArray(),
                    Observations = new Dictionary<string, CollectionObservation>(network.Observations!)
                    {
                        [ClaudeDamnCheckIds.ActiveConnections] = table.Observation
                    }
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { break; }
        }
        return (network, processes);
    }

    // The CLI has no window, browser engine or language file.
    private static readonly string[] DesktopOnlyChecks =
    [
        ClaudeDamnCheckIds.ClaudeProcess, ClaudeDamnCheckIds.ActiveConnections,
        ClaudeDamnCheckIds.WebRtc, ClaudeDamnCheckIds.ClientLanguage
    ];

    /// <summary>
    /// Judges the standalone CLI (T3 Code) from the same cycle. It shares the exit, gateway and helper
    /// rows, so a fault there stops both sides. Its processes and connections are its own, so a fault
    /// there stops only the CLI, and a Desktop fault leaves the CLI alone.
    /// </summary>
    private async Task<ClaudeDamnReport> BuildReportAsync(ClaudeDamnConfig config, NetworkSnapshot network,
        IReadOnlyList<ProcessInfo> processes, bool includeFullChecks, CancellationToken cancellationToken)
    {
        if (config.IndependentGatewayEnabled)
        {
            var now = _clock.UtcNow;
            var audit = LiveRouteAudit.ForGateway(config, network.IndependentGateway, now);
            network = network with
            {
                LiveRoutes = audit,
                Observations = new Dictionary<string, CollectionObservation>(
                    network.Observations ?? new Dictionary<string, CollectionObservation>())
                {
                    [ClaudeDamnCheckIds.LiveRoutes] = new(audit.Collected, now, audit.Issue)
                }
            };
        }
        // A transient, unidentified peer on one side must not delay sampling the other.
        var desktopTask = ConfirmConnectionsAsync(config, network, processes,
            _processInspector.FindClaudeProcessTree, cancellationToken);
        var cliTask = config.ProtectCli ? SampleCliAsync(config, network, cancellationToken) : null;
        if (cliTask is not null) await Task.WhenAll(desktopTask, cliTask);
        (network, processes) = await desktopTask;
        cancellationToken.ThrowIfCancellationRequested();
        var checks = EvaluateAllChecks(config, network, processes, includeFullChecks);
        var desktop = new ClaudeDamnReport(_clock.UtcNow, checks, network, processes);
        if (cliTask is null) return desktop;
        var cli = await cliTask;
        return desktop with
        {
            Cli = new(desktop.ObservedAt,
                [cli.Checks[0], .. checks.Where(check => !DesktopOnlyChecks.Contains(check.Id)), cli.Checks[1]],
                cli.Network, cli.Processes)
        };
    }

    private async Task<(List<CheckResult> Checks, NetworkSnapshot Network, IReadOnlyList<ProcessInfo> Processes)>
        SampleCliAsync(ClaudeDamnConfig config, NetworkSnapshot shared, CancellationToken cancellationToken)
    {
        var (listed, table, internalPairs, at) = await Task.Run(() =>
        {
            IReadOnlyList<ProcessInfo>? tree = null;
            try
            {
                tree = _processInspector.FindCliProcessTree();
                var now = _clock.UtcNow;
                var sample = _probe.CaptureConnections(tree, now);
                return (tree, sample.Table, sample.InternalPairs, now);
            }
            // A fault while sampling the CLI belongs to the CLI. It must not fail the cycle that also judges Desktop.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var now = _clock.UtcNow;
                return (tree, new ConnectionTableEvidence([], [], new(false, now, ex.GetType().Name)), 0, now);
            }
        }, cancellationToken);
        var processes = listed ?? [];
        var network = shared with
        {
            TcpEndpoints = table.Tcp,
            UdpEndpoints = table.Udp,
            InternalSocketPairs = internalPairs,
            ActiveConnections = table.Tcp.Select(t => $"{t.RemoteAddress}:{t.RemotePort}").ToArray(),
            Observations = new Dictionary<string, CollectionObservation>(
                shared.Observations ?? new Dictionary<string, CollectionObservation>())
            {
                [ClaudeDamnCheckIds.ClaudeProcess] = new(listed is not null, at),
                [ClaudeDamnCheckIds.ActiveConnections] = table.Observation
            }
        };
        (network, processes) = await ConfirmConnectionsAsync(config, network, processes,
            _processInspector.FindCliProcessTree, cancellationToken);
        var issue = network.CliProtectionIssue ?? (listed is null ? "无法读取 Claude CLI 进程列表"
            : processes.Any(p => p.UncoveredCli) ? "T3 Code 正在使用未纳入网关的 Claude CLI，请改用官方脚本或 npm 默认目录中的安装。"
            : null);
        var needsSetup = config.GatewayT3Only && network.T3SettingsVerified != true;
        var own = AttachEvidence(
        [
            Result(ClaudeDamnCheckIds.ClaudeProcess, "Claude CLI 进程",
                issue != null ? CheckStatus.Fail : needsSetup ? CheckStatus.Warn : CheckStatus.Ok,
                issue is not null, issue ?? (needsSetup ? "T3 Code 的 Claude 提供方设置不完整，可在诊断工具的「T3 Code 体检」中查看是哪一项"
                    : processes.Count > 0 ? $"已识别 {processes.Count} 个进程" : "当前没有运行中的 Claude CLI 会话")),
            EvaluateGatewayConnections(network, processes, "Claude CLI 连接")
        ], config, network, processes);
        return (own, network, processes);
    }

    /// <summary>
    /// Re-runs only the targeted check item (and its minimal dependency) and merges the updated
    /// check result into the previous report without running unrelated external probes.
    /// </summary>
    public async Task<ClaudeDamnReport> RunSingleCheckAsync(
        ClaudeDamnReport previousReport,
        string checkId,
        ClaudeDamnConfig config,
        CancellationToken cancellationToken)
    {
        checkId = ClaudeDamnCheckIds.BaseId(checkId);
        var processes = await Task.Run(_processInspector.FindClaudeProcessTree, cancellationToken);
        NetworkSnapshot network;
        if (_probe is ISingleCheckProbe singleProbe)
        {
            network = await Task.Run(() => singleProbe.CaptureSingleCheckAsync(
                previousReport.Network,
                checkId,
                config,
                processes,
                cancellationToken), cancellationToken);
            // Single checks merge old evidence. Never compare STUN/ICE or reuse
            // domain results from one exit against another exit's baseline.
            var previous = previousReport.Network;
            if (!config.IndependentGatewayEnabled && !network.ContextChanged &&
                (previous.ExitIp != network.ExitIp || previous.ExitCountry != network.ExitCountry ||
                 previous.ExitIpv6 != network.ExitIpv6 || previous.ExitIpv6Country != network.ExitIpv6Country ||
                 previous.TunDirectExitIp != network.TunDirectExitIp || previous.TunDirectExitCountry != network.TunDirectExitCountry))
            {
                _lastBrowserWebRtc = null;
                if (!network.ProxyPathSkipped && LocalPolicyReady(config, network) && ExternalPolicyReady(config, network))
                    return await RunAsync(config, full: true, cancellationToken);

                network = network with { LocalPolicyPending = true, StunResults = [], BrowserWebRtc = null };
            }
        }
        else
        {
            network = await Task.Run(
                () => _probe.CaptureNetworkAsync(config, processes, full: true, cancellationToken), cancellationToken);
        }

        if (network.ContextChanged) _lastBrowserWebRtc = null;
        if ((network.ContextChanged || string.Equals(checkId, ClaudeDamnCheckIds.WebRtc, StringComparison.OrdinalIgnoreCase)) &&
            _browserProbe is not null &&
            !network.ProxyPathSkipped &&
            CanProbeBrowser(network) &&
            !config.IsCheckDisabled(ClaudeDamnCheckIds.WebRtc))
        {
            var browserWebRtc = await _browserProbe.ProbeAsync(
                config.EffectiveStunUrls,
                cancellationToken);
            _lastBrowserWebRtc = browserWebRtc;
            network = network with { BrowserWebRtc = browserWebRtc };
        }
        else if (!network.ContextChanged && CanProbeBrowser(network) && previousReport.Network.BrowserWebRtc is not null && network.BrowserWebRtc is null)
        {
            network = network with { BrowserWebRtc = previousReport.Network.BrowserWebRtc };
        }

        network = await RecheckRoutingAsync(config, network, cancellationToken);
        network = await CheckGlobalTelemetryAsync(config, network, checkId == ClaudeDamnCheckIds.LiveRoutes, cancellationToken);
        return await BuildReportAsync(config, network, processes, includeFullChecks: true, cancellationToken);
    }

    private async Task<NetworkSnapshot> CheckGlobalTelemetryAsync(ClaudeDamnConfig config, NetworkSnapshot network,
        bool retest, CancellationToken token)
    {
        if (config.IndependentGatewayEnabled || !config.BlockDesktopTelemetry || network.LiveRoutes?.ControllerMode == "rule")
            _connectNeedsRecheck = false;
        if (_probe is not WindowsEnvironmentProbe || !config.BlockDesktopTelemetry ||
            network.LiveRoutes is not { GlobalDnsVerified: true, MustBlock: false } live) return network;
        if (retest || network.ContextChanged)
        {
            var result = await Task.Run(() => ClashInspector.VerifyGlobalConnectAsync(config, network, token), token);
            if (result.LiveRoutes?.ConnectVerified is { } verified) _connectNeedsRecheck = !verified;
            else if (!network.ProxyPathSkipped && !network.LocalPolicyPending) _connectNeedsRecheck = false;
            if (!_connectNeedsRecheck || result.LiveRoutes?.ConnectVerified == false) return result;
        }
        // A passive sample cannot clear a failed active probe.
        return !_connectNeedsRecheck ? network : network with
        {
            LiveRoutes = live with { ConnectVerified = false, UnsafeRoute = true, Issue = "上次 CONNECT 未核验，请复检遥测规则" }
        };
    }

    private async Task<NetworkSnapshot> RecheckRoutingAsync(ClaudeDamnConfig config, NetworkSnapshot network,
        CancellationToken cancellationToken)
    {
        if (config.IndependentGatewayEnabled) return network;
        // A full check can spend many seconds on HTTPS and ICE. Re-read local routing before release.
        if (_probe is WindowsEnvironmentProbe && !network.ProxyPathSkipped &&
            network.LiveRoutes is { MustBlock: false } && network.Observations is { } observations &&
            observations.TryGetValue(ClaudeDamnCheckIds.LiveRoutes, out var previous) &&
            _clock.UtcNow - previous.ObservedAt >= TimeSpan.FromSeconds(2))
        {
            var latestAudit = await Task.Run(async () =>
            {
                var current = new NativeNetworkEvidence().CaptureConnections(_processInspector.FindClaudeProcessTree(), _clock.UtcNow);
                if (!current.Observation.Succeeded)
                    return new LiveRouteAudit(0, 0, 0, 0, 0, 0, 0, false, "复核端点表失败", Required: true, Collected: false,
                        TelemetryEnabled: config.BlockDesktopTelemetry);
                return await ClashInspector.AuditLiveAsync(config, current.Tcp, cancellationToken, network.ProxyClientName);
            }, cancellationToken);
            if (latestAudit is not null)
                network = network with
                {
                    LiveRoutes = latestAudit,
                    Observations = new Dictionary<string, CollectionObservation>(observations)
                    {
                        [ClaudeDamnCheckIds.LiveRoutes] = new(latestAudit.Collected, _clock.UtcNow,
                            latestAudit.Collected ? "" : latestAudit.Issue)
                    }
                };
        }
        if (!config.ClaudeRoutingEnabled || _probe is not WindowsEnvironmentProbe ||
            network.ClaudeEgress is not { Enforced: true } ||
            ProxyClientModes.IsTunnel(config.ProxyClientMode))
            return network;
        var latest = await Task.Run(() => ClashInspector.InspectRoutingAsync(config, cancellationToken), cancellationToken);
        return ClaudeEgress.CompareRoutes(network, latest);
    }

    private List<CheckResult> EvaluateAllChecks(
        ClaudeDamnConfig config,
        NetworkSnapshot network,
        IReadOnlyList<ProcessInfo> processes,
        bool includeFullChecks)
    {
        var checks = new List<CheckResult>();

        // 1. Claude process tree (advisory)
        checks.Add(Result(
            ClaudeDamnCheckIds.ClaudeProcess,
            "Claude 进程树",
            processes.Count > 0 ? CheckStatus.Ok : CheckStatus.Warn,
            blocking: false,
            processes.Count > 0 ? $"已识别 {processes.Count} 个进程" : "当前没有识别到 Claude Desktop 进程"));

        // 2. Proxy Client (critical)
        var proxyTitle = string.IsNullOrWhiteSpace(network.ProxyClientName)
            ? ProxyClientModes.DisplayName(config.ProxyClientMode)
            : network.ProxyClientName;
        checks.Add(Result(
            ClaudeDamnCheckIds.ProxyClient,
            "代理客户端",
            network.ProxyClientAlive ? CheckStatus.Ok : CheckStatus.Fail,
            blocking: true,
            string.IsNullOrWhiteSpace(network.ProxyClientDetail)
                ? network.ProxyClientAlive ? $"{proxyTitle} 运行中" : $"{proxyTitle} 未运行"
                : network.ProxyClientDetail));

        if (config.IndependentGatewayEnabled)
        {
            var ready = ProtectionPolicyEvaluator.GatewayEvidenceCurrent(config, network, _clock.UtcNow);
            checks.Add(Result(ClaudeDamnCheckIds.DefaultRoute, "Claude 独立网关", ready ? CheckStatus.Ok : CheckStatus.Fail,
                true, ready ? $"仅放行专用代理端口 TCP {ClaudeDamnConfig.IndependentPort}"
                    : network.IndependentGateway is { Ready: true } ? "网关出口证据已失效或与当前策略不符，请执行完整检查"
                    : network.IndependentGateway?.Detail ?? "独立网关未就绪"));
            checks.Add(EvaluateHelperService(network));
            checks.Add(EvaluateFirewallReadiness(network));
            checks.Add(EvaluateWfpPolicy(config, network));
            // An explicitly enabled firewall policy must pass its own readback even with a healthy gateway.
            checks.Add(config.TcpOnlyEnabled ? EvaluateTcpOnly(config, network) : EvaluateGatewayUdp(network, ready));
            checks.Add(EvaluateEgressIp(config, network));
            checks.Add(EvaluateLocale(config, network));
            // These checks remain useful in independent mode, but they are
            // diagnostic only. The gateway/WFP evidence above is the launch
            // gate and must be the only source that can stop Claude here.
            checks.Add(EvaluateIpConsistency(config, network, processes.Count > 0 || network.ClaudeUsageActive) with { Blocking = false });
            checks.Add(EvaluateTimezone(config, network) with { Blocking = false });
            checks.Add(EvaluateIpv6(config, network) with { Blocking = false });
            checks.Add(EvaluateGatewayWebRtc(config, network, ready));
            checks.Add(EvaluateGatewayConnections(network, processes));
            checks.Add(EvaluateGatewayDomain(config, network, ready));
            checks.Add(EvaluateDnsLeak(config, network, ready));
            if (network.LiveRoutes is { } telemetry)
                checks.Add(Result(ClaudeDamnCheckIds.LiveRoutes, "独立网关遥测", telemetry.Status, telemetry.MustBlock, telemetry.Summary));
            if (includeFullChecks)
            {
                checks.Add(EvaluateClashRules(config, network) with { Blocking = false });
                checks.Add(EvaluateClientLanguage(config, network) with { Blocking = false });
                checks.Add(EvaluateAsn(config, network) with { Blocking = false });
            }
            // The independent gateway's launch gate enforces the gateway and exit
            // policy. Reputation is diagnostic here and must not terminate Claude.
            if (ready)
                checks.AddRange(EvaluateIpReputation(config, network).Select(check => check with { Blocking = false }));
            return AttachEvidence(checks, config, network, processes);
        }

        // 3. VPN/TUN Adapter (critical)
        checks.Add(Result(
            ClaudeDamnCheckIds.VpnAdapter,
            "VPN/TUN 网卡",
            string.IsNullOrWhiteSpace(network.AdapterName) ? CheckStatus.Fail : CheckStatus.Ok,
            blocking: true,
            string.IsNullOrWhiteSpace(network.AdapterName)
                ? string.IsNullOrWhiteSpace(network.AdapterDiagnostic)
                    ? "没有识别到在线 VPN/TUN 网卡"
                    : network.AdapterDiagnostic
                : $"{network.AdapterName} / {network.AdapterDescription}" +
                  (network.AdapterIsFakeIp ? "（198.18 Fake-IP）" : string.Empty)));

        // 4. Default Route (critical)
        var routes = network.DestinationRoutes ?? Array.Empty<DestinationRoute>();
        var routeStatus = string.IsNullOrWhiteSpace(network.AdapterName) || routes.Any(route => route.Succeeded && !route.Matches)
            ? CheckStatus.Fail
            : Collected(network, ClaudeDamnCheckIds.DefaultRoute) && routes.Count > 0 && routes.All(route => route.Matches)
                ? CheckStatus.Ok : CheckStatus.Unknown;
        checks.Add(Result(
            ClaudeDamnCheckIds.DefaultRoute,
            "目标最佳路由",
            routeStatus,
            blocking: true,
            routeStatus == CheckStatus.Ok
                ? "已查询具体目标最佳路由，均经当前 TUN（含拆分默认路由与更具体路由）"
                : routeStatus == CheckStatus.Fail ? "TUN 未在线或存在具体目标经其他接口出站"
                    : "具体目标最佳路由采集失败或尚未验证"));

        // 5. Egress IP (critical, including System Proxy vs TUN divergence detection)
        checks.Add(EvaluateEgressIp(config, network));
        if (config.ClaudeRoutingEnabled)
            checks.Add(ClaudeEgress.Evaluate(config, network, _clock.UtcNow));

        // 6. IP Consistency + 48h drift (optional)
        checks.Add(EvaluateIpConsistency(config, network, processes.Count > 0));

        // 7. Timezone consistency (optional)
        checks.Add(EvaluateTimezone(config, network));

        // 8. System Locale (optional)
        checks.Add(EvaluateLocale(config, network));

        // 9. DNS Tunnel verification (optional, blocking when enabled & failing unless downgraded)
        checks.Add(EvaluateDns(config, network));

        // 10. IPv6 Egress + Active Route Table (critical)
        checks.Add(EvaluateIpv6(config, network));

        // 11. WebRTC Dual-Layer Leak Check (confirmed leak NEVER downgraded when enabled)
        checks.Add(EvaluateWebRtc(config, network));

        // 12. Active Connections Policy Check (Claude process TCP connections)
        checks.Add(EvaluateActiveConnections(config, network));
        if (network.LiveRoutes is { } live)
        {
            checks.Add(Result(ClaudeDamnCheckIds.LiveRoutes, "实时线路与遥测", live.Status, live.MustBlock, live.Summary));
        }
        else if (config.BlockDesktopTelemetry)
            checks.Add(Result(ClaudeDamnCheckIds.LiveRoutes, "实时线路与遥测", CheckStatus.Unknown, true, "未验证桌面遥测阻断"));

        // 13. Privileged Helper Service Check
        checks.Add(EvaluateHelperService(network));

        // 14. WFP Kernel Outbound Lock (critical when WfpStrictEnabled=true; advisory otherwise)
        checks.Add(EvaluateWfpPolicy(config, network));

        // 15. Firewall Readiness (real helper + firewall rule state)
        checks.Add(EvaluateFirewallReadiness(network));
        checks.Add(EvaluateTcpOnly(config, network));

        if (includeFullChecks)
        {
            // 16. Clash Pinned Rules (optional)
            checks.Add(EvaluateClashRules(config, network));

            // 17. Claude Client Language (optional)
            checks.Add(EvaluateClientLanguage(config, network));

            // 18. ASN Network Type (optional)
            checks.Add(EvaluateAsn(config, network));

            // 19. Claude HTTPS Ecosystem Reachability (optional, blocking when enabled)
            checks.Add(EvaluateClaudeDomains(config, network, checks));

            // 20-23. Pluggable 4-Part IP Reputation (optional)
            checks.AddRange(EvaluateIpReputation(config, network));
        }

        return AttachEvidence(checks, config, network, processes);
    }

    private static CheckResult EvaluateEgressIp(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (!string.IsNullOrWhiteSpace(network.ExitIp) && !config.AllowsExitIp(network.ExitIp))
            return Result(ClaudeDamnCheckIds.EgressIp, "出口 IP", CheckStatus.Fail, true,
                $"当前出口 {network.ExitIp} 不在出口 IP 白名单内，已拒绝该出口");

        if (network.ProxyPathSkipped)
        {
            return Result(
                ClaudeDamnCheckIds.EgressIp,
                "出口 IP",
                CheckStatus.Fail,
                blocking: true,
                network.ClaudeEgress is not null || network.LocalPolicyPending
                    ? network.Ipv4ProbeDetail : "代理路径失效，已跳过外网探测（避免真实 IP 直连暴露）");
        }

        if (string.IsNullOrWhiteSpace(network.ExitIp))
        {
            var detail = string.IsNullOrWhiteSpace(network.Ipv4ProbeDetail)
                ? "无法取得当前出口 IP"
                : $"无法取得当前出口 IP（{network.Ipv4ProbeDetail}）";
            return Result(ClaudeDamnCheckIds.EgressIp, "出口 IP", CheckStatus.Unknown, blocking: true, detail);
        }

        var sourceSuffix = string.IsNullOrWhiteSpace(network.ExitIpSource) ? string.Empty : $"（源：{network.ExitIpSource}）";
        if (!IsExpectedExit(network.ExitIp, network.ExitCountry, config))
        {
            return Result(
                ClaudeDamnCheckIds.EgressIp,
                "出口 IP",
                CheckStatus.Fail,
                blocking: true,
                $"当前出口 {network.ExitIp}，国家 {network.ExitCountry}{sourceSuffix}，不符合目标出口策略");
        }

        if (network.SystemProxyConfigured)
        {
            if (string.IsNullOrWhiteSpace(network.TunDirectExitIp))
            {
                var tunErr = string.IsNullOrWhiteSpace(network.TunDirectProbeDetail)
                    ? "未返回有效地址"
                    : network.TunDirectProbeDetail;
                return Result(
                    ClaudeDamnCheckIds.EgressIp,
                    "出口 IP",
                    CheckStatus.Unknown,
                    blocking: true,
                    $"系统代理({network.SystemProxyUri})出口={network.ExitIp}({network.ExitCountry})，但绕过代理的 TUN 路径未取得出口（{tunErr}）");
            }

            if (!config.AllowsExitIp(network.TunDirectExitIp))
                return Result(ClaudeDamnCheckIds.EgressIp, "出口 IP", CheckStatus.Fail, true,
                    $"TUN 出口 {network.TunDirectExitIp} 不在出口 IP 白名单内");

            if ((string.Equals(network.TunDirectExitCountry, "CN", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(config.ExpectedExitCountry, "CN", StringComparison.OrdinalIgnoreCase)) ||
                !string.Equals(network.TunDirectExitCountry, network.ExitCountry, StringComparison.OrdinalIgnoreCase))
            {
                return Result(
                    ClaudeDamnCheckIds.EgressIp,
                    "出口 IP",
                    CheckStatus.Fail,
                    blocking: true,
                    $"系统代理与 TUN 路径出口国家不一致：系统代理={network.ExitIp}({network.ExitCountry})，TUN 直连={network.TunDirectExitIp}({network.TunDirectExitCountry})");
            }

            if (!string.Equals(network.TunDirectExitIp, network.ExitIp, StringComparison.OrdinalIgnoreCase))
            {
                return Result(
                    ClaudeDamnCheckIds.EgressIp,
                    "出口 IP",
                    CheckStatus.Unknown,
                    blocking: true,
                    $"系统代理与 TUN 路径出口 IP 不一致：系统代理={network.ExitIp}({network.ExitCountry})，TUN 直连={network.TunDirectExitIp}({network.TunDirectExitCountry})");
            }

            return Result(
                ClaudeDamnCheckIds.EgressIp,
                "出口 IP",
                CheckStatus.Ok,
                blocking: true,
                $"当前出口 {network.ExitIp}，国家 {network.ExitCountry}{sourceSuffix}（系统代理与 TUN 路径一致）");
        }

        return Result(
            ClaudeDamnCheckIds.EgressIp,
            "出口 IP",
            CheckStatus.Ok,
            blocking: true,
            $"当前出口 {network.ExitIp}，国家 {network.ExitCountry}{sourceSuffix}");
    }

    private static CheckResult EvaluateGatewayConnections(NetworkSnapshot network, IReadOnlyList<ProcessInfo> processes,
        string title = "独立网关连接")
    {
        const string id = ClaudeDamnCheckIds.ActiveConnections;
        if (!Collected(network, id) || network.TcpEndpoints is not { } endpoints)
            return Result(id, title, CheckStatus.Fail, true, "连接信息采集失败，无法确认 Claude 的连接是否都经过独立网关。请执行完整检查")
                with { Evidence = new Dictionary<string, string> { ["unexpected"] = "unknown" } };

        var unexpectedEndpoints = endpoints
            .Where(e => !e.UsesGateway)
            .ToArray();
        var internalDetail = network.InternalSocketPairs > 0 ? $"，已核实 Claude 进程树内部回环通信 {network.InternalSocketPairs} 对" : "";
        if (unexpectedEndpoints.Length == 0)
            return Result(id, title, CheckStatus.Ok, true, $"专用端口连接 {endpoints.Count} 条{internalDetail}");

        static string Mismatch(TransportEndpoint endpoint)
        {
            if (!IPAddress.TryParse(endpoint.RemoteAddress, out var address))
                return "目标地址未知，无法核对入口";
            if (!IPAddress.IsLoopback(address))
                return "目标为非回环地址";
            if (endpoint.RemoteAddress != "127.0.0.1")
                return "本机回环地址与入口不符";
            return "本机端口与入口不符";
        }

        string? Owner(TransportEndpoint endpoint) =>
            processes.FirstOrDefault(p => p.ProcessId == endpoint.ProcessId)?.Name;

        // BlockNotice uses the first line as a summary. Keep individual endpoints in the details.
        const int limit = 6;
        var gateway = $"127.0.0.1:{ClaudeDamnConfig.IndependentPort}";
        var causes = unexpectedEndpoints.GroupBy(Mismatch).Select(group => $"{group.Key} {group.Count()} 条");
        var lines = new List<string>
        {
            $"发现 {unexpectedEndpoints.Length} 条异常连接（入口 {gateway}）。{string.Join("，", causes)}{internalDetail}"
        };
        foreach (var endpoint in unexpectedEndpoints.Take(limit))
        {
            var name = Owner(endpoint);
            var owner = string.IsNullOrWhiteSpace(name) ? $"PID {endpoint.ProcessId}" : $"{name}（PID {endpoint.ProcessId}）";
            var port = endpoint.RemotePort > 0 ? $"TCP {endpoint.RemotePort}" : "目标端口未知";
            var target = endpoint.IsLoopback ? $"{endpoint.RemoteAddress} · {port}" : port;
            var peer = !endpoint.IsLoopback ? "" : endpoint.PeerName.Length > 0 ? $"，对端为 {endpoint.PeerName}" : "，未能核实对端程序";
            lines.Add($"{owner} → {target}，{Mismatch(endpoint)}{peer}");
        }
        if (unexpectedEndpoints.Length > limit)
            lines.Add($"其余 {unexpectedEndpoints.Length - limit} 条未展开");

        return Result(id, title, CheckStatus.Fail, true, string.Join("\n", lines)) with
        {
            Evidence = new Dictionary<string, string>
            {
                ["unexpected"] = "nonzero",
                ["unexpected_count"] = unexpectedEndpoints.Length.ToString(),
                ["nonloopback_count"] = unexpectedEndpoints.Count(t =>
                    IPAddress.TryParse(t.RemoteAddress, out var ip) && !IPAddress.IsLoopback(ip)).ToString(),
                ["loopback_count"] = unexpectedEndpoints.Count(t =>
                    IPAddress.TryParse(t.RemoteAddress, out var ip) && IPAddress.IsLoopback(ip)).ToString(),
                ["unexpected_sources"] = string.Join(",", unexpectedEndpoints
                    .Select(t => ConnectionSource(t, Owner(t))).Distinct().Take(limit)),
                ["gateway_endpoint"] = gateway
            }
        };
    }

    // Program names and the target port, for the log. Never an address, PID or path.
    private static string ConnectionSource(TransportEndpoint endpoint, string? owner)
    {
        static string Safe(string? name)
        {
            var text = string.Concat((name ?? "").Take(40).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_'));
            return text.Length > 0 ? text : "unknown";
        }

        var side = endpoint.IsLoopback ? "local" : IPAddress.TryParse(endpoint.RemoteAddress, out _) ? "remote" : "unknown";
        var peer = endpoint.PeerName.Length > 0 ? $"({Safe(endpoint.PeerName)})" : "";
        return $"{Safe(owner)}>{side}:{endpoint.RemotePort}{peer}";
    }

    private static CheckResult EvaluateActiveConnections(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (!Collected(network, ClaudeDamnCheckIds.ActiveConnections))
            return Result(ClaudeDamnCheckIds.ActiveConnections, "活动连接", CheckStatus.Unknown, true,
                "连接/UDP 端点采集失败或尚未完成，不能把空列表视为无连接");
        if (network.ActiveConnections.Count == 0)
        {
            return Result(
                ClaudeDamnCheckIds.ActiveConnections,
                "活动连接",
                CheckStatus.Ok,
                blocking: false,
                $"当前无受保护进程的已建立 TCP 连接；UDP 绑定端点 {network.UdpEndpoints?.Count ?? 0} 个（不证明已经发送）");
        }

        var unexpected = new List<string>();
        foreach (var raw in network.ActiveConnections)
        {
            var endpoint = raw.Trim();
            var spaceIndex = endpoint.LastIndexOf(' ');
            if (spaceIndex >= 0 && spaceIndex + 1 < endpoint.Length)
            {
                endpoint = endpoint[(spaceIndex + 1)..];
            }

            if (!TrySplitEndpoint(endpoint, out var host, out var port))
            {
                return Result(ClaudeDamnCheckIds.ActiveConnections, "活动连接", CheckStatus.Unknown, true, "连接端点格式无效");
            }

            if (IsLoopbackHost(host) || port == 443)
            {
                continue;
            }

            unexpected.Add(endpoint);
        }

        if (unexpected.Count > 0)
        {
            return Result(
                ClaudeDamnCheckIds.ActiveConnections,
                "活动连接",
                CheckStatus.Warn,
                blocking: config.BlockOnWarning,
                $"发现 {unexpected.Count} 条非 TCP 443/回环连接：{string.Join("、", unexpected.Take(6))}");
        }

        return Result(
            ClaudeDamnCheckIds.ActiveConnections,
            "活动连接",
            CheckStatus.Ok,
            blocking: false,
            $"已检查 {network.ActiveConnections.Count} 条连接，均符合 TCP 443 或本机回环");
    }

    private static CheckResult EvaluateHelperService(NetworkSnapshot network)
    {
        if (!network.HelperAlive)
        {
            return Result(
                ClaudeDamnCheckIds.HelperService,
                "管理员助手",
                CheckStatus.Fail,
                blocking: true,
                string.IsNullOrWhiteSpace(network.HelperDetail)
                    ? "管理员助手命名管道不可达，无法执行防火墙急停、WFP 策略或时区切换"
                    : network.HelperDetail);
        }

        return Result(
            ClaudeDamnCheckIds.HelperService,
            "管理员助手",
            CheckStatus.Ok,
            blocking: false,
            string.IsNullOrWhiteSpace(network.HelperDetail)
                ? "受限命名管道在线，可执行提权防护操作"
                : network.HelperDetail);
    }

    private static CheckResult EvaluateFirewallReadiness(NetworkSnapshot network)
    {
        if (!network.HelperAlive)
        {
            return Result(
                ClaudeDamnCheckIds.FirewallReadiness,
                "防火墙保护",
                CheckStatus.Fail,
                blocking: true,
                "管理员助手离线，无法核验或下发本程序防火墙规则");
        }

        if (!network.FirewallApiOk)
        {
            return Result(
                ClaudeDamnCheckIds.FirewallReadiness,
                "防火墙保护",
                CheckStatus.Fail,
                blocking: true,
                string.IsNullOrWhiteSpace(network.FirewallDetail)
                    ? "无法读取 Windows 防火墙规则状态"
                    : network.FirewallDetail);
        }

        if (network.FirewallPolicyEffective != true)
            return Result(ClaudeDamnCheckIds.FirewallReadiness, "防火墙保护",
                network.FirewallPolicyEffective == false ? CheckStatus.Fail : CheckStatus.Unknown, true,
                "防火墙服务、活动配置或本地策略未生效/无法核验；" + network.FirewallDetail);

        var detail = !string.IsNullOrWhiteSpace(network.FirewallDetail)
            ? network.FirewallDetail
            : network.FirewallActiveRuleCount > 0
                ? $"当前存在 {network.FirewallActiveRuleCount} 条 claude-damn 阻断规则（兼容 EXE 与 MSIX）"
                : "防火墙控制就绪，当前无残留阻断规则";
        return Result(
            ClaudeDamnCheckIds.FirewallReadiness,
            "防火墙保护",
            CheckStatus.Ok,
            blocking: false,
            detail);
    }

    private CheckResult EvaluateGatewayUdp(NetworkSnapshot network, bool ready)
    {
        const string id = ClaudeDamnCheckIds.TcpOnlyPolicy;
        const string title = "Claude 出站 UDP 阻断";
        var now = _clock.UtcNow;
        var policy = network.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.WfpPolicy);
        // Only the independent relay verifies dual-stack blocks with a single TCP exception.
        if (!ready || !network.HelperAlive || !network.FirewallApiOk || network.FirewallPolicyEffective != true ||
            network.IndependentGateway?.IsFresh(now) != true || policy is not { Succeeded: true, IsCached: false } ||
            policy.ObservedAt > now || now - policy.ObservedAt > TimeSpan.FromSeconds(45))
            return Result(id, title, CheckStatus.Unknown, false, "未取得有效的独立网关和 WFP 规则核验结果");
        return Result(id, title, CheckStatus.Ok, false,
            $"网关 WFP 规则已核验，仅放行 TCP 127.0.0.1:{ClaudeDamnConfig.IndependentPort}，限制 IPv4 和 IPv6 出站 UDP");
    }

    // STUN from this process would measure claude-damn's own network, so independent
    // mode judges WebRTC by the rules that keep Claude's UDP from leaving directly.
    private CheckResult EvaluateGatewayWebRtc(ClaudeDamnConfig config, NetworkSnapshot network, bool ready)
    {
        const string id = ClaudeDamnCheckIds.WebRtc;
        const string title = "WebRTC 泄露";
        if (config.IsCheckDisabled(id)) return Skipped(id, title);
        if (EvaluateGatewayUdp(network, ready).Status == CheckStatus.Ok)
            return Result(id, title, CheckStatus.Ok, false,
                "已由网关阻断：WFP 规则禁止 Claude 直接发出 UDP，WebRTC 无法绕过网关。仅核验规则，不包括外部浏览器");
        var reason = !network.HelperAlive ? "管理员助手离线"
            : network.WfpPolicyState != "active" ? "WFP 出站锁未生效"
            : !ready ? "独立网关未就绪或出口核验已失效"
            : "防火墙规则核验结果缺失或已过期";
        return Result(id, title, CheckStatus.Unknown, false, $"未验证 · {reason}，无法确认 Claude 的 UDP 是否已阻断");
    }

    private static CheckResult EvaluateTcpOnly(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (!config.TcpOnlyEnabled)
            return Result(ClaudeDamnCheckIds.TcpOnlyPolicy, "Claude 出站 UDP 阻断", CheckStatus.Skip, false, "独立出站 UDP 阻断未启用（默认关闭）");
        var status = network.TcpOnlyState switch
        {
            "active" when network.HelperAlive && network.FirewallApiOk && network.FirewallPolicyEffective == true => CheckStatus.Ok,
            "off" or "stale" or "invalid" => CheckStatus.Fail,
            _ => CheckStatus.Unknown
        };
        var detail = status == CheckStatus.Unknown && network.TcpOnlyState == "active"
            ? "未能核验管理员助手或防火墙策略，请复检"
            : string.IsNullOrWhiteSpace(network.TcpOnlyDetail) ? "未取得完整 TCP-only 生效证据，需要新版管理员助手" : network.TcpOnlyDetail;
        return Result(ClaudeDamnCheckIds.TcpOnlyPolicy, "Claude 出站 UDP 阻断", status, true, detail);
    }

    private static bool Collected(NetworkSnapshot network, string id) =>
        network.Observations?.TryGetValue(id, out var observation) == true && observation.Succeeded;

    private static bool CanProbeBrowser(NetworkSnapshot network) => !network.LocalPolicyPending && Collected(network, ClaudeDamnCheckIds.DefaultRoute) &&
        network.DestinationRoutes is { Count: > 0 } && network.DestinationRoutes.All(route => route.Matches);

    internal static bool LocalPolicyReady(ClaudeDamnConfig config, NetworkSnapshot network) =>
        network.LiveRoutes?.MustBlock != true &&
        (!config.BlockDesktopTelemetry || network.LiveRoutes?.MatchesTelemetrySetting(true) == true) &&
        CanProbeBrowser(network) && network.PublicIpv6Routes is not { Count: > 0 } &&
        EvaluateFirewallReadiness(network).Passed && EvaluateWfpPolicy(config, network).Passed &&
        EvaluateTcpOnly(config, network).Passed;

    internal static bool ExternalPolicyReady(ClaudeDamnConfig config, NetworkSnapshot network) =>
        EvaluateEgressIp(config, network).Passed && EvaluateIpv6(config, network).Passed;

    private static bool TrySplitEndpoint(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || colon >= endpoint.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(endpoint[(colon + 1)..], out port))
        {
            return false;
        }

        host = endpoint[..colon].Trim('[', ']');
        return !string.IsNullOrEmpty(host);
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    private static CheckResult EvaluateIpConsistency(ClaudeDamnConfig config, NetworkSnapshot network, bool running)
    {
        const string id = ClaudeDamnCheckIds.IpConsistency;
        const string title = "出口 IP 稳定性";
        if (config.IsCheckDisabled(id)) return Skipped(id, title);
        if (!running || network.ProxyPathSkipped || network.LocalPolicyPending ||
            network.IpDriftCount48h == 0 || string.IsNullOrWhiteSpace(network.ExitIp))
            return new(id, title, CheckStatus.Skip, false,
                running ? "等待 Claude 运行期间的有效出口采样" : "Claude 未运行，本次不记录出口 IP",
                new Dictionary<string, string> { ["collection_state"] = "not-provided" });

        var changed = network.PreviousExitIp.Length > 0 && network.PreviousExitIp != network.ExitIp;
        var detail = $"48h 内 Claude 使用了 {network.IpDriftCount48h} 个出口 IP";
        if (changed) detail += $"，{network.PreviousExitIp} → {network.ExitIp}";
        var warn = changed || network.IpDriftCount48h >= 3;
        if (config.ExitIpAllowlistEnabled && config.AllowsExitIp(network.ExitIp))
        {
            detail += "，当前出口在白名单内";
            warn = false;
        }
        return Result(id, title, warn ? CheckStatus.Warn : CheckStatus.Ok, config.BlockOnWarning, detail);
    }

    private static CheckResult EvaluateTimezone(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Timezone))
        {
            return Skipped(ClaudeDamnCheckIds.Timezone, "时区一致性");
        }

        var status = CheckStatus.Warn;
        var detail = "无法根据当前出口解析时区";
        if (!string.IsNullOrWhiteSpace(network.ExitWindowsTimezone))
        {
            status = string.Equals(
                network.CurrentWindowsTimezone,
                network.ExitWindowsTimezone,
                StringComparison.OrdinalIgnoreCase)
                ? CheckStatus.Ok
                : CheckStatus.Warn;
            detail = status == CheckStatus.Ok
                ? $"系统时区 {network.CurrentWindowsTimezone}，出口时区 {network.ExitTimezone}"
                : $"系统时区 {network.CurrentWindowsTimezone}，出口时区 {network.ExitTimezone}，目标 {network.ExitWindowsTimezone}";
        }

        return Result(ClaudeDamnCheckIds.Timezone, "时区一致性", status, blocking: false, detail);
    }

    private static CheckResult EvaluateLocale(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Locale))
        {
            return Skipped(ClaudeDamnCheckIds.Locale, "系统地区 Locale");
        }

        if (string.IsNullOrWhiteSpace(network.CurrentLocale) || string.IsNullOrWhiteSpace(network.ExpectedLocale))
        {
            return Result(ClaudeDamnCheckIds.Locale, "系统地区 Locale", CheckStatus.Warn, blocking: false, "尚未读取到系统或目标地区格式");
        }

        var matched = string.Equals(network.CurrentLocale, network.ExpectedLocale, StringComparison.OrdinalIgnoreCase);
        return Result(
            ClaudeDamnCheckIds.Locale,
            "系统地区 Locale",
            matched ? CheckStatus.Ok : CheckStatus.Warn,
            blocking: false,
            matched
                ? $"系统地区格式 {network.CurrentLocale} 与出口目标一致"
                : $"系统地区 {network.CurrentLocale}（期望 {network.ExpectedLocale}，可在「设置 → 出口与地区」中同步）");
    }

    private CheckResult EvaluateGatewayDomain(ClaudeDamnConfig config, NetworkSnapshot network, bool ready)
    {
        const string id = ClaudeDamnCheckIds.Dns;
        const string title = "上游域名连接";
        if (config.IsCheckDisabled(id)) return Skipped(id, title);
        var gateway = network.IndependentGateway;
        var now = _clock.UtcNow;
        if (!ready || !network.HelperAlive || network.FirewallPolicyEffective != true || gateway?.IsFresh(now) != true)
            return Result(id, title, CheckStatus.Unknown, false, "独立网关未就绪，暂时无法验证上游域名连接");
        if (gateway.Domain is not { } probe)
            return Result(id, title, CheckStatus.Unknown, false, "未取得上游域名探测结果，请复检并确认助手已更新");
        if (probe.CheckedAt > now || now - probe.CheckedAt > TimeSpan.FromMinutes(config.FullIntervalMinutes))
            return Result(id, title, CheckStatus.Unknown, false, "上游域名探测结果已过期，请复检");
        if (!probe.Responded)
            return Result(id, title, CheckStatus.Warn, false,
                $"{GatewayDomainProbe.Host} · {(string.IsNullOrWhiteSpace(probe.Error) ? "无法核验域名连接" : probe.Error)}");
        return Result(id, title, CheckStatus.Ok, false,
            $"SOCKS5 上游已按域名连接 {GatewayDomainProbe.Host}，TLS 校验通过");
    }

    /// <summary>
    /// Claude resolves names through the gateway, so its own domains should never reach Windows. Other names are only
    /// mentioned: the browser inside Claude Desktop asks Windows for every website the user opens there.
    /// </summary>
    private static CheckResult EvaluateDnsLeak(ClaudeDamnConfig config, NetworkSnapshot network, bool ready)
    {
        const string id = ClaudeDamnCheckIds.DnsLeak;
        const string title = "DNS 泄露";
        if (config.IsCheckDisabled(id)) return Skipped(id, title);
        if (!ready) return Result(id, title, CheckStatus.Unknown, false, "独立网关未就绪，暂时无法监听 Claude 的 DNS 查询");
        if (network.IndependentGateway?.Dns is not { } watch)
            return Result(id, title, CheckStatus.Unknown, false, "当前助手不支持 DNS 泄露检测，请更新并重启管理员助手");
        var own = watch.OfClaude(config);
        var leaked = own.Count(lookup => !lookup.ByClash);
        if (leaked > 0)
            return Result(id, title, CheckStatus.Warn, false, $"Claude 自己的 {leaked} 个域名由 Windows 查询，没有经过独立网关");
        if (!watch.Listening)
            return Result(id, title, CheckStatus.Unknown, false,
                watch.Error.Length > 0 ? watch.Error : "正在启动 DNS 监听，请稍后复检");
        var others = watch.Lookups.Count - own.Count;
        return Result(id, title, CheckStatus.Ok, false, (own.Count > 0
            ? $"Claude 自己的 {own.Count} 个域名由 Windows 查询，全部由 Clash 的 TUN 处理"
            : $"{watch.Since.ToLocalTime():MM-dd HH:mm} 开始监听，未发现 Claude 自己的域名泄露") +
            (others > 0 ? $"。另有 {others} 个其他域名由 Windows 查询" : ""));
    }

    private static CheckResult EvaluateDns(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Dns))
        {
            return Skipped(ClaudeDamnCheckIds.Dns, "DNS");
        }

        if (network.ProxyPathSkipped)
        {
            return OptionalResult(config, ClaudeDamnCheckIds.Dns, "DNS", CheckStatus.Fail, blockingWhenFail: true, "代理路径不可用，无法验证 DNS");
        }

        if (network.DnsServers.Count == 0)
        {
            return OptionalResult(config, ClaudeDamnCheckIds.Dns, "DNS", CheckStatus.Unknown, blockingWhenFail: true, "没有取得 VPN 网卡 DNS");
        }

        // If real DNS resolution was captured, validate Fake-IP tunnel on Fake-IP adapters
        if (Collected(network, ClaudeDamnCheckIds.Dns) && network.ResolvedClaudeIps is { Count: > 0 } &&
            network.ResolvedClaudeIps.All(ip => IPAddress.TryParse(ip, out _)))
        {
            var allFakeIp = network.ResolvedClaudeIps.All(ip => ip.StartsWith("198.18.", StringComparison.Ordinal));
            if (network.AdapterIsFakeIp && !allFakeIp)
            {
                return OptionalResult(
                    config,
                    ClaudeDamnCheckIds.Dns,
                    "DNS",
                    CheckStatus.Fail,
                    blockingWhenFail: true,
                    $"Fake-IP TUN 已在线，但 claude.ai 解析未走隧道（{string.Join(", ", network.ResolvedClaudeIps)}）");
            }

            return Result(
                ClaudeDamnCheckIds.Dns,
                "DNS",
                CheckStatus.Ok,
                blocking: true,
                $"DNS {string.Join(", ", network.DnsServers)}；{network.DnsProbeDetail}");
        }

        if (!string.IsNullOrWhiteSpace(network.DnsProbeDetail) &&
            (network.DnsProbeDetail.Contains("失败", StringComparison.OrdinalIgnoreCase) ||
             network.DnsProbeDetail.Contains("未解析", StringComparison.OrdinalIgnoreCase)))
        {
            return OptionalResult(
                config,
                ClaudeDamnCheckIds.Dns,
                "DNS",
                CheckStatus.Unknown,
                blockingWhenFail: true,
                $"DNS {string.Join(", ", network.DnsServers)}；{network.DnsProbeDetail}");
        }

        return OptionalResult(
            config,
            ClaudeDamnCheckIds.Dns,
            "DNS",
            CheckStatus.Unknown,
            blockingWhenFail: true,
            "未取得有效 DNS 解析结果；本项仅验证解析与 Fake-IP 特征，不证明完整 DNS 防泄漏");
    }

    private static CheckResult EvaluateIpv6(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.ExitIpAllowlistEnabled && !string.IsNullOrWhiteSpace(network.ExitIpv6))
            return Result(ClaudeDamnCheckIds.Ipv6, "IPv6 出口", CheckStatus.Fail, true,
                "出口 IP 白名单仅允许指定的 IPv4，检测到额外的公网 IPv6 出口");
        if (config.ClaudeRoutingEnabled && !string.IsNullOrWhiteSpace(network.ExitIpv6))
            return Result(ClaudeDamnCheckIds.Ipv6, "IPv6 出口", CheckStatus.Fail, true,
                "指定 IPv4 出口模式下仍探测到公网 IPv6 出口");
        var leakingNonTunAdapters = network.PublicIpv6Routes ?? Array.Empty<string>();
        if (leakingNonTunAdapters.Count > 0)
        {
            return Result(
                ClaudeDamnCheckIds.Ipv6,
                "IPv6 出口",
                CheckStatus.Fail,
                blocking: true,
                $"非 VPN 网卡存在公网/NAT64 IPv6 出站路由：{string.Join("、", leakingNonTunAdapters)}（存在双栈旁路泄漏风险）");
        }

        if (!Collected(network, ClaudeDamnCheckIds.Ipv6))
            return Result(ClaudeDamnCheckIds.Ipv6, "IPv6 出口", CheckStatus.Unknown, true,
                "IPv6 路由读取失败或尚未完成，无法排除旁路");

        var ipv6Status = CheckStatus.Ok;
        var ipv6Detail = "没有检测到在线公网 IPv6 地址或直连路由";
        if (network.HasIpv6 && string.IsNullOrWhiteSpace(network.ExitIpv6))
        {
            var hasNoPublicIpv6Egress = network.Ipv6ProbeDetail.Contains(
                "返回的地址不是 IPv6",
                StringComparison.OrdinalIgnoreCase);
            ipv6Status = hasNoPublicIpv6Egress ? CheckStatus.Ok : CheckStatus.Unknown;
            ipv6Detail = hasNoPublicIpv6Egress
                ? "VPN IPv6 路由已接管，但公网出口没有 IPv6 地址，未发现 IPv6 直连泄漏"
                : string.IsNullOrWhiteSpace(network.Ipv6ProbeDetail)
                    ? "检测到 VPN IPv6 路由，但没有取得公网 IPv6 出口"
                    : network.Ipv6ProbeDetail;
        }
        else if (network.HasIpv6 && !IsExpectedIpv6(network, config))
        {
            ipv6Status = CheckStatus.Fail;
            ipv6Detail = $"IPv6 出口 {network.ExitIpv6}，国家 {network.ExitIpv6Country}，与目标出口不一致";
        }
        else if (network.HasIpv6)
        {
            ipv6Detail = $"IPv6 出口 {network.ExitIpv6}，国家 {network.ExitIpv6Country}";
        }

        return Result(ClaudeDamnCheckIds.Ipv6, "IPv6 出口", ipv6Status, network.HasIpv6, ipv6Detail);
    }

    private static bool StunTimedOut(StunResult result) =>
        result.Status == "unknown" && (result.Detail.Contains("STUN 超时") ||
            result.Detail.Contains("UDP timeout", StringComparison.OrdinalIgnoreCase));

    private static string WebRtcHint(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (network.ProxyPathSkipped || network.LocalPolicyPending)
            return "先核验代理、TUN 和本地防护，再复检 WebRTC";
        if (!HasExpectedWebRtcAddress(network))
            return "缺少出口基准，先复检出口 IP";
        var stun = network.StunResults;
        var ice = network.BrowserWebRtc;
        var reject = WebRtcPolicies.Normalize(config.WebRtcPolicy) == WebRtcPolicies.Reject;
        if (reject && network.ClashRulesLoaded != true)
            return "未核验 STUN 拒绝规则，请检查 Clash 置顶规则";
        if (stun.Count == 0) return "未运行原生探针，请检查 STUN 服务配置后复检";
        if (stun.Any(r => r.Detail.Contains("ProbeRouteException")))
            return "STUN 路由未通过校验，请检查 TUN 最佳路由";
        if (stun.Any(r => r.Detail.Contains("响应未包含有效映射地址")))
            return "STUN 响应无效，请核对服务地址和端口";
        if (stun.All(r => r.Detail.Contains("未取得") || r.Detail.Contains("DNS")))
            return "没有解析到可用的 STUN 地址，请检查 DNS";
        if (ice is { Supported: false } or { Status: "error" })
            return "浏览器探针不可用，请检查 WebView2 和本地检测页";
        if (stun.All(StunTimedOut) && !reject)
            return "请检查节点 UDP 转发和 STUN 端口，超时无法证明安全";
        if (ice is { Complete: false } or { Status: not "complete" })
            return "ICE 未完成，请检查 WebView2 和 STUN 连通性后复检";
        if (ice?.Errors?.Any(e => e.Code == 701 && e.Text.Contains("host lookup", StringComparison.OrdinalIgnoreCase)) == true)
            return "ICE 701 主机解析失败，请核对 STUN 域名和 DNS";
        if (ice?.Errors is { Count: > 0 }) return "ICE 服务器报错，请按错误码检查服务连通性";
        if (reject && stun.Any(r => !ClashInspector.PinnedPorts.Contains(r.Port.ToString())))
            return "部分 STUN 端口不在已核验的拒绝规则内";
        if (ice is null) return "未采集浏览器候选，请在桌面端复检 WebRTC";
        return "未取得可比较的 STUN 映射，请核对服务地址后复检";
    }

    private static string WebRtcProbeSummary(NetworkSnapshot network)
    {
        var results = network.StunResults;
        var stun = results.Count == 0 ? "STUN 未探测"
            : $"STUN {results.Count(r => r.Status == "ok")}/{results.Count}" +
              (results.All(StunTimedOut) ? " 全部超时" : "");
        var ice = network.BrowserWebRtc;
        var reason = ice switch
        {
            null => "ICE 未运行",
            { Supported: false } => "ICE 不可用",
            { Complete: false, Status: "incomplete" } => "ICE 超时",
            _ when !ice.Complete || !string.Equals(ice.Status, "complete", StringComparison.OrdinalIgnoreCase) => "ICE 未完成",
            { Errors.Count: > 0 } => $"ICE 错误 {ice.Errors.Count} 个",
            _ => "ICE 已完成"
        };
        var candidates = ice is { Supported: true } ? $" · 公网候选 {ice.Candidates.Count(c => c.Kind == "public")}" : "";
        return $"{stun} · {reason}{candidates}";
    }

    private static CheckResult EvaluateWebRtc(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.WebRtc))
        {
            return Skipped(ClaudeDamnCheckIds.WebRtc, "WebRTC 泄露");
        }

        var stunAddresses = network.StunResults
            .Where(result => result.Status == "ok" && !string.IsNullOrWhiteSpace(result.Address))
            .Select(result => result.Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var nativeWebRtcStatus = stunAddresses.Length == 0
            ? CheckStatus.Unknown
            : !HasExpectedWebRtcAddress(network)
                ? CheckStatus.Unknown
                : stunAddresses.All(address => IsExpectedWebRtcAddress(address, network))
                    ? CheckStatus.Ok
                    : CheckStatus.Fail;
        var nativeWebRtcDetail = stunAddresses.Length == 0
            ? network.StunResults.Count == 0
                ? "没有可用的 STUN 探针"
                : BuildWebRtcUnknownDetail(network.StunResults)
            : !HasExpectedWebRtcAddress(network)
                ? $"STUN 地址 {string.Join(", ", stunAddresses)}，但当前 VPN 出口未知，无法确认是否泄露"
                : $"STUN 地址 {string.Join(", ", stunAddresses)}";
        var webrtcStatus = CombineWebRtcStatus(network, nativeWebRtcStatus);
        var detail = BuildWebRtcDetail(network, nativeWebRtcDetail);

        // Verified reject policy explains expected silence on native STUN when browser ICE reports no public leak.
        var verifiedRejectPolicy =
            string.Equals(WebRtcPolicies.Normalize(config.WebRtcPolicy), WebRtcPolicies.Reject, StringComparison.Ordinal) &&
            network.ClashRulesLoaded == true &&
            stunAddresses.Length == 0 &&
            nativeWebRtcStatus == CheckStatus.Unknown &&
            webrtcStatus == CheckStatus.Unknown &&
            network.StunResults.Count > 0 &&
            network.StunResults.All(r => StunTimedOut(r) && ClashInspector.PinnedPorts.Contains(r.Port.ToString())) &&
            network.BrowserWebRtc is { Supported: true, Complete: true, Status: "complete" } browser &&
            browser.Errors is not { Count: > 0 } &&
            !browser.Candidates.Any(c => c.Kind == "public");
        if (verifiedRejectPolicy)
        {
            return Result(
                ClaudeDamnCheckIds.WebRtc,
                "WebRTC 泄露",
                CheckStatus.Ok,
                blocking: true,
                $"STUN 端口已按 reject 策略验证拒绝（预期无响应）；{detail}");
        }

        // Confirmed WebRTC leak (Fail) MUST NEVER be downgraded by AllowOptionalFailures!
        if (webrtcStatus == CheckStatus.Fail)
        {
            return Result(ClaudeDamnCheckIds.WebRtc, "WebRTC 泄露", CheckStatus.Fail, blocking: true, detail);
        }

        if (webrtcStatus == CheckStatus.Warn)
        {
            return Result(
                ClaudeDamnCheckIds.WebRtc,
                "WebRTC 泄露",
                CheckStatus.Warn,
                blocking: false,
                $"原生 STUN 与浏览器公网候选均与出口一致，存在部分 ICE 解析告警；{detail}");
        }

        if (webrtcStatus == CheckStatus.Unknown)
        {
            var hint = WebRtcHint(config, network);
            return OptionalResult(config, ClaudeDamnCheckIds.WebRtc, "WebRTC 泄露", webrtcStatus, true,
                $"未验证 · {hint}。{detail}") with { Evidence = new Dictionary<string, string> { ["next_step"] = hint } };
        }
        return OptionalResult(config, ClaudeDamnCheckIds.WebRtc, "WebRTC 泄露", webrtcStatus, blockingWhenFail: true, detail);
    }

    private static CheckResult EvaluateWfpPolicy(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        var state = network.WfpPolicyState?.Trim().ToLowerInvariant() ?? "off";
        var detail = string.IsNullOrWhiteSpace(network.WfpPolicyDetail)
            ? $"WFP 状态：{state}"
            : network.WfpPolicyDetail;

        if (config.ManagedGatewayEnabled &&
            (!config.WfpStrictEnabled || config.WfpAllowLoopback || !network.HelperAlive ||
             !string.Equals(network.AdapterName, ClaudeDamnConfig.GatewayAdapter, StringComparison.OrdinalIgnoreCase)))
            return Result(ClaudeDamnCheckIds.WfpPolicy, "WFP 内核出站锁", CheckStatus.Fail, true, "托管网关要求专用 TUN 和严格 WFP，禁止回环");

        if (!config.WfpStrictEnabled)
        {
            var status = state switch
            {
                "active" => CheckStatus.Ok,
                "stale" => CheckStatus.Warn,
                _ => CheckStatus.Warn
            };
            return Result(ClaudeDamnCheckIds.WfpPolicy, "WFP 内核出站锁", status, blocking: false, detail);
        }

        return state == "active"
            ? Result(ClaudeDamnCheckIds.WfpPolicy, "WFP 内核出站锁", CheckStatus.Ok, blocking: true, detail)
            : Result(ClaudeDamnCheckIds.WfpPolicy, "WFP 内核出站锁", CheckStatus.Fail, blocking: true, detail);
    }

    private static CheckResult EvaluateClashRules(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.ClashRules))
        {
            return Skipped(ClaudeDamnCheckIds.ClashRules, "Clash 置顶路由");
        }

        if (string.IsNullOrWhiteSpace(network.ClashRulesStatus))
        {
            return Result(ClaudeDamnCheckIds.ClashRules, "Clash 置顶路由", CheckStatus.Warn, blocking: false, "尚未获取 Clash 路由状态");
        }

        var status = network.ClashRulesStatus.ToLowerInvariant() switch
        {
            "ok" => CheckStatus.Ok,
            "fail" => CheckStatus.Fail,
            _ => CheckStatus.Warn
        };
        return OptionalResult(
            config,
            ClaudeDamnCheckIds.ClashRules,
            "Clash 置顶路由",
            status,
            blockingWhenFail: true,
            network.ClashRulesDetail);
    }

    private static CheckResult EvaluateClientLanguage(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.ClientLanguage))
        {
            return Skipped(ClaudeDamnCheckIds.ClientLanguage, "Claude 客户端语言");
        }

        if (string.IsNullOrWhiteSpace(network.ClientLanguage))
        {
            return Result(
                ClaudeDamnCheckIds.ClientLanguage,
                "Claude 客户端语言",
                CheckStatus.Warn,
                blocking: false,
                "未能读取 Claude config.json 的 locale 设置（不代表 JS 运行态）");
        }

        var targetLocale = !string.IsNullOrWhiteSpace(network.ExpectedLocale)
            ? network.ExpectedLocale
            : CountryDefaults.GetExpectedLocale(config.ExpectedExitCountry ?? network.ExitCountry);
        var wantPrefix = targetLocale.Split('-')[0];
        var actualPrefix = network.ClientLanguage.Split('-')[0];
        var matched = string.Equals(actualPrefix, wantPrefix, StringComparison.OrdinalIgnoreCase);

        return Result(
            ClaudeDamnCheckIds.ClientLanguage,
            "Claude 客户端语言",
            matched ? CheckStatus.Ok : CheckStatus.Warn,
            blocking: false,
            matched
                ? $"Claude 配置语言={network.ClientLanguage}（匹配目标前缀 {wantPrefix}）"
                : $"Claude 配置语言={network.ClientLanguage}，期望 {wantPrefix} 前缀");
    }

    private static CheckResult EvaluateAsn(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Asn))
        {
            return Skipped(ClaudeDamnCheckIds.Asn, "ASN 网络类型");
        }

        if (string.IsNullOrWhiteSpace(network.AsnOrg))
        {
            return Result(
                ClaudeDamnCheckIds.Asn,
                "ASN 网络类型",
                CheckStatus.Warn,
                blocking: false,
                string.IsNullOrWhiteSpace(network.AsnDetail) ? "未获取到出口 ASN 信息" : network.AsnDetail);
        }

        var isIsp = string.Equals(network.AsnType, "Cable/DSL/ISP", StringComparison.OrdinalIgnoreCase) ||
            network.AsnType.Equals("isp", StringComparison.OrdinalIgnoreCase) ||
            network.AsnType.Equals("residential", StringComparison.OrdinalIgnoreCase);
        return Result(
            ClaudeDamnCheckIds.Asn,
            "ASN 网络类型",
            isIsp ? CheckStatus.Ok : CheckStatus.Warn,
            blocking: false,
            network.AsnDetail);
    }

    private static CheckResult EvaluateClaudeDomains(ClaudeDamnConfig config, NetworkSnapshot network, IReadOnlyList<CheckResult> checks)
    {
        const string id = ClaudeDamnCheckIds.ClaudeDomains;
        const string title = "Claude HTTPS";
        if (config.IsCheckDisabled(id)) return Skipped(id, title);

        if (network.ProxyPathSkipped || network.LocalPolicyPending)
        {
            var blockers = checks.Where(check => !check.Passed && check.Id switch
            {
                ClaudeDamnCheckIds.ProxyClient or ClaudeDamnCheckIds.VpnAdapter or ClaudeDamnCheckIds.LiveRoutes => true,
                ClaudeDamnCheckIds.DefaultRoute or ClaudeDamnCheckIds.WfpPolicy or ClaudeDamnCheckIds.FirewallReadiness
                    or ClaudeDamnCheckIds.TcpOnlyPolicy => network.ProxyClientAlive && !string.IsNullOrWhiteSpace(network.AdapterName),
                ClaudeDamnCheckIds.Ipv6 => !network.ProxyPathSkipped || network.PublicIpv6Routes is { Count: > 0 },
                ClaudeDamnCheckIds.ClaudeRouting => network.ClaudeEgress is not null,
                ClaudeDamnCheckIds.EgressIp => !network.ProxyPathSkipped,
                _ => false
            }).ToArray();
            var reason = blockers.Length == 0 ? "网络保护未就绪" : string.Join("、", blockers.Select(check => check.Title)) + "未通过";
            return OptionalResult(config, id, title, network.ProxyPathSkipped ? CheckStatus.Fail : CheckStatus.Unknown,
                blockingWhenFail: true, $"未发起 HTTPS 请求 · {reason}，请先修复后复检") with
            {
                Evidence = new Dictionary<string, string> { ["blocked_by"] = string.Join(",", blockers.Select(check => check.Id)) }
            };
        }

        if (network.Observations?.ContainsKey(id) != true)
            return OptionalResult(config, id, title, CheckStatus.Unknown, true, "未采集 HTTPS 结果，请复检");

        var core = config.EffectiveClaudeDomains;
        var liveObservation = network.Observations.GetValueOrDefault(ClaudeDamnCheckIds.LiveRoutes);
        var routes = liveObservation is { Succeeded: true, IsCached: false } &&
            network.LiveRoutes is { Collected: true } live ? live.HttpsRoutes : null;
        var results = core.Concat(network.ClaudeHttps.Keys.Order(StringComparer.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(domain =>
                ClaudeHttpsResult.Classify(domain, network.ClaudeHttps.GetValueOrDefault(domain))
                    .WithEvidence(core.Contains(domain), network.DomainExits,
                        routes?.GetValueOrDefault(domain) ?? ClientRoute.None)).ToArray();
        var issues = results.Where(result => result.IsCore && result.Status != CheckStatus.Ok)
            .OrderByDescending(result => result.Status == CheckStatus.Unknown).ToArray();
        var status = !Collected(network, id) ? CheckStatus.Unknown : issues.FirstOrDefault()?.Status ?? CheckStatus.Ok;
        var summary = $"通过 {core.Count - issues.Length}/{core.Count}";
        if (issues.Length > 0)
            summary = $"{issues[0].HttpDisplay} · {summary}";
        if (status == CheckStatus.Unknown && !issues.Any(issue => issue.Status == CheckStatus.Unknown))
            summary = "HTTPS 采集未完成，请复检";
        if (network.DomainExits is { } evidence)
        {
            var matched = results.Count(r => r.ExitMatches == true);
            var different = results.Count(r => r.ExitMatches == false);
            var responded = results.Count(r => ClaudeHttpsResult.HasResponse(r.Code));
            if ((different > 0 || responded < results.Length) && status == CheckStatus.Ok) status = CheckStatus.Warn;
            var missing = results.Length - matched - different;
            var extraFailures = results.Count(r => !r.IsCore && !r.Responded);
            var extraSummary = extraFailures > 0 ? $" · 非核心未响应 {extraFailures}" : "";
            var baseline = string.IsNullOrWhiteSpace(evidence.Baseline) ? "未取得" : evidence.Baseline;
            summary = $"核心 {summary} · HTTP 可达 {responded}/{results.Length}{extraSummary}" +
                $" · 出口一致 {matched}/{matched + different} · 未验证 {missing} · 出口异常 {different}" +
                $" · 基准 {baseline}" + (evidence.ControllerAvailable ? "" : " · 动态域名未采集");
        }
        return OptionalResult(config, id, title, status, blockingWhenFail: true, summary) with { HttpsResults = results };
    }

    private static IReadOnlyList<CheckResult> EvaluateIpReputation(ClaudeDamnConfig config, NetworkSnapshot network)
    {
        var results = new List<CheckResult>(4);
        var rep = network.IpReputation;
        var unavailable = config.IpReputation is null || string.IsNullOrWhiteSpace(config.IpReputation.Url)
            ? "未配置信誉数据源（可在「设置 → IP 信誉数据源」中配置 HTTPS 接口）"
            : !string.IsNullOrWhiteSpace(network.IpReputationError)
                ? network.IpReputationError
                : rep is null
                    ? "信誉数据源探测失败或未返回可用数据"
                    : string.Empty;

        // 1. Score
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepScore))
        {
            results.Add(Skipped(ClaudeDamnCheckIds.IpRepScore, "IP 纯净度"));
        }
        else if (!string.IsNullOrEmpty(unavailable))
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepScore, "IP 纯净度", CheckStatus.Warn, false, unavailable));
        }
        else if (rep!.Score.HasValue)
        {
            var threshold = config.IpReputation!.Threshold;
            var levelSuffix = string.IsNullOrWhiteSpace(rep.Level) ? string.Empty : $" · {rep.Level}";
            var dirty = threshold > 0 && rep.Score.Value >= threshold;
            results.Add(OptionalResult(
                config,
                ClaudeDamnCheckIds.IpRepScore,
                "IP 纯净度",
                dirty ? CheckStatus.Fail : CheckStatus.Ok,
                blockingWhenFail: true,
                $"风险分 {rep.Score.Value:0.#}{levelSuffix}" + (threshold > 0 ? $"（阈值 {threshold:0.#}）" : string.Empty)));
        }
        else
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepScore, "IP 纯净度", CheckStatus.Warn, false, "数据源未提供风险分（缺字段不视为无风险）"));
        }

        // 2. Proxy / VPN / Tor flags
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepProxy))
        {
            results.Add(Skipped(ClaudeDamnCheckIds.IpRepProxy, "IP 代理标记"));
        }
        else if (!string.IsNullOrEmpty(unavailable))
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepProxy, "IP 代理标记", CheckStatus.Warn, false, unavailable));
        }
        else
        {
            var flags = new List<string>();
            var hit = false;
            var hasUnknown = false;
            void InspectFlag(bool? value, string label)
            {
                if (!value.HasValue)
                {
                    flags.Add($"{label} 未知");
                    hasUnknown = true;
                }
                else if (value.Value)
                {
                    flags.Add($"{label} 命中");
                    hit = true;
                }
                else
                {
                    flags.Add($"{label} 否");
                }
            }

            InspectFlag(rep!.IsProxy, "公开代理");
            InspectFlag(rep.IsVpn, "VPN");
            InspectFlag(rep.IsTor, "Tor");
            var status = hit ? CheckStatus.Fail : hasUnknown ? CheckStatus.Warn : CheckStatus.Ok;
            results.Add(OptionalResult(config, ClaudeDamnCheckIds.IpRepProxy, "IP 代理标记", status, blockingWhenFail: true, string.Join(" · ", flags)));
        }

        // 3. Hosting / Datacenter
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepHosting))
        {
            results.Add(Skipped(ClaudeDamnCheckIds.IpRepHosting, "IP 机房属性"));
        }
        else if (!string.IsNullOrEmpty(unavailable))
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepHosting, "IP 机房属性", CheckStatus.Warn, false, unavailable));
        }
        else if (rep!.IsHosting.HasValue)
        {
            results.Add(Result(
                ClaudeDamnCheckIds.IpRepHosting,
                "IP 机房属性",
                rep.IsHosting.Value ? CheckStatus.Warn : CheckStatus.Ok,
                blocking: false,
                rep.IsHosting.Value ? "机房/数据中心地址" : "非机房地址"));
        }
        else
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepHosting, "IP 机房属性", CheckStatus.Warn, false, "数据源未提供机房属性"));
        }

        // 4. Blacklist
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepBlacklist))
        {
            results.Add(Skipped(ClaudeDamnCheckIds.IpRepBlacklist, "IP 黑名单"));
        }
        else if (!string.IsNullOrEmpty(unavailable))
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepBlacklist, "IP 黑名单", CheckStatus.Warn, false, unavailable));
        }
        else if (rep!.BlacklistCount.HasValue)
        {
            var dirty = rep.BlacklistCount.Value >= 1;
            if (rep.Drop is { } drop)
            {
                results.Add(Result(ClaudeDamnCheckIds.IpRepBlacklist, "IP 黑名单", dirty ? CheckStatus.Warn : CheckStatus.Ok,
                    false, $"Spamhaus DROP IPv4 · {(dirty ? "命中" : "未命中")} · 名单 {drop.Published:yyyy-MM-dd} UTC"));
            }
            else results.Add(OptionalResult(
                config,
                ClaudeDamnCheckIds.IpRepBlacklist,
                "IP 黑名单",
                dirty ? CheckStatus.Fail : CheckStatus.Ok,
                blockingWhenFail: true,
                dirty ? $"黑名单/滥用命中 {rep.BlacklistCount.Value:0.#} 项" : $"未命中（{rep.BlacklistCount.Value:0.#}）"));
        }
        else if (config.IpReputation?.Url == IpReputationConfig.DefaultFreeUrl)
        {
            // Missing or incomplete list data must never count as a negative match.
            results.Add(new(ClaudeDamnCheckIds.IpRepBlacklist, "IP 黑名单", CheckStatus.Skip, false,
                rep.Drop?.Error is { } error ? $"Spamhaus DROP 未核验 · {error}" : "当前数据源未提供黑名单计数",
                new Dictionary<string, string> { ["collection_state"] = "not-provided" }));
        }
        else
        {
            results.Add(Result(ClaudeDamnCheckIds.IpRepBlacklist, "IP 黑名单", CheckStatus.Warn, false, "数据源未提供黑名单信息"));
        }

        if (unavailable.Length == 0 && rep?.Sources is { } sources)
            IpReputationComparison.Annotate(results, sources, config, rep);
        return results;
    }

    private static CheckResult OptionalResult(
        ClaudeDamnConfig config,
        string id,
        string title,
        CheckStatus status,
        bool blockingWhenFail,
        string detail)
    {
        if (config.IsCheckDisabled(id))
        {
            return Skipped(id, title);
        }

        if (config.AllowOptionalFailures && (status == CheckStatus.Fail || status == CheckStatus.Unknown))
        {
            return Result(id, title, CheckStatus.Warn, blocking: false, $"非关键失败已降级（{detail}）");
        }

        var blocking = status == CheckStatus.Warn ? config.BlockOnWarning : blockingWhenFail;
        return Result(id, title, status, blocking, detail);
    }

    private static CheckResult Skipped(string id, string title) =>
        Result(id, title, CheckStatus.Skip, blocking: false, "用户已禁用（跳过不代表通过）");

    private static CheckStatus CombineWebRtcStatus(
        NetworkSnapshot network,
        CheckStatus nativeStatus)
    {
        if (network.BrowserWebRtc is null)
        {
            return nativeStatus;
        }

        var browser = network.BrowserWebRtc;
        if (nativeStatus == CheckStatus.Fail)
        {
            return CheckStatus.Fail;
        }

        var publicCandidates = browser.Candidates
            .Where(candidate => candidate.Kind == "public")
            .ToArray();
        if (publicCandidates.Length > 0 && !HasExpectedWebRtcAddress(network))
        {
            return CheckStatus.Unknown;
        }

        if (publicCandidates.Any(candidate => !IsExpectedWebRtcAddress(candidate.Address, network)))
        {
            return CheckStatus.Fail;
        }

        if (!browser.Supported ||
            !browser.Complete ||
            !string.Equals(browser.Status, "complete", StringComparison.OrdinalIgnoreCase))
        {
            return CheckStatus.Unknown;
        }

        if (browser.Errors is { Count: > 0 })
        {
            var verifiedLookupWarnings = nativeStatus == CheckStatus.Ok &&
                publicCandidates.Length > 0 &&
                network.StunResults.All(result =>
                    result.Status == "ok" && !string.IsNullOrWhiteSpace(result.Address)) &&
                browser.Errors.All(error =>
                    error.Code == 701 &&
                    error.Text.Contains("STUN host lookup received error", StringComparison.OrdinalIgnoreCase) &&
                    network.StunResults.Any(result => string.Equals(
                        error.Url,
                        $"stun:{result.Server}:{result.Port}",
                        StringComparison.OrdinalIgnoreCase)));
            return verifiedLookupWarnings ? CheckStatus.Warn : CheckStatus.Unknown;
        }

        if (nativeStatus != CheckStatus.Ok)
        {
            return nativeStatus;
        }

        return CheckStatus.Ok;
    }

    private static bool IsExpectedWebRtcAddress(string address, NetworkSnapshot network)
    {
        static IPAddress? Canonical(string value) => IPAddress.TryParse(value, out var ip)
            ? ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip : null;
        return Canonical(address) is { } candidate &&
            (candidate.Equals(Canonical(network.ExitIp)) || candidate.Equals(Canonical(network.ExitIpv6)));
    }

    private static bool HasExpectedWebRtcAddress(NetworkSnapshot network) =>
        !string.IsNullOrWhiteSpace(network.ExitIp) ||
        !string.IsNullOrWhiteSpace(network.ExitIpv6);

    private static string BuildWebRtcUnknownDetail(IReadOnlyList<StunResult> results)
    {
        var details = string.Join(
            "；",
            results.Select(result => $"{result.Server}:{result.Port} {result.Status} {result.Detail}"));
        return details;
    }

    private static string BuildWebRtcDetail(NetworkSnapshot network, string nativeDetail)
    {
        if (network.BrowserWebRtc is null)
        {
            return nativeDetail;
        }

        var browser = network.BrowserWebRtc;
        var candidates = browser.Candidates.Count == 0
            ? "浏览器没有返回可展示的候选地址"
            : string.Join(
                "；",
                browser.Candidates.Select(candidate => $"{candidate.Address}（{candidate.Kind}/{candidate.AddressFamily}）"));
        var errors = browser.Errors is { Count: > 0 }
            ? string.Join(
                "；",
                browser.Errors.Select(error => $"ICE 错误 {error.Url} code={error.Code} {error.Text}".Trim()))
            : "浏览器没有报告 ICE 错误";
        var browserDetail = $"浏览器 ICE {browser.Status}：{browser.Detail}；候选 {candidates}；{errors}";
        return $"{browserDetail}；原生 STUN {nativeDetail}";
    }

    internal static bool IsExpectedExit(string ip, string country, ClaudeDamnConfig config)
    {
        if (!config.AllowsExitIp(ip)) return false;
        if (string.Equals(country, "CN", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(config.ExpectedExitCountry, "CN", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.ExpectedExitIp) &&
            !string.Equals(config.ExpectedExitIp, ip, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(config.ExpectedExitCountry) ||
               string.Equals(config.ExpectedExitCountry, country, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpectedIpv6(NetworkSnapshot network, ClaudeDamnConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ExpectedExitCountry) &&
            !string.Equals(config.ExpectedExitCountry, network.ExitIpv6Country, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(network.ExitCountry) ||
               string.IsNullOrWhiteSpace(network.ExitIpv6Country) ||
               string.Equals(network.ExitCountry, network.ExitIpv6Country, StringComparison.OrdinalIgnoreCase);
    }

    private static List<CheckResult> AttachEvidence(
        List<CheckResult> checks,
        ClaudeDamnConfig config,
        NetworkSnapshot network,
        IReadOnlyList<ProcessInfo> processes)
    {
        var enriched = new List<CheckResult>(checks.Count);
        foreach (var check in checks)
        {
            var ev = new Dictionary<string, string>(check.Evidence, StringComparer.OrdinalIgnoreCase);
            if (check.Status == CheckStatus.Skip)
            {
                ev["skipped"] = "true";
            }
            else
            {
                if (ClaudeDamnCheckIds.IpReputationIds.Contains(check.Id))
                    ev["configured"] = !string.IsNullOrWhiteSpace(config.IpReputation?.Url) ? "true" : "false";
                switch (check.Id)
                {
                    case ClaudeDamnCheckIds.ClaudeProcess:
                        ev["count"] = processes.Count.ToString();
                        ev["pids"] = string.Join(",", processes.Select(p => p.ProcessId));
                        break;
                    case ClaudeDamnCheckIds.ProxyClient:
                        ev["mode"] = ProxyClientModes.Normalize(config.ProxyClientMode);
                        ev["client"] = network.ProxyClientName;
                        ev["alive"] = network.ProxyClientAlive ? "true" : "false";
                        break;
                    case ClaudeDamnCheckIds.VpnAdapter:
                        ev["adapter"] = network.AdapterName;
                        ev["fake_ip"] = network.AdapterIsFakeIp ? "true" : "false";
                        ev["guid"] = network.AdapterGuid;
                        break;
                    case ClaudeDamnCheckIds.DefaultRoute:
                        if (config.IndependentGatewayEnabled)
                        {
                            ev["mode"] = "claude-only";
                            ev["tcp_endpoint"] = $"127.0.0.1:{ClaudeDamnConfig.IndependentPort}";
                            ev["gateway_ready"] = network.IndependentGateway?.Ready == true ? "true" : "false";
                            break;
                        }
                        ev["gateway"] = network.Gateway;
                        ev["has_default_route"] = network.AdapterHasDefaultRoute ? "true" : "false";
                        ev["best_routes"] = string.Join(";", (network.DestinationRoutes ?? Array.Empty<DestinationRoute>())
                            .Select(route => $"{route.Destination}:if={route.InterfaceIndex},tun={route.ExpectedInterfaceIndex},ok={route.Succeeded}"));
                        break;
                    case ClaudeDamnCheckIds.EgressIp:
                        ev["ip"] = network.ExitIp;
                        if (config.ExitIpAllowlistEnabled)
                        {
                            ev["exit_allowlist"] = string.IsNullOrWhiteSpace(network.ExitIp) ? "未取得出口"
                                : config.AllowsExitIp(network.ExitIp) ? "已匹配" : "未匹配";
                            if (check.Detail.Contains("白名单", StringComparison.Ordinal))
                                ev["next_step"] = ProtectionPolicyEvaluator.PendingExit(config, network.IndependentGateway) is null
                                    ? "请切换到白名单内的节点，或在设置的「出口与地区」中核实并修改白名单，然后完整复检。"
                                    : "如果是你换的节点，请在首页点击「确认新出口」。否则请切回原来的节点，然后完整复检。";
                        }
                        ev["country"] = network.ExitCountry;
                        ev["source"] = network.ExitIpSource;
                        ev["system_proxy"] = network.SystemProxyConfigured ? "true" : "false";
                        if (network.SystemProxyConfigured)
                        {
                            ev["system_proxy_uri"] = network.SystemProxyUri;
                            ev["tun_ip"] = network.TunDirectExitIp;
                            ev["tun_country"] = network.TunDirectExitCountry;
                        }
                        break;
                    case ClaudeDamnCheckIds.IpConsistency:
                        ev["ip"] = network.ExitIp;
                        ev["previous_ip"] = network.PreviousExitIp;
                        ev["drift_48h"] = network.IpDriftCount48h.ToString();
                        break;
                    case ClaudeDamnCheckIds.Timezone:
                        ev["exit_iana"] = network.ExitTimezone;
                        ev["exit_win"] = network.ExitWindowsTimezone;
                        ev["current_win"] = network.CurrentWindowsTimezone;
                        break;
                    case ClaudeDamnCheckIds.Locale:
                        ev["current"] = network.CurrentLocale;
                        ev["expected"] = network.ExpectedLocale;
                        break;
                    case ClaudeDamnCheckIds.Dns when config.IndependentGatewayEnabled:
                        ev["domain_target"] = GatewayDomainProbe.Host;
                        ev["domain_path"] = "独立网关的 SOCKS5 上游";
                        ev["dns_scope"] = "仅验证上游能按域名连接，是否泄露请看「DNS 泄露」";
                        if (check.Status == CheckStatus.Ok && network.IndependentGateway?.Domain?.HttpStatus is int code)
                            ev["domain_response"] = $"HTTP {code}（仅验证连接，不判断登录或访问权限）";
                        else
                            ev["next_step"] = "请先确认独立网关已就绪，再检查上游的域名分流规则并复检。";
                        break;
                    case ClaudeDamnCheckIds.DnsLeak:
                        ev["dns_scope"] = "Claude Desktop、内置 Code 和已纳入网关的 CLI。不含浏览器、专用窗口和 Claude 启动的其他程序";
                        if (network.IndependentGateway?.Dns is not { } watch) break;
                        ev["dns_since"] = watch.Since.ToLocalTime().ToString("MM-dd HH:mm:ss");
                        ev["dns_lookups"] = string.Join("；", watch.Lookups.Select(lookup => $"{lookup.Name} {lookup.Describe()}"));
                        var asked = watch.OfClaude(config);
                        if (asked.Count < watch.Lookups.Count)
                            ev["dns_others"] = "通常是 Claude 内置浏览器打开的网站，或 Claude 使用的第三方服务。" +
                                "域名可能被路由器或运营商看到，网页连接仍受独立网关限制。不想让它们看到时，请改用专用窗口打开网站。";
                        if (check.Status == CheckStatus.Warn)
                            ev["next_step"] = "查询由 Windows 的 DNS 服务代发，WFP 规则拦不到。请完全退出 Claude，再从 claude-damn 启动。" +
                                (asked.Any(lookup => lookup.BesidesClash)
                                    ? "Clash 的 TUN 已开启，但 Windows 也向其他 DNS 服务器发了查询，请确认 TUN 设置中的「严格路由」已开启。"
                                    : "如果仍然出现，可以开启 Clash 的 TUN 和「严格路由」，由它接管系统 DNS。") +
                                "重新启用独立网关会清空记录。";
                        break;
                    case ClaudeDamnCheckIds.Dns:
                        ev["servers"] = string.Join(",", network.DnsServers);
                        ev["claude_ips"] = string.Join(",", network.ResolvedClaudeIps ?? Array.Empty<string>());
                        ev["fake_ip"] = network.AdapterIsFakeIp ? "true" : "false";
                        break;
                    case ClaudeDamnCheckIds.Ipv6:
                        ev["has_ipv6"] = network.HasIpv6 ? "true" : "false";
                        ev["exit_ipv6"] = network.ExitIpv6;
                        ev["exit_ipv6_country"] = network.ExitIpv6Country;
                        ev["non_vpn_routes"] = string.Join(",", network.PublicIpv6Routes ?? Array.Empty<string>());
                        break;
                    case ClaudeDamnCheckIds.WebRtc when config.IndependentGatewayEnabled:
                        ev["udp_source"] = "gateway-wfp";
                        ev["wfp_state"] = network.WfpPolicyState;
                        ev["verification"] = "仅核验规则，未运行 STUN/ICE 探测或抓包";
                        if (check.Status != CheckStatus.Ok)
                            ev["next_step"] = "请确认独立网关和管理员助手在线，再复检 WFP 出站锁。";
                        break;
                    case ClaudeDamnCheckIds.WebRtc:
                        ev["udp_ice"] = WebRtcProbeSummary(network) +
                            (check.Evidence.TryGetValue("next_step", out var hint) ? $" · {hint}" : "");
                        ev["policy"] = WebRtcPolicies.Normalize(config.WebRtcPolicy);
                        ev["stun_ok"] = network.StunResults.Count(r => r.Status == "ok").ToString();
                        ev["browser_status"] = network.BrowserWebRtc?.Status ?? "none";
                        ev["public_candidates"] = string.Join(
                            ",",
                            network.BrowserWebRtc?.Candidates.Where(c => c.Kind == "public").Select(c => c.Address)
                            ?? Array.Empty<string>());
                        break;
                    case ClaudeDamnCheckIds.LiveRoutes when network.LiveRoutes is { } live:
                        ev["telemetry_enabled"] = live.TelemetryEnabled.ToString();
                        ev["controller_mode"] = live.ControllerMode;
                        if (live.Collected)
                        {
                            ev["sentry"] = live.Sentry.ToString();
                            ev["desktop_ingest"] = live.DesktopIngestCount.ToString();
                            ev["analytics"] = live.Analytics.ToString();
                            if (live.Services is { } services)
                            {
                                ev["datadog"] = services.Datadog.ToString();
                                ev["segment"] = services.Segment.ToString();
                                ev["statsig"] = services.Statsig.ToString();
                            }
                        }
                        if (live.ControllerMode == "gateway")
                        {
                            ev["analytics_enabled"] = live.AnalyticsEnabled.ToString();
                            if (live.GatewayBlocked is { } blocked) ev["gateway_blocked"] = blocked.ToString();
                            if (live.GatewaySample is { Services: not null } sample)
                            {
                                ev["analytics_blocked"] = sample.AnalyticsBlocked.ToString();
                                ev["cli_active"] = sample.CliActive.ToString();
                                ev["cli_blocked"] = sample.CliBlocked.ToString();
                            }
                            break;
                        }
                        ev["proxied"] = live.Proxied.ToString();
                        ev["direct"] = live.Direct.ToString();
                        ev["unverified"] = live.Unknown.ToString();
                        ev["reject_present"] = live.RejectPresent.ToString();
                        ev["reject_verified"] = live.RejectVerified.ToString();
                        ev["global_dns_verified"] = live.GlobalDnsVerified.ToString();
                        ev["global_dns_script"] = live.GlobalDnsScriptPresent.ToString();
                        ev["global_proxy_conflict"] = live.GlobalProxyConflict.ToString();
                        ev["proxy_connect_verified"] = live.ConnectVerified?.ToString() ?? "not-tested";
                        break;
                    case ClaudeDamnCheckIds.ActiveConnections:
                        if (network.InternalSocketPairs > 0)
                            ev["internal_pairs"] = network.InternalSocketPairs.ToString();
                        ev["total"] = network.ActiveConnections.Count.ToString();
                        ev["udp_bound_endpoints"] = (network.UdpEndpoints?.Count ?? 0).ToString();
                        ev["udp_semantics"] = "bound endpoints; not observed sends";
                        ev.TryAdd("unexpected", check.Status == CheckStatus.Ok ? "0" : "nonzero");
                        break;
                    case ClaudeDamnCheckIds.HelperService:
                        ev["alive"] = network.HelperAlive ? "true" : "false";
                        break;
                    case ClaudeDamnCheckIds.WfpPolicy:
                        ev["state"] = network.WfpPolicyState;
                        ev["strict"] = config.WfpStrictEnabled ? "true" : "false";
                        ev["allow_loopback"] = config.WfpAllowLoopback ? "true" : "false";
                        break;
                    case ClaudeDamnCheckIds.FirewallReadiness:
                        ev["api_ok"] = network.FirewallApiOk ? "true" : "false";
                        ev["active_rules"] = network.FirewallActiveRuleCount.ToString();
                        ev["policy_effective"] = network.FirewallPolicyEffective?.ToString() ?? "unknown";
                        break;
                    case ClaudeDamnCheckIds.TcpOnlyPolicy:
                        var byGateway = config.IndependentGatewayEnabled && !config.TcpOnlyEnabled;
                        ev["udp_source"] = byGateway ? "gateway-wfp" : "tcp-only";
                        ev["enabled"] = config.TcpOnlyEnabled.ToString();
                        ev["state"] = network.TcpOnlyState ?? "unknown";
                        ev["verification"] = "仅核验规则，未进行实际发包或抓包测试";
                        if (byGateway)
                        {
                            ev["wfp_state"] = network.WfpPolicyState;
                            if (check.Status != CheckStatus.Ok)
                                ev["next_step"] = "请确认独立网关和管理员助手在线，再复检 WFP 出站锁。";
                        }
                        else if (check.Status != CheckStatus.Ok)
                            ev["next_step"] = "请检查管理员助手和 Windows 防火墙的状态，再复检仅限 TCP 规则。";
                        break;
                    case ClaudeDamnCheckIds.ClashRules:
                        ev["mode"] = network.ClashMode;
                        ev["loaded"] = network.ClashRulesLoaded?.ToString().ToLowerInvariant() ?? "unknown";
                        ev["policy"] = WebRtcPolicies.Normalize(config.WebRtcPolicy);
                        break;
                    case ClaudeDamnCheckIds.ClientLanguage:
                        ev["language"] = network.ClientLanguage;
                        ev["expected"] = network.ExpectedLocale;
                        break;
                    case ClaudeDamnCheckIds.Asn:
                        ev["org"] = network.AsnOrg;
                        ev["type"] = network.AsnType;
                        break;
                    case ClaudeDamnCheckIds.ClaudeRouting:
                        ev["routes"] = (network.ClaudeEgress?.Routes.Count ?? 0).ToString();
                        ev["flows"] = (network.ClaudeEgress?.Flows.Count ?? 0).ToString();
                        ev["enforced"] = network.ClaudeEgress?.Enforced == true ? "true" : "false";
                        break;
                    case ClaudeDamnCheckIds.ClaudeDomains:
                        if (check.HttpsResults is { } results)
                        {
                            if (network.LiveRoutes is { Collected: true, HttpsRoutes: not null } &&
                                network.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.LiveRoutes)
                                    is { Succeeded: true, IsCached: false } sample)
                                ev["route_sample"] = sample.ObservedAt.ToLocalTime().ToString("HH:mm:ss");
                            ev["domains"] = string.Join(",", results.Select(result => result.Domain));
                            ev["statuses"] = string.Join(",", results.Select(result => $"{result.Domain}={result.Code}"));
                        }
                        break;
                    case ClaudeDamnCheckIds.IpRepScore:
                        ev["score"] = network.IpReputation?.Score?.ToString("0.#") ?? "";
                        ev["threshold"] = config.IpReputation?.Threshold.ToString("0.#") ?? "";
                        break;
                    case ClaudeDamnCheckIds.IpRepProxy:
                        ev["proxy"] = network.IpReputation?.IsProxy?.ToString().ToLowerInvariant() ?? "unknown";
                        ev["vpn"] = network.IpReputation?.IsVpn?.ToString().ToLowerInvariant() ?? "unknown";
                        ev["tor"] = network.IpReputation?.IsTor?.ToString().ToLowerInvariant() ?? "unknown";
                        break;
                    case ClaudeDamnCheckIds.IpRepHosting:
                        ev["hosting"] = network.IpReputation?.IsHosting?.ToString().ToLowerInvariant() ?? "unknown";
                        break;
                    case ClaudeDamnCheckIds.IpRepBlacklist:
                        ev["blacklist_count"] = network.IpReputation?.BlacklistCount?.ToString("0.#") ?? "unknown";
                        break;
                }
            }

            var observation = check.Id == ClaudeDamnCheckIds.ClaudeDomains && check.HttpsResults is null
                ? null : network.Observations?.GetValueOrDefault(check.Id);
            var observedAt = check.Status == CheckStatus.Skip ? null : observation?.ObservedAt;
            ev["collection_state"] = check.Status == CheckStatus.Skip ? ev.GetValueOrDefault("collection_state", "disabled")
                : observation is null ? "not-collected"
                : observation.Succeeded ? "collected" : "failed";
            ev["observed_at"] = observedAt?.ToString("O") ?? "";
            var cached = check.Status != CheckStatus.Skip && observation?.IsCached == true;
            ev["cached"] = cached ? "true" : "false";
            if (check.Status != CheckStatus.Skip && !string.IsNullOrWhiteSpace(observation?.Error)) ev["collection_error"] = observation.Error;
            enriched.Add(check with { Evidence = ev, ObservedAt = observedAt, IsCached = cached });
        }

        return enriched;
    }

    private static CheckResult Result(
        string id,
        string title,
        CheckStatus status,
        bool blocking,
        string detail)
    {
        return new CheckResult(
            id,
            title,
            status,
            blocking,
            detail,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }
}
