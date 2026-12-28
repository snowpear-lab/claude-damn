using ClaudeDamn.Core;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;

namespace ClaudeDamn.Helper;

// HTTP CONNECT and SOCKS5 ingress share one authorized listener and SOCKS5 upstream.
internal sealed class IndependentGateway : IDisposable
{
    private readonly TcpListener _listener;
    private readonly GatewayProfile _upstream;
    // The Cli kinds are the standalone CLI (T3 Code). They can be cut without touching Desktop.
    // Code is the Claude Code inside Desktop. It is told apart for the telemetry counts only and is cut together with Desktop.
    internal enum ClientKind { Denied, Claude, GitHttps, Cli, CliGitHttps, Code, Ssh, CliSsh }
    private readonly Func<IPEndPoint, ClientKind> _authorize;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(128);
    private readonly Queue<GatewayEvent> _events = new();
    // Several short connections can evict the failure between two UI polls.
    private GatewayEvent? _lastFailure;
    private readonly HashSet<int> _clientPorts = new();
    private readonly HashSet<int> _cliPorts = new();
    // Track pending and open tunnels by category. Only refused telemetry keeps its destination name.
    private readonly Dictionary<CancellationTokenSource, (TelemetryTarget Target, bool Cli, bool Code, TcpClient Upstream)> _telemetry = new();
    // Every pending and open tunnel. The host is only compared, never reported.
    private readonly Dictionary<CancellationTokenSource, (long Id, string Host, int Port, string Target, TcpClient Upstream)> _streams = new();
    private bool _checkHosts;
    // Asks the monitor for a probe now. Several failed connections share one.
    private readonly SemaphoreSlim _checkUpstream = new(0, 1);
    private readonly object _policyGate = new();
    private bool _blockTelemetry, _blockAnalytics;
    private long _telemetryBlocked, _analyticsBlocked, _deviceBlocked, _cliTelemetryBlocked, _codeTelemetryBlocked;
    // Subdomains are unbounded. Requests past the limit still count towards the totals.
    internal const int MaxTelemetryBlocks = 32;
    private readonly Dictionary<(string Host, int Port, bool Cli, bool Code), TelemetryBlock> _telemetryBlocks = new();

    private bool Denies(TelemetryTarget target) => target switch
    {
        TelemetryTarget.DesktopIngest or TelemetryTarget.DeviceBridge => _blockTelemetry,
        TelemetryTarget.Datadog or TelemetryTarget.Segment or TelemetryTarget.Statsig => _blockAnalytics,
        _ => false
    };
    private readonly HashSet<CancellationTokenSource> _revoked = new();

    // Called with _events held, so the session and its counts always agree.
    internal GatewayHealth HealthSnapshot()
    {
        var audit = Direct?.Audit.Snapshot(Direct.Listening);
        if (!_health.Ready) return _health with { Audit = audit, ToolBinding = _toolBinding };
        int Count(TelemetryTarget category) => _telemetry.Values.Count(t => t.Target == category);
        var ingest = Count(TelemetryTarget.DesktopIngest);
        var services = new AnalyticsCounts(Count(TelemetryTarget.Datadog), Count(TelemetryTarget.Segment), Count(TelemetryTarget.Statsig));
        return _health with
        {
            Dns = Dns?.Snapshot(),
            Audit = audit, ToolBinding = _toolBinding,
            Telemetry = new(_blockTelemetry, ingest + Count(TelemetryTarget.Sentry), ingest, services.Total, _telemetryBlocked)
            {
                BlockAnalytics = _blockAnalytics, Services = services, AnalyticsBlocked = _analyticsBlocked,
                CliActive = _telemetry.Values.Count(t => t.Cli), CliBlocked = _cliTelemetryBlocked,
                CodeActive = _telemetry.Values.Count(t => t.Code), CodeBlocked = _codeTelemetryBlocked,
                DeviceActive = Count(TelemetryTarget.DeviceBridge), DeviceBlocked = _deviceBlocked
            }
        };
    }
    // Each side is cut by itself. The other side's streams, the session and its health stay as they are.
    private CancellationTokenSource _desktopTraffic = new(), _cliTraffic = new();
    private bool _desktopBlocked, _cliBlocked;
    internal bool DesktopBlocked { get { lock (_events) return _desktopBlocked; } }
    internal bool CliBlocked { get { lock (_events) return _cliBlocked; } }
    private readonly Task _accept;
    private volatile string _toolBinding = "";
    private Guid _session = Guid.NewGuid();
    private readonly SemaphoreSlim _probing = new(1);
    private readonly Func<CancellationToken, Task<GatewayHealth>>? _testProbe;
    // Browsers have a check of their own. One refused website makes it look for the controller again, and that must not slow Claude.
    private readonly GatewayRouteCheck? _checkRoute, _checkBrowser;
    // Set when the upstream is not Clash. It then takes the place of both checks.
    private readonly LocalProxyGuard? _local;
    private readonly GatewayLine _line;
    private GatewayHealth _health;
    internal Func<ClaudeDamnConfig>? ReadExitPolicy { get; init; }
    // Without a port the entrance is left out.
    internal int BrowserPort
    {
        init => _browser = new(value, "浏览器", () => new(_upstream, _checkBrowser,
            host => BrowserScript.Classify(ReadExitPolicy!(), host), Permit, value));
    }
    internal int WindowPort { init => _window = new(value, "专用窗口", () => new(_upstream, _checkBrowser, ClaudeWindow.Classify, Permit, value)); }
    private readonly Entrance? _browser, _window;
    // Only report. Null in tests that do not need them.
    internal DnsWatcher? Dns { get; init; }
    internal DirectWatcher? Direct { get; init; }
    private CancellationTokenSource? _traffic;
    private bool _statusPending;
    private int _reconnects;
    private WfpNetworkPolicy? _permit;
    private bool _managesPermit;
    private readonly object _permitGate = new();
    private DateTimeOffset _lastPermitRefreshAt = DateTimeOffset.MinValue;
    private long _attempts, _connected, _errors, _upload, _download;
    private long? _latency;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool Online => !_stop.IsCancellationRequested && !_accept.IsCompleted;

    internal IndependentGateway(GatewayProfile upstream, Func<IPEndPoint, bool> authorize, int port,
        Func<CancellationToken, Task<GatewayHealth>>? testProbe = null, GatewayRouteCheck? checkRoute = null)
        : this(upstream, peer => authorize(peer) ? ClientKind.Claude : ClientKind.Denied, port, testProbe, checkRoute) { }

    internal IndependentGateway(GatewayProfile upstream, Func<IPEndPoint, ClientKind> authorize, int port,
        Func<CancellationToken, Task<GatewayHealth>>? testProbe = null, GatewayRouteCheck? checkRoute = null,
        LocalProxyGuard? local = null, GatewayLine? line = null)
    {
        _upstream = upstream;
        _authorize = authorize;
        _testProbe = testProbe;
        if (testProbe == null) ReadExitPolicy = new ClaudeDamnConfigStore().Load;
        _local = upstream.ExitOnly ? local ?? new(upstream.Port) : null;
        if (_local != null) checkRoute ??= _local.CheckAsync;
        _line = line ?? new();
        GatewayRouteCheck? Guard() => checkRoute ?? (testProbe == null ? ClashInspector.GatewayGuard(upstream, _line) : null);
        _checkRoute = Guard();
        _checkBrowser = Guard();
        _health = new(false, "正在验证上游出口", Session: _session);
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { _listener.Start(128); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        { throw new InvalidOperationException($"{NativeNetworkEvidence.DescribePortOwner(port)}，独立网关无法启动。请先退出该程序。", ex); }
        _accept = AcceptAsync(_stop.Token);
    }

    /// <param name="cli">Whether the program runs outside Desktop.</param>
    internal static ClientKind KindOf(string path, bool cli, ClaudeInstallation install) =>
        cli ? ClientKind.Cli : install.ExecutablePaths.Contains(path, StringComparer.OrdinalIgnoreCase) ? ClientKind.Claude : ClientKind.Code;

    // A WFP rule for a shared interpreter is not a proxy credential. Its caller still needs a live
    // same-user chain back to a protected Claude, and follows that side's block state.
    internal static ClientKind AuthorizeTool(ProcessInfo owner, IReadOnlyList<ProcessInfo> tree,
        ClaudeInstallation install, bool cli) =>
        install.GatewayToolPaths.Contains(owner.Path, StringComparer.OrdinalIgnoreCase) &&
        ClaudeGit.HasClaudeAncestor(owner, tree, [.. install.ExecutablePaths, .. install.GatewayCliPaths])
            ? cli ? ClientKind.Cli : ClientKind.Code
            : ClientKind.Denied;

    public static IndependentGateway Open()
    {
        var profile = ManagedGateway.ReadProfile();
        profile.ValidateIndependent();
        var install = ClaudeInstallDiscovery.Discover(true);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("无法验证当前用户");
        ClientKind Authorize(IPEndPoint peer)
        {
            // The independent gateway covers the Desktop binaries, the bundled
            // Claude Code binaries discovered under Claude-Data and, when the
            // user opted in, the standalone CLI. Read
            // the cached installation on each authorization so a newly
            // downloaded Code version is accepted after the WFP refresh.
            var current = ClaudeInstallDiscovery.Discover();
            var tree = new WindowsProcessInspector().FindGatewayProcessTree(current.GatewayCliPaths);
            var owner = new NativeNetworkEvidence().GatewayClient(tree, peer.Port, ClaudeDamnConfig.IndependentPort);
            if (owner == null || owner.UserSid != sid) return ClientKind.Denied;
            var cli = !WindowsProcessInspector.BelongsToDesktop(owner, tree);
            if (current.GatewayToolPaths.Contains(owner.Path, StringComparer.OrdinalIgnoreCase))
                return AuthorizeTool(owner, tree, current, cli);
            if (current.GatewayPaths.Contains(owner.Path, StringComparer.OrdinalIgnoreCase))
                return KindOf(owner.Path, cli, current);
            var roots = current.ExecutablePaths.Concat(current.GatewayCliPaths).ToArray();
            if (ClaudeSsh.IsTunnel(owner, tree, roots)) return cli ? ClientKind.CliSsh : ClientKind.Ssh;
            if (!ClaudeGit.IsHttpsChild(owner, tree, roots)) return ClientKind.Denied;
            return cli ? ClientKind.CliGitHttps : ClientKind.GitHttps;
        }
        // Programs outside the gateway look names up directly, which is normal for them.
        static bool? IsCli(int process)
        {
            var path = WindowsProcessInspector.PathOf(process);
            var current = ClaudeInstallDiscovery.Discover();
            if (current.GatewayToolPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) return null;
            return current.GatewayPaths.Contains(path, StringComparer.OrdinalIgnoreCase)
                ? current.GatewayCliPaths.Contains(path, StringComparer.OrdinalIgnoreCase) : null;
        }
        static bool? IsCliProgram(string device)
        {
            var current = ClaudeInstallDiscovery.Discover();
            return current.GatewayPaths.Any(path => DirectWatcher.MatchesVolume(device, path))
                ? current.GatewayCliPaths.Any(path => DirectWatcher.MatchesVolume(device, path)) : null;
        }
        var relay = new IndependentGateway(profile, Authorize, ClaudeDamnConfig.IndependentPort)
        {
            BrowserPort = ClaudeDamnConfig.BrowserPort, WindowPort = ClaudeDamnConfig.WindowPort,
            Dns = DnsWatcher.Start(IsCli, host => DnsWatch.IsClaude(new ClaudeDamnConfigStore().Load(), host)),
            Direct = DirectWatcher.Start(IsCliProgram, isShared: device => ClaudeInstallDiscovery.Discover()
                .GatewayToolPaths.Any(path => DirectWatcher.MatchesVolume(device, path)))
        };
        try
        {
            relay._permit = WfpNetworkPolicy.OpenGatewayPermit(install);
            relay._managesPermit = true;
            // Nothing is forwarded before the first probe, so a restart cannot reopen a side that was cut.
            var state = new ClaudeDamnStateStore().Load();
            relay.BlockDesktop(state.Blocked);
            relay.BlockCli(state.CliBlocked);
            relay.StartMonitoring(TimeSpan.FromSeconds(5));
            return relay;
        }
        catch { relay.Dispose(); throw; }
    }

    public bool Verified() => Verified(out _);

    public bool Verified(out bool t3OnlyBound)
    {
        // Report the exact set used in the successful WFP readback, not a second read of config.json.
        bool dedicated = false;
        string binding = "";
        var verified = VerifyBinding(ClaudeInstallDiscovery.DiscoverForGateway, install =>
        {
            dedicated = install.GatewayCliPaths is [var path] &&
                path.Equals(T3CodeLauncher.DedicatedExecutable, StringComparison.OrdinalIgnoreCase);
            binding = GatewayTools.Binding(install.GatewayToolPaths);
            return GatewayTools.FilesValid(install.GatewayToolPaths) && _permit?.GatewayVerified(install) == true;
        }, install => _managesPermit && TryRefreshPermit(install));
        t3OnlyBound = verified && dedicated;
        _toolBinding = verified ? binding : "";
        return verified;
    }

    internal bool VerifyBinding(Func<bool, ClaudeInstallation> discover, Func<ClaudeInstallation, bool> matches,
        Func<ClaudeInstallation, bool> refresh)
    {
        // Never hold the traffic/event lock during filesystem or WFP operations.
        // A second poll must not observe a half-installed permit.
        lock (_permitGate)
        {
            if (!Online) return false;
            try
            {
                try
                {
                    if (matches(discover(false))) return true;
                }
                catch (System.ComponentModel.Win32Exception) { /* Cached executable may have been removed. */ }
                var current = discover(true);
                if (matches(current)) return true;
                Guid session;
                lock (_events) session = _session;
                var paused = UpdateHealth(session, new GatewayHealth(false, "WFP 绑定已变化，暂停转发并复核",
                    CheckedAt: DateTimeOffset.UtcNow) { Rechecking = true });
                if (paused.Rechecking && refresh(current) && Online && matches(discover(true)))
                    return true; // Only WFP is verified. Traffic waits for a new route and exit.
            }
            catch (Exception) when (!_stop.IsCancellationRequested) { }
            if (!_stop.IsCancellationRequested)
            {
                Guid failed;
                lock (_events) failed = _session;
                UpdateHealth(failed, new(false, "独立网关的 WFP 绑定未通过复核，已暂停转发", CheckedAt: DateTimeOffset.UtcNow));
            }
            return false;
        }
    }

    private bool TryRefreshPermit(ClaudeInstallation install)
    {
        lock (_permitGate)
        {
            if (_stop.IsCancellationRequested || !GatewayTools.FilesValid(install.GatewayToolPaths)) return false;
            var now = DateTimeOffset.UtcNow;
            if (now - _lastPermitRefreshAt < TimeSpan.FromSeconds(30)) return false;
            _lastPermitRefreshAt = now;
            try
            {
                _permit?.Dispose();
                _permit = null;

                // Remove any old temporary permit and write a fresh persistent
                // double-stack block before installing the new permit. If the
                // permit cannot be recreated, traffic stays blocked fail-closed.
                using (var policy = new WfpNetworkPolicy())
                    policy.BlockAll(install.PackageFamilyName, install.GatewayPaths);

                if (_stop.IsCancellationRequested) return false;
                var current = ClaudeInstallDiscovery.Discover(forceRefresh: true);
                var permit = WfpNetworkPolicy.OpenGatewayPermit(current);
                if (!permit.GatewayVerified(current))
                {
                    permit.Dispose();
                    return false;
                }

                _permit = permit;
                return true;
            }
            catch
            {
                _permit?.Dispose();
                _permit = null;
                return false;
            }
        }
    }

    internal static async Task<GatewayDomainProbe> ProbeDomainAsync(HttpClient proxy, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{GatewayDomainProbe.Host}/");
            using var response = await proxy.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // Even a challenge response proves the named HTTPS endpoint answered.
            return new(DateTimeOffset.UtcNow, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return new(DateTimeOffset.UtcNow, null, "域名连接探测超时");
        }
        catch (GatewayRouteException) { throw; }
        catch (HttpRequestException ex)
        {
            return new(DateTimeOffset.UtcNow, null, ex.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "TLS 握手或证书校验失败",
                HttpRequestError.ProxyTunnelError => "SOCKS5 上游未能建立连接",
                _ => "未收到有效的 HTTPS 响应"
            });
        }
    }

    internal static TimeSpan DomainBudget(TimeSpan budget, TimeSpan elapsed)
    {
        // DNS is diagnostic. Reserve the controller's full deadline for the
        // final, mandatory route check even when the public exit probe was slow.
        var remaining = budget - elapsed - TimeSpan.FromSeconds(2);
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(4, remaining.TotalSeconds));
    }

    private async Task<GatewayHealth> CheckExitAsync(bool heartbeat, GatewayHealth current, long started,
        TimeSpan budget, CancellationToken token)
    {
        if (!Verified()) return new(false, "独立网关的 WFP 绑定未通过复核");
        lock (_events) if (current.Session != _session) return HealthSnapshot();
        using var proxy = _upstream.CreateProbeClient(_checkRoute);
        var (ip, country) = _local == null ? await ReadExitAsync(proxy, token)
            : await ReadExitAsync(proxy, GatewayDomainProbe.Host, token);
        // Unreadable rules may send Claude's domains to different exits.
        var other = _local != null && !(heartbeat && current.Ready)
            ? await ReadExitAsync(proxy, "api.anthropic.com", token) : (ip, country);
        var checkedAt = DateTimeOffset.UtcNow;
        var config = ReadExitPolicy!();
        var result = new GatewayHealth(true, "仅允许 Claude 访问本机专用 TCP 端口", ip, country, CheckedAt: checkedAt);
        if (!config.IndependentGatewayEnabled || !config.WfpStrictEnabled || config.WfpAllowLoopback ||
            config.ManagedGatewayEnabled || config.ClaudeRoutingEnabled || !Verified())
            return new(false, "独立网关配置或 WFP 绑定未通过复核");
        if (!result.MatchesPolicy(config)) return new(false, result.ExitPolicyError(config), ip, country);
        var second = result with { Ip = other.Item1, Country = other.Item2 };
        if (!second.MatchesPolicy(config)) return new(false, second.ExitPolicyError(config), second.Ip, second.Country);
        if (config.IsCheckDisabled(ClaudeDamnCheckIds.Dns)) return result;
        // Heartbeats must not cause repeated requests to Claude or refresh old evidence.
        if (heartbeat)
            return current.Ready && current.Ip == ip && current.Country == country
                ? result with { Domain = current.Domain } : result;
        var remaining = DomainBudget(budget, Stopwatch.GetElapsedTime(started));
        if (remaining == TimeSpan.Zero)
            return result with { Domain = new(DateTimeOffset.UtcNow, null, "出口复核耗时较长，未执行域名探测") };
        using var domainTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        domainTimeout.CancelAfter(remaining);
        var domain = await ProbeDomainAsync(proxy, domainTimeout.Token);
        return Verified() ? result with { Domain = domain } : new(false, "独立网关的 WFP 绑定未通过复核");
    }

    /// <summary>The rules may send the usual host elsewhere. Only the exit of Claude's own node counts.</summary>
    internal static async Task<(string Ip, string Country)> ReadExitAsync(HttpClient proxy, CancellationToken token)
    {
        try { return await ReadExitAsync(proxy, ClashInspector.ExitHost, token); }
        catch (GatewayRouteException ex) when (ex.Fault is RouteFault.OtherNode or RouteFault.Host)
        {
            return await ReadExitAsync(proxy, GatewayDomainProbe.Host, token);
        }
    }

    internal static async Task<(string Ip, string Country)> ReadExitAsync(HttpClient proxy, string host, CancellationToken token)
    {
        var trace = await proxy.GetStringAsync($"https://{host}/cdn-cgi/trace", token);
        string Value(string name) => trace.Split('\n').FirstOrDefault(s => s.StartsWith(name + "="))?.Split('=')[1].Trim() ?? "";
        return (Value("ip"), Value("loc"));
    }

    internal void StartMonitoring(TimeSpan interval)
    {
        _ = MonitorAsync(interval);
        if (_checkRoute != null || ReadExitPolicy != null) _ = WatchRouteAsync(_stop.Token);
    }

    private GatewayHealth ApplyExitPolicy(GatewayHealth health)
    {
        if (!health.Ready || ReadExitPolicy == null) return health;
        ClaudeDamnConfig config;
        lock (_policyGate)
        {
            config = ReadExitPolicy();
            lock (_events)
            {
                if (_blockTelemetry != config.BlockDesktopTelemetry || _blockAnalytics != config.BlockGatewayAnalytics)
                {
                    _blockTelemetry = config.BlockDesktopTelemetry;
                    _blockAnalytics = config.BlockGatewayAnalytics;
                    foreach (var (connection, entry) in _telemetry)
                    {
                        if (!Denies(entry.Target)) continue;
                        // Stop forwarding before publishing the new policy. The relay's async
                        // cleanup may run after the first probe or flow snapshot has returned.
                        _revoked.Add(connection);
                        _ = connection.CancelAsync();
                        entry.Upstream.Dispose();
                        _telemetry.Remove(connection);
                    }
                }
            }
        }
        if (!config.IndependentGatewayEnabled || !config.WfpStrictEnabled || config.WfpAllowLoopback ||
            config.ManagedGatewayEnabled || config.ClaudeRoutingEnabled)
            return new(false, "独立网关配置未通过复核，已暂停转发");
        if (_toolBinding != GatewayTools.Binding(config.GatewayToolPaths))
            return new(false, GatewayTools.NotBound);
        if (_upstream.ExitIssue(config) is { } issue) return new(false, issue);
        if (!health.MatchesPolicy(config))
            return new(false, health.ExitPolicyError(config), health.Ip, health.Country);
        if (config.ExitIpAllowlistEnabled && !health.IsFresh(DateTimeOffset.UtcNow))
            return new(false, "出口 IP 白名单核验已过期，已暂停转发");
        return health with { SupportsExitIpAllowlist = true };
    }

    // Revoke existing streams on policy edits even during probe backoff.
    internal bool RevalidateExit()
    {
        GatewayHealth current;
        lock (_events) current = _health;
        if (!current.Ready) return false;
        // Heartbeats keep the reading young, so the PC slept. The exit may have changed meanwhile:
        // nothing is forwarded before a new probe, but Claude may stay open for it.
        if (current.IsExpired(DateTimeOffset.UtcNow))
        {
            var paused = UpdateHealth(current.Session, new(false, "出口核验已过期（电脑可能刚从待机中恢复），已暂停转发并重新核验",
                CheckedAt: DateTimeOffset.UtcNow) { Rechecking = true, Recoverable = true });
            if (paused.Rechecking) _ = RecheckAsync();
            return false;
        }
        var verified = ApplyExitPolicy(current);
        if (verified.Ready) return true;
        UpdateHealth(current.Session, verified with { CheckedAt = DateTimeOffset.UtcNow });
        return false;
    }

    // Keep this independent of potentially slow HTTPS probes and reconnect backoff.
    private async Task WatchRouteAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token))
            {
                FollowEntrances();
                Guid session;
                bool forwarding;
                lock (_events)
                {
                    forwarding = _traffic != null;
                    // A refused exit ends as soon as another node is selected.
                    if (!forwarding && _health.Ip.Length == 0) continue;
                    session = _session;
                }
                // Private upstreams have no local Clash controller, but still enforce the exit policy.
                if (forwarding && !RevalidateExit() || _checkRoute == null) continue;
                try
                {
                    await _checkRoute(GatewayDomainProbe.Host, token);
                    foreach (var (host, port) in HostsToCheck(session))
                    {
                        try { await _checkRoute(host, token, port); }
                        catch (GatewayRouteException ex) when (ex.Fault == RouteFault.Host) { EndStreams(session, host, port, ex); }
                        // Its open streams still use the node they were checked with. New ones are refused.
                        catch (GatewayRouteException ex) when (ex.Fault == RouteFault.OtherNode) { }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    if (forwarding || ex is GatewayRouteException { Fault: RouteFault.Moved }) BlockRoute(session, ex);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // The rules changed for one host, so they may have changed for the others in use as well.
    private (string Host, int Port)[] HostsToCheck(Guid session)
    {
        lock (_events)
        {
            if (!_checkHosts || _session != session) return [];
            _checkHosts = false;
            return _streams.Values.Select(stream => (stream.Host.ToLowerInvariant(), stream.Port)).Distinct().ToArray();
        }
    }

    /// <summary>Ends the streams to one port of a host. The others keep theirs: each passed a route check of its own.</summary>
    private void EndStreams(Guid session, string host, int port, GatewayRouteException error)
    {
        lock (_events)
        {
            if (_session != session) return;
            foreach (var (connection, stream) in _streams)
            {
                if (stream.Port != port || !stream.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || !_revoked.Add(connection)) continue;
                _ = connection.CancelAsync();
                stream.Upstream.Dispose();
                Record(new(DateTimeOffset.UtcNow, stream.Id, "策略拒绝", stream.Target, null,
                    error.Message.Replace("已拒绝该连接", "已断开该连接")));
            }
        }
    }

    // Claude's web pages use the same account as Claude Desktop, so they are cut together with it.
    private BrowserPermit? Permit(BrowserHost host)
    {
        if (!RevalidateExit()) return null;
        lock (_events)
            return _traffic is not { } session || host == BrowserHost.Claude && _desktopBlocked ? null
                : new(session.Token, host == BrowserHost.Claude ? _desktopTraffic.Token : default);
    }

    // Also while forwarding is paused. The ordinary browsers' entrance follows its setting.
    internal void FollowEntrances()
    {
        _browser?.Follow(ReadExitPolicy?.Invoke().GatewayBrowserEnabled == true);
        _window?.Follow(true);
    }

    internal int? BrowserListenPort => _browser?.ListenPort;
    internal int? WindowListenPort => _window?.ListenPort;

    /// <summary>One browser entrance. Its port being taken must not stop the gateway.</summary>
    private sealed class Entrance(int port, string name, Func<BrowserGateway> open) : IDisposable
    {
        private readonly object _gate = new();
        private BrowserGateway? _current;
        private string _error = "";
        private bool _closed;

        public int? ListenPort { get { lock (_gate) return _current?.Port; } }

        public BrowserFlow Snapshot()
        {
            lock (_gate) return _current?.Snapshot() ?? new(false, 0, 0, 0, _error);
        }

        public void Follow(bool enabled)
        {
            lock (_gate)
            {
                if (enabled && _current?.Online == true) return;
                _current?.Dispose();
                _current = null;
                _error = "";
                if (!enabled || _closed) return;
                try { _current = open(); }
                catch (SocketException) { _error = $"{NativeNetworkEvidence.DescribePortOwner(port)}，{name}入口未打开。请先退出该程序。"; }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _current?.Dispose();
            }
        }
    }

    private void BlockRoute(Guid session, Exception error, GatewayEvent? failure = null)
    {
        var detail = error is GatewayRouteException ? error.Message
            : _local == null ? "无法确认 Clash 代理路径，已暂停转发" : "无法确认本机代理程序，已暂停转发";
        // Neither proves the route unsafe. Forwarding stops, but Claude may stay open for a new check.
        var recheck = error is GatewayRouteException { Fault: RouteFault.Moved or RouteFault.Unreadable };
        var paused = UpdateHealth(session, new(false, detail, CheckedAt: DateTimeOffset.UtcNow) { Rechecking = recheck, Recoverable = recheck }, failure);
        if (recheck && paused.Rechecking) _ = RecheckAsync();
    }

    // Read the exit again at once instead of at the next heartbeat.
    private async Task RecheckAsync()
    {
        try { await ProbeAsync(recheckOnly: true); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task MonitorAsync(TimeSpan interval)
    {
        var token = _stop.Token;
        var failures = 0;
        try
        {
            while (true)
            {
                // A manual check can restore the relay during backoff. Resume the normal
                // heartbeat on the next tick without issuing extra probes while offline.
                // The first failures keep the normal pace: the app closes Claude after 20 seconds without an exit.
                for (var ticks = 1 << Math.Clamp(failures - 3, 0, 3); ticks > 0; ticks--)
                {
                    await _checkUpstream.WaitAsync(interval, token);
                    // A new bundled Code needs its WFP block even while the upstream is
                    // offline, when probes back off or stop before the binding check.
                    if (_managesPermit) Verified();
                    lock (_events) { if (_health.Ready || _health.Rechecking) break; }
                }
                var health = await ProbeAsync(heartbeat: true);
                failures = health.Ready ? 0 : failures + 1;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task<GatewayHealth> ProbeAsync(bool heartbeat = false, bool recheckOnly = false)
    {
        var token = _stop.Token;
        await _probing.WaitAsync(token);
        try
        {
            var started = Stopwatch.GetTimestamp();
            if (recheckOnly)
            {
                // A monitor that joined our recovery must not start another
                // request after either success or failure.
                lock (_events) if (!_health.Rechecking) return HealthSnapshot();
                return await ProbeOnceAsync(heartbeat: true, started, retry: true, token);
            }
            var health = await ProbeOnceAsync(heartbeat, started, retry: false, token);
            // The first failure already invalidated the session and closed its
            // streams. A new probe must pass every guard before reopening it.
            if (!health.Ready && health.Rechecking)
                health = await ProbeOnceAsync(heartbeat, started, retry: true, token);
            return health;
        }
        finally { _probing.Release(); }
    }

    private enum ProbeStage { Route, Handshake, Exit }

    private async Task<GatewayHealth> ProbeOnceAsync(bool heartbeat, long cycleStarted, bool retry,
        CancellationToken token)
    {
        GatewayHealth result;
        GatewayHealth current;
        lock (_events)
        {
            // Check on every attempt, including retries of a probe that started
            // before the status request invalidated its session.
            if (_statusPending) return HealthSnapshot();
            current = _health;
        }
        var started = Stopwatch.GetTimestamp();
        var budget = TimeSpan.FromSeconds(retry ? 5 : 7);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(budget);
        var stage = ProbeStage.Route;
        try
        {
            // While forwarding, a new listener must first pause it.
            if (!current.Ready)
            {
                _local?.Trust();
                _line.Forget();
            }
            if (_checkRoute != null) await _checkRoute(GatewayDomainProbe.Host, timeout.Token);
            // A provider can change the exit of the same node, and only this request shows it.
            var now = DateTimeOffset.UtcNow;
            if (heartbeat && current is { Ready: true, CheckedAt: { } at } &&
                now >= at && now - at < TimeSpan.FromSeconds(10))
            {
                stage = ProbeStage.Handshake;
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await _upstream.CheckUpstreamAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (_testProbe != null || Verified())
                {
                    lock (_events) return HealthSnapshot();
                }
                result = new(false, "独立网关的 WFP 绑定未通过复核");
            }
            else
            {
                stage = ProbeStage.Exit;
                result = _testProbe != null ? await _testProbe(timeout.Token)
                    : await CheckExitAsync(heartbeat, current, started, budget, timeout.Token);
            }
            timeout.Token.ThrowIfCancellationRequested();
            stage = ProbeStage.Route;
            if (result.Ready && _checkRoute != null)
                await _checkRoute(GatewayDomainProbe.Host, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (GatewayRouteException ex) when (ex.Fault is RouteFault.Moved or RouteFault.Unreadable)
        {
            // Also when it changes again during the check. A Clash that stays away is asked once per heartbeat.
            result = new(false, ex.Message)
                { Rechecking = !retry && (current.Ready || ex.Fault == RouteFault.Moved), Recoverable = true };
        }
        catch (Exception ex) when (ex is GatewayRouteException or GatewayHandshakeException)
        {
            result = new(false, ex.Message);
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            // A failed TLS handshake never contributes exit evidence. Retry only
            // the exit request with a new client and normal certificate validation.
            var transient = stage == ProbeStage.Exit && ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                || IsNetworkFault(ex)
                || ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded }
                or HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };
            var recheck = !retry && current.Ready && transient && stage is ProbeStage.Exit or ProbeStage.Handshake;
            var reason = ex switch
            {
                OperationCanceledException => "超时",
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "的 TLS 握手或证书校验失败",
                HttpRequestException { StatusCode: { } code } => $"收到 HTTP {(int)code}",
                _ => "失败"
            };
            var label = stage switch { ProbeStage.Exit => "出口 IP 探测", ProbeStage.Handshake => "SOCKS5 上游握手", _ => _local == null ? "Clash 路径核验" : "本机代理核验" };
            result = new(false, $"{label}{reason}，已暂停转发" + (recheck ? "并重新核验" : ""))
                { Rechecking = recheck, Recoverable = transient };
        }
        // Policy may have changed while the domain or route probe was in flight.
        result = ApplyExitPolicy(result);
        return UpdateHealth(current.Session, result with
        {
            CheckedAt = result.CheckedAt ?? DateTimeOffset.UtcNow,
            ProbeMs = (long)Stopwatch.GetElapsedTime(cycleStarted).TotalMilliseconds
        });
    }

    // A slow status read must not let a heartbeat or an old in-flight probe
    // reopen the relay before firewall and WFP have both been read back.
    internal Guid PauseForStatus()
    {
        return UpdateHealth(null, new GatewayHealth(false, "助手通信中断，已暂停转发并复核防护",
            CheckedAt: DateTimeOffset.UtcNow) { Rechecking = true }).Session;
    }

    internal Guid? PendingStatus
    {
        get { lock (_events) return _statusPending ? _session : null; }
    }

    internal bool ConfirmStatus(Guid session)
    {
        lock (_events)
        {
            if (!_statusPending || _session != session || !Online) return false;
            _statusPending = false;
            // Still paused. Only a new route and HTTPS exit probe can issue a permit.
            _health = _health with { Rechecking = true, CheckedAt = DateTimeOffset.UtcNow, Detail = "防护已核验，等待出口复核" };
            return true;
        }
    }

    private GatewayHealth UpdateHealth(Guid? expectedSession, GatewayHealth result, GatewayEvent? failure = null)
    {
        CancellationTokenSource? previous = null;
        lock (_events)
        {
            _stop.Token.ThrowIfCancellationRequested();
            // A live connection may have detected a newer outage while an HTTPS probe was in flight.
            if (expectedSession == null) _statusPending = true;
            else if (_session != expectedSession || _statusPending) return HealthSnapshot();
            if (failure != null) Record(failure);
            if (!result.Ready && (_traffic != null || result.Rechecking))
            {
                previous = _traffic;
                _traffic = null;
                _clientPorts.Clear();
                _cliPorts.Clear();
                _telemetry.Clear();
                _streams.Clear();
                _checkHosts = false;
                _revoked.Clear();
                _telemetryBlocked = _analyticsBlocked = _deviceBlocked = _cliTelemetryBlocked = _codeTelemetryBlocked = 0;
                _telemetryBlocks.Clear();
                _session = Guid.NewGuid();
            }
            if (result.Ready && _traffic == null)
            {
                if (_health.CheckedAt != null)
                {
                    _reconnects++;
                    _events.Clear();
                    _lastFailure = null;
                    _latency = null;
                }
                _traffic = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            }
            Direct?.Audit.Exit(result);
            _health = result with { Session = _session, Audit = null };
            result = HealthSnapshot();
        }
        previous?.Cancel();
        previous?.Dispose();
        return result;
    }

    /// <summary>Ends every stream of Claude Desktop and of Claude's web pages, and refuses new ones until it is called again with false.</summary>
    internal void BlockDesktop(bool blocked) => Block(ref _desktopBlocked, ref _desktopTraffic, blocked);

    /// <summary>The same for the CLI.</summary>
    internal void BlockCli(bool blocked) => Block(ref _cliBlocked, ref _cliTraffic, blocked);

    private void Block(ref bool state, ref CancellationTokenSource traffic, bool blocked)
    {
        CancellationTokenSource? previous = null;
        lock (_events)
        {
            if (state == blocked) return;
            state = blocked;
            if (blocked)
            {
                previous = traffic;
                traffic = new();
            }
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    public GatewayFlow Snapshot()
    {
        lock (_events)
            return new(_session, DateTimeOffset.UtcNow, _attempts, _clientPorts.Count, _connected, _errors,
                Interlocked.Read(ref _upload), Interlocked.Read(ref _download), _latency, _events.Reverse().ToArray(),
                $"{_upstream.Server}:{_upstream.Port}", HealthSnapshot(), _reconnects, _clientPorts.ToArray(), _lastFailure,
                _cliPorts.ToArray(), _cliBlocked)
            {
                ExitOnly = _upstream.ExitOnly, DesktopBlocked = _desktopBlocked,
                TelemetryBlocks = _telemetryBlocks.Values.OrderByDescending(b => b.Last).ToArray(),
                Browser = _browser?.Snapshot(), Window = _window?.Snapshot(), Direct = Direct?.Snapshot()
            };
    }

    // Call with _events held, together with the totals.
    private void RecordTelemetryBlock(TelemetryTarget service, string host, int port, bool cli, bool code)
    {
        var now = DateTimeOffset.UtcNow;
        var key = (host.Trim().TrimEnd('.').ToLowerInvariant(), port, cli, code);
        if (_telemetryBlocks.TryGetValue(key, out var known))
            _telemetryBlocks[key] = known with { Count = known.Count + 1, Last = now };
        else if (_telemetryBlocks.Count < MaxTelemetryBlocks)
            _telemetryBlocks[key] = new(service, key.Item1, port, cli, 1, now, now) { Code = code };
    }

    // Call under the same lock as the health or active-port change. A snapshot must
    // never describe a gateway outage as an isolated failure on a healthy relay.
    private void Record(GatewayEvent item)
    {
        if (item.IsFailure())
        {
            _errors++;
            _lastFailure = item;
        }
        if (_events.Count == 8) _events.Dequeue();
        _events.Enqueue(item);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(token);
                var client = await _listener.AcceptTcpClientAsync(token);
                var acceptedAt = Stopwatch.GetTimestamp();
                CancellationToken permit;
                lock (_events)
                {
                    if (_traffic == null)
                    {
                        client.Dispose();
                        _slots.Release();
                        continue;
                    }
                    permit = _traffic.Token;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    try
                    {
                        var kind = _authorize((IPEndPoint)client.Client.RemoteEndPoint!);
                        if (kind != ClientKind.Denied && RevalidateExit())
                            await RelayAsync(client, permit, kind, acceptedAt);
                    }
                    catch (Exception) { /* Reject clients whose ownership could not be established. */ }
                    finally { _slots.Release(); }
                });
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { if (!token.IsCancellationRequested) Dispose(); }
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken token)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    internal static async Task<byte[]> AddressAsync(Stream stream, byte type, CancellationToken token)
    {
        if (type == 3)
        {
            var length = (await ReadAsync(stream, 1, token))[0];
            if (length == 0) throw new InvalidDataException();
            return [length, .. await ReadAsync(stream, length + 2, token)];
        }
        return await ReadAsync(stream, type switch { 1 => 6, 4 => 18, _ => throw new InvalidDataException() }, token);
    }

    // Retain any coalesced TLS bytes for the ordinary, route-checked upload path.
    private static async Task<(byte[] Head, byte[] Address, ReadOnlyMemory<byte> Pending)> ReadHttpConnectAsync(
        Stream front, CancellationToken token)
    {
        var header = new byte[8192];
        header[0] = (byte)'C';
        header[1] = (byte)'O';
        var used = 2;
        while (used < header.Length)
        {
            var scanFrom = Math.Max(0, used - 3);
            var read = await front.ReadAsync(header.AsMemory(used), token);
            if (read == 0) throw new EndOfStreamException();
            used += read;
            var delimiter = header.AsSpan(scanFrom, used - scanFrom).IndexOf("\r\n\r\n"u8);
            if (delimiter < 0) continue;
            var end = scanFrom + delimiter + 4;
            var line = System.Text.Encoding.ASCII.GetString(header, 0, Array.IndexOf(header, (byte)'\r'));
            if (line.Split(' ') is not ["CONNECT", var authority, "HTTP/1.0" or "HTTP/1.1"])
                throw new InvalidDataException();
            var colon = authority.LastIndexOf(':');
            if (colon < 1 || !ushort.TryParse(authority.AsSpan(colon + 1), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0)
                throw new InvalidDataException();
            var host = authority[..colon];
            byte type;
            byte[] bytes;
            if (IPAddress.TryParse(host, out var ip))
            {
                var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
                if (v6 && (!host.StartsWith('[') || !host.EndsWith(']') || host.Contains('%')) ||
                    !v6 && host != ip.ToString()) throw new InvalidDataException();
                type = v6 ? (byte)4 : (byte)1;
                bytes = ip.GetAddressBytes();
            }
            else
            {
                if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns ||
                    host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
                    throw new InvalidDataException();
                type = 3;
                bytes = [(byte)host.Length, .. System.Text.Encoding.ASCII.GetBytes(host)];
            }
            return ([5, 1, 0, type], [.. bytes, (byte)(port >> 8), (byte)port],
                end == used ? ReadOnlyMemory<byte>.Empty : header.AsMemory(end, used - end));
        }
        throw new InvalidDataException();
    }

    // Never put raw exception text, addresses or hostnames in the event stream.
    internal static string ConnectFailure(byte reply) => reply switch
    {
        1 => "SOCKS5 上游返回一般错误",
        2 => "上游规则不允许连接该目标",
        3 => "上游无法到达目标网络",
        4 => "上游无法到达目标主机",
        5 => "上游报告目标拒绝连接",
        6 => "上游报告连接 TTL 已过期",
        7 => "上游不支持此 SOCKS5 命令",
        8 => "上游不支持此地址类型",
        _ => $"SOCKS5 上游返回错误码 {reply}"
    };

    private sealed class TransferException(string reason) : IOException(reason);

    // The upstream could not be reached. A malformed or refused SOCKS5 reply is not a network fault.
    internal static bool IsNetworkFault(Exception error) =>
        error is SocketException or OperationCanceledException or EndOfStreamException ||
        error.InnerException is SocketException;

    internal static string ConnectionError(Exception error, string side)
    {
        var socket = error as SocketException ?? error.InnerException as SocketException;
        return socket?.SocketErrorCode switch
        {
            SocketError.ConnectionReset => $"{side}连接被重置",
            SocketError.ConnectionAborted => $"{side}连接被中止",
            SocketError.ConnectionRefused => $"{side}拒绝连接",
            SocketError.TimedOut => $"{side}连接超时",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable => $"{side}网络不可达",
            SocketError.Shutdown or SocketError.NotConnected => $"{side}连接已关闭",
            _ when error is OperationCanceledException => $"{side}协商超时",
            _ when error is EndOfStreamException => $"{side}提前关闭连接",
            _ when error is GatewayHandshakeException => error.Message,
            _ when error is InvalidDataException => $"{side}的 SOCKS5 报文无效",
            _ when socket != null => $"{side}网络错误（{socket.ErrorCode}）",
            _ => $"{side}通信失败，未取得具体原因"
        };
    }

    private async Task RelayAsync(TcpClient local, CancellationToken shutdown, ClientKind kind, long started)
    {
        long id;
        var sourcePort = ((IPEndPoint)local.Client.RemoteEndPoint!).Port;
        Guid session;
        var cli = kind is ClientKind.Cli or ClientKind.CliGitHttps or ClientKind.CliSsh;
        var code = kind is ClientKind.Code;
        var git = kind is ClientKind.GitHttps or ClientKind.CliGitHttps;
        var ssh = kind is ClientKind.Ssh or ClientKind.CliSsh;
        CancellationToken cut;
        lock (_events)
        {
            if (_traffic?.Token != shutdown || (cli ? _cliBlocked : _desktopBlocked)) return;
            cut = (cli ? _cliTraffic : _desktopTraffic).Token;
            session = _session;
            id = ++_attempts;
        }
        var target = "TCP";
        var host = "";
        var port = 0;
        GatewayEvent Event(string phase, long? ms = null, string reason = "") =>
            new(DateTimeOffset.UtcNow, id, phase, target, ms, reason);
        GatewayEvent? completed = null;
        var stage = "协商失败";
        var reason = "";
        var side = "Claude 端";
        var established = false;
        var negotiatingUpstream = false;
        var denied = false;
        using var remote = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown, cut);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        bool Revoked() { lock (_events) return _revoked.Contains(deadline); }
        try
        {
            local.NoDelay = true;
            var front = local.GetStream();
            var hello = await ReadAsync(front, 2, token);
            var http = hello[0] == 'C' && hello[1] == 'O';
            if (git && !http)
            {
                stage = "策略拒绝";
                reason = "Git 仅允许 HTTPS 隧道";
                throw new InvalidDataException();
            }
            byte[] head, address;
            ReadOnlyMemory<byte> pending = default;
            if (http)
            {
                try { (head, address, pending) = await ReadHttpConnectAsync(front, token); }
                catch (InvalidDataException)
                {
                    reason = "HTTP CONNECT 请求无效";
                    await front.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray(), token);
                    throw;
                }
            }
            else
            {
                if (hello[0] != 5 || !(await ReadAsync(front, hello[1], token)).Contains((byte)0))
                    throw new InvalidDataException();
                await front.WriteAsync(new byte[] { 5, 0 }, token);
                head = await ReadAsync(front, 4, token);
                address = head is [5, 1, 0, _] && (head[3] != 4 || _upstream.ForwardIpv6)
                    ? await AddressAsync(front, head[3], token) : [];
            }
            if (git && (address[^2] != 1 || address[^1] != 187))
            {
                stage = "策略拒绝";
                reason = "Git 仅允许 TCP 443";
                await front.WriteAsync("HTTP/1.1 403 Forbidden\r\n\r\n"u8.ToArray(), token);
                throw new InvalidDataException();
            }
            if (address.Length == 0 || (head[3] == 4 && !_upstream.ForwardIpv6))
            {
                stage = "策略拒绝";
                reason = head is [5, 1, 0, 4] ? "未启用显式 IPv6 目标转发" : "网关仅支持 SOCKS5 TCP CONNECT";
                await front.WriteAsync(http ? "HTTP/1.1 403 Forbidden\r\n\r\n"u8.ToArray()
                    : new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
                throw new InvalidDataException();
            }
            port = address[^2] * 256 + address[^1];
            target = (git ? "Git · " : ssh ? "SSH · " : "") + (head[3] switch { 3 => "域名", 1 => "IPv4", _ => "IPv6" }) + " · TCP " + port;
            host = head[3] == 3
                ? System.Text.Encoding.ASCII.GetString(address, 1, address[0])
                : new IPAddress(address.AsSpan(0, address.Length - 2)).ToString();
            var category = head[3] == 3 ? LiveRouteAudit.ClassifyTarget(host) : TelemetryTarget.Other;
            // The client may have opened its socket before the user changed the setting.
            if (category is not (TelemetryTarget.Other or TelemetryTarget.Sentry) && !RevalidateExit()) return;
            lock (_events)
            {
                if (_session != session) return;
                denied = Denies(category);
                if (denied)
                {
                    _telemetryBlocked++;
                    if (cli) _cliTelemetryBlocked++;
                    if (code) _codeTelemetryBlocked++;
                    if (category == TelemetryTarget.DeviceBridge) _deviceBlocked++;
                    else if (category != TelemetryTarget.DesktopIngest) _analyticsBlocked++;
                    RecordTelemetryBlock(category, host, port, cli, code);
                    target = (cli ? "CLI · " : code ? "Desktop/Claude Code · " : "Desktop · ") + category switch
                    {
                        TelemetryTarget.DesktopIngest => "Sentry", TelemetryTarget.DeviceBridge => "设备连接", _ => category.ToString()
                    };
                    Record(Event("遥测已拦截"));
                }
                else
                {
                    if (category != TelemetryTarget.Other) _telemetry.Add(deadline, (category, cli, code, remote));
                    _streams.Add(deadline, (id, host, port, target, remote));
                    Record(Event("连接上游"));
                }
            }
            if (denied)
            {
                // Expected policy decisions must never count as upstream failures.
                await front.WriteAsync(http ? "HTTP/1.1 403 Forbidden\r\n\r\n"u8.ToArray()
                    : new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
                return;
            }
            stage = "上游失败";
            side = "上游端";
            negotiatingUpstream = true;
            await _upstream.ConnectAsync(remote, token);
            // From here on a failure concerns this target only.
            negotiatingUpstream = false;
            var back = remote.GetStream();
            if (_checkRoute != null) await _checkRoute(host, token, port);
            await back.WriteAsync((byte[])[.. head, .. address], token);
            var reply = await ReadAsync(back, 4, token);
            if (reply is not [5, _, 0, _]) throw new InvalidDataException();
            if (reply[1] != 0) reason = ConnectFailure(reply[1]);
            var bound = await AddressAsync(back, reply[3], token);
            side = "Claude 端";
            if (reply[1] == 0) stage = "协商失败";
            if (http)
                await front.WriteAsync(reply[1] == 0 ? "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray()
                    : "HTTP/1.1 502 Bad Gateway\r\n\r\n"u8.ToArray(), token);
            else
            {
                await front.WriteAsync((byte[])[.. reply, .. bound], token);
            }
            if (reply[1] != 0) throw new IOException();
            var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (_events)
            {
                if (_session != session || _revoked.Contains(deadline) ||
                    (cli ? _cliTraffic : _desktopTraffic).Token != cut) return;
                _connected++;
                _latency = ms;
                _clientPorts.Add(sourcePort);
                if (cli) _cliPorts.Add(sourcePort);
                Record(Event("已连接", ms));
            }
            established = true;
            stage = "传输中断";
            side = "上游端";
            deadline.CancelAfter(Timeout.Infinite);
            var send = PumpAsync(front, back, true, token, host, port, pending);
            var receive = PumpAsync(back, front, false, token);
            var finished = await Task.WhenAny(send, receive);
            if (finished == send && send.IsCompletedSuccessfully)
            {
                remote.Client.Shutdown(SocketShutdown.Send);
                await receive;
            }
            else
            {
                await deadline.CancelAsync();
                try { await Task.WhenAll(send, receive); } catch (OperationCanceledException) { }
                await finished;
            }
            completed = Event("已结束");
        }
        // A cut stream says nothing about the upstream, so it must not pause the other side.
        catch (GatewayRouteException ex)
        {
            if (shutdown.IsCancellationRequested || cut.IsCancellationRequested || Revoked()) return;
            if (ex.Fault is not (RouteFault.OtherNode or RouteFault.Host))
            {
                BlockRoute(session, ex, Event("上游策略阻断", reason: ex.Message));
                return;
            }
            completed = Event("策略拒绝", reason: ex.Message);
            if (ex.Fault == RouteFault.OtherNode) return;
            lock (_events)
            {
                if (_session != session) return;
                _streams.Remove(deadline);
                _checkHosts = true;
            }
            EndStreams(session, host, port, ex);
        }
        catch (Exception error)
        {
            if (!denied && !shutdown.IsCancellationRequested && !cut.IsCancellationRequested && !Revoked())
            {
                if (reason.Length == 0)
                    reason = error is TransferException transfer ? transfer.Message : ConnectionError(error, side);
                completed = Event(stage, reason: reason);
            }
        }
        finally
        {
            lock (_events)
            {
                if (_session == session)
                {
                    _telemetry.Remove(deadline);
                    _streams.Remove(deadline);
                    _revoked.Remove(deadline);
                    if (established)
                    {
                        _clientPorts.Remove(sourcePort);
                        _cliPorts.Remove(sourcePort);
                    }
                    if (completed != null) Record(completed);
                    // One failed dial has sent nothing. The probe decides whether the upstream is gone for all.
                    if (completed != null && negotiatingUpstream && _checkUpstream.CurrentCount == 0) _checkUpstream.Release();
                }
            }
        }
    }

    private async Task PumpAsync(Stream source, Stream destination, bool upload, CancellationToken token,
        string? firstHost = null, int port = 443, ReadOnlyMemory<byte> pending = default)
    {
        var buffer = new byte[16384];
        while (true)
        {
            ReadOnlyMemory<byte> data = pending;
            pending = default;
            try
            {
                if (data.IsEmpty) data = buffer.AsMemory(0, await source.ReadAsync(buffer, token));
            }
            catch (Exception error) when (error is IOException or SocketException)
            {
                throw new TransferException(ConnectionError(error, upload ? "Claude 端" : "上游端"));
            }
            if (data.IsEmpty) return;
            // Mihomo can defer route selection until the first bytes arrive.
            if (firstHost != null && _checkRoute != null)
            {
                await _checkRoute(firstHost, token, port);
                firstHost = null;
            }
            try { await destination.WriteAsync(data, token); }
            catch (Exception error) when (error is IOException or SocketException)
            {
                throw new TransferException(ConnectionError(error, upload ? "上游端" : "Claude 端"));
            }
            if (upload) Interlocked.Add(ref _upload, data.Length);
            else Interlocked.Add(ref _download, data.Length);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_permitGate)
        {
            _permit?.Dispose();
            _permit = null;
        }
        _browser?.Dispose();
        _window?.Dispose();
        Dns?.Dispose();
        Direct?.Dispose();
        _listener.Stop();
    }
}
