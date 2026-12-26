using ClaudeDamn.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ClaudeDamn.App.Runtime;

/// <summary>The privileged helper as the coordinator sees it.</summary>
internal interface IHelperChannel
{
    Task<HelperCallResult> SendAsync(
        string command,
        ClaudeDamnReport? report,
        string? timezoneId = null,
        string? adapterGuid = null,
        bool allowLoopback = false,
        IReadOnlyList<string>? adapterNames = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default);

    Task<HelperCallResult> EnsureStartedAsync();
}

/// <summary>Runs environment checks.</summary>
internal interface ICheckRunner : IDisposable
{
    Task<ClaudeDamnReport> RunAsync(ClaudeDamnConfig config, bool full, CancellationToken cancellationToken);

    Task<ClaudeDamnReport> RunSingleCheckAsync(ClaudeDamnReport previous, string checkId, ClaudeDamnConfig config, CancellationToken cancellationToken);

    Task<RegionAdaptProbeResult> ProbeRegionForAdaptAsync(ClaudeDamnConfig config, CancellationToken cancellationToken);
}

/// <summary>Callback the check runner uses to read helper status (WFP, firewall, TCP-only).</summary>
internal delegate Task<HelperStatusSnapshot?> HelperStatusQuery(string adapterGuid, bool allowLoopback, CancellationToken cancellationToken);

/// <summary>Everything the coordinator talks to outside the process. Production values by default; tests swap them.</summary>
internal sealed class CoordinatorServices
{
    public required IHelperChannel Helper { get; init; }

    public required Func<HelperStatusQuery, ICheckRunner> CreateCheckRunner { get; init; }

    public IGatewaySetup Gateway { get; init; } = new GatewaySetup();

    public ClaudeDamnConfigStore ConfigStore { get; init; } = new();

    public ClaudeDamnStateStore StateStore { get; init; } = new();

    public ClaudeDamnLogger Logger { get; init; } = new();

    /// <summary>Account slots; switching stops and starts the real Claude unless replaced.</summary>
    public AccountSlotManager Accounts { get; init; } = new();

    /// <summary>Lists the running Claude process tree (used while the network changes).</summary>
    public Func<IReadOnlyList<ProcessInfo>> FindClaudeProcesses { get; init; } = () => new WindowsProcessInspector().FindClaudeProcessTree();

    /// <summary>Standalone Claude Code installations of the current user.</summary>
    public Func<IReadOnlyList<string>> FindClaudeCli { get; init; } = ClaudeCliLauncher.InstalledPaths;

    public Func<IReadOnlyList<ProcessInfo>> FindCliProcesses { get; init; } = () => new WindowsProcessInspector().FindCliProcessTree();
    /// <summary>Ends every Claude process and returns how many are left. Required, so that no test ends the real ones.</summary>
    public required Func<Task<int>> StopAllClaude { get; init; }
    public Func<ProcessInfo, bool> TerminateOwned { get; init; } = WindowsProcessInspector.TryTerminateOwned;
    public Func<string?> FindT3Code { get; init; } = T3CodeLauncher.FindExecutable;
    public Func<bool, bool, IReadOnlyList<string>> MissingT3Proxies { get; init; } = T3CodeLauncher.CheckProviders;
    public Func<bool> UsesLocalApi { get; init; } = ClaudeCliLauncher.UsesLocalApi;
    /// <summary>Telemetry switch in the user settings of Claude Code. Required, so that no test changes the real file.</summary>
    public required Action<bool> SyncClaudeCode { get; init; }
    /// <summary>ssh configuration of the user. Required, so that no test changes the real file.</summary>
    public required ClaudeSshConfig Ssh { get; init; }
    public Func<Task> PrepareT3Copy { get; init; } = T3CodeSetup.PrepareCopyAsync;
    public Action<bool, bool> ConfigureT3Code { get; init; } = T3CodeSetup.Configure;
    public Func<T3Versions> ReadT3Versions { get; init; } = T3Versions.Read;
    /// <summary>Settings, why the gateway would not serve the CLI, and whether the CLI is blocked.</summary>
    public Func<ClaudeDamnConfig, string?, bool, CancellationToken, Task<(bool Success, string Text)>> CheckT3 { get; init; } = T3CodeCheck.RunAsync;
    public Func<bool, CancellationToken, Task<IReadOnlyList<T3Account>>> FindSignedOutT3 { get; init; } = T3CodeSignIn.SignedOutAsync;
    /// <summary>Account, telemetry off, and whether to use Claude's own window.</summary>
    public Func<T3Account, bool, bool, CancellationToken, Task> SignInT3 { get; init; } = T3CodeSignIn.RunAsync;
    public Action<string> StartT3Code { get; init; } = T3CodeLauncher.Start;
    public ISystemProxy SystemProxy { get; init; } = new WindowsSystemProxy();
    public Func<GatewayFlow, GatewayRouteCheck?> GuardWindow { get; init; } = ClaudeWindow.Guard;
    public Action<Uri, ClaudeDamnConfig, string?> OpenWindow { get; init; } = ClaudeWindow.Open;
    public Func<string, ClaudeDamnConfig, string?, GatewayFlow?, SafeBrowserLauncher.LaunchResult> OpenSafeBrowser { get; init; } = SafeBrowserLauncher.Launch;
    /// <summary>Site, settings, gateway state and the gateway's own route check.</summary>
    public Func<string, ClaudeDamnConfig, GatewayFlow?, Func<GatewayFlow, GatewayRouteCheck?>, CancellationToken, Task<(bool Success, string Text)>>
        QueryRoute { get; init; } = RouteQuery.RunAsync;
    /// <summary>Region format of the current Windows user. Returns what went wrong, or null.</summary>
    public Func<string, string?> SetUserLocale { get; init; } = ProtectionCoordinator.SetUserLocale;

    /// <summary>How long a gateway paused by an upstream outage may recover before Claude is closed.</summary>
    public TimeSpan GatewayGrace { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a check has run, including time asleep. Tests replace it.</summary>
    public Func<System.Diagnostics.Stopwatch, TimeSpan> CheckDuration { get; init; } = watch => watch.Elapsed;

    /// <summary>Watches Claude processes, network changes and the Windows proxy setting. Off in tests.</summary>
    public bool WatchSystem { get; init; } = true;

    public ClaudeDamnUpdateService Updates { get; init; } = new();

    /// <summary>Checks GitHub for an update once the window is up, then again on its own. Off in tests and previews.</summary>
    public bool CheckUpdatesOnStart { get; init; } = true;

    public TimeSpan UpdateInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>After a failed check: the proxy is often not ready yet when Windows has just started.</summary>
    public TimeSpan UpdateRetry { get; init; } = TimeSpan.FromMinutes(15);

    public static CoordinatorServices Production(WebView2 webRtcWebView) => new()
    {
        Helper = new PipeHelperChannel(),
        StopAllClaude = WindowsProcessInspector.StopAllClaudeAsync,
        SyncClaudeCode = ClaudeCodeTelemetry.Sync,
        Ssh = ClaudeSshConfig.ForUser(),
        CreateCheckRunner = status => new EngineCheckRunner(webRtcWebView, status)
    };
}

internal sealed class PipeHelperChannel : IHelperChannel
{
    public Task<HelperCallResult> SendAsync(
        string command,
        ClaudeDamnReport? report,
        string? timezoneId = null,
        string? adapterGuid = null,
        bool allowLoopback = false,
        IReadOnlyList<string>? adapterNames = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default) =>
        timeoutMs is { } timeout
            ? HelperPipeClient.SendAsync(command, report, timezoneId, adapterGuid, allowLoopback, adapterNames, timeout, cancellationToken)
            : HelperPipeClient.SendAsync(command, report, timezoneId, adapterGuid, allowLoopback, adapterNames, cancellationToken: cancellationToken);

    public Task<HelperCallResult> EnsureStartedAsync() => HelperPipeClient.EnsureStartedAsync();
}

internal sealed class EngineCheckRunner : ICheckRunner
{
    private readonly WebRtcBrowserProbe _browserProbe;
    private readonly WindowsEnvironmentProbe _environmentProbe;
    private readonly ClaudeDamnCheckEngine _engine;

    public EngineCheckRunner(WebView2 webRtcWebView, HelperStatusQuery helperStatus)
    {
        _browserProbe = new WebRtcBrowserProbe(webRtcWebView);
        _environmentProbe = new WindowsEnvironmentProbe(helperStatusProvider: (guid, loopback, ct) => helperStatus(guid, loopback, ct));
        _engine = new ClaudeDamnCheckEngine(_environmentProbe, new WindowsProcessInspector(), _browserProbe);
    }

    public Task<ClaudeDamnReport> RunAsync(ClaudeDamnConfig config, bool full, CancellationToken cancellationToken) =>
        _engine.RunAsync(config, full, cancellationToken);

    public Task<ClaudeDamnReport> RunSingleCheckAsync(ClaudeDamnReport previous, string checkId, ClaudeDamnConfig config, CancellationToken cancellationToken) =>
        _engine.RunSingleCheckAsync(previous, checkId, config, cancellationToken);

    public Task<RegionAdaptProbeResult> ProbeRegionForAdaptAsync(ClaudeDamnConfig config, CancellationToken cancellationToken) =>
        _environmentProbe.ProbeRegionForAdaptAsync(config, cancellationToken);

    public void Dispose() => _browserProbe.Dispose();
}
