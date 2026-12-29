using System.Text.Json.Serialization;

namespace ClaudeDamn.Core;

public enum CheckStatus
{
    Ok,
    Warn,
    Fail,
    Unknown,
    Skip
}

public static class ProxyClientModes
{
    public const string Auto = "auto";
    public const string ClashVerge = "clash-verge";
    public const string FlClash = "flclash";
    public const string SingBox = "sing-box";
    public const string ClashNyanpasu = "clash-nyanpasu";
    public const string MihomoParty = "mihomo-party";
    public const string V2RayN = "v2rayn";
    public const string WireGuard = "wireguard";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = new[]
    {
        Auto,
        ClashVerge,
        FlClash,
        ClashNyanpasu,
        MihomoParty,
        V2RayN,
        SingBox,
        WireGuard,
        Other
    };

    // Clients for macOS that earlier versions listed. Saved settings may still name them.
    private static readonly string[] Retired = ["clashx", "surge"];

    public static bool IsValid(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) &&
        All.Concat(Retired).Any(item => string.Equals(item, mode.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Clients whose core reports its rules and nodes.</summary>
    public static bool IsClash(string mode) => mode is ClashVerge or FlClash or ClashNyanpasu or MihomoParty;

    /// <summary>Clients known only by their network adapter.</summary>
    public static bool IsTunnel(string mode) => mode is WireGuard or Other or SingBox or V2RayN;

    public static string Normalize(string? mode) =>
        All.FirstOrDefault(item => string.Equals(item, mode?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? Auto;

    public static string DisplayName(string? mode) => Normalize(mode) switch
    {
        ClashVerge => "Clash Verge",
        FlClash => "FlClash",
        SingBox => "sing-box",
        ClashNyanpasu => "Clash Nyanpasu",
        MihomoParty => "Mihomo Party (Clash Party)",
        V2RayN => "v2rayN",
        WireGuard => "WireGuard",
        Other => "其他 TUN 客户端",
        _ => "自动识别 (auto)"
    };
}

public static class WebRtcPolicies
{
    public const string Proxy = "proxy";
    public const string Reject = "reject";

    public static bool IsValid(string? policy) =>
        string.Equals(policy?.Trim(), Proxy, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(policy?.Trim(), Reject, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? policy) =>
        string.Equals(policy?.Trim(), Reject, StringComparison.OrdinalIgnoreCase) ? Reject : Proxy;

    public static string DisplayName(string? policy) => Normalize(policy) switch
    {
        Reject => "拒绝 STUN UDP (reject)",
        _ => "代理转发 STUN UDP (proxy)"
    };
}

public static class ClaudeDamnCheckIds
{
    public const string ClaudeProcess = "claude-process";
    public const string ProxyClient = "proxy-client";
    public const string VpnAdapter = "vpn-adapter";
    public const string DefaultRoute = "default-route";
    public const string EgressIp = "egress-ip";
    public const string IpConsistency = "ip-consistency";
    public const string Timezone = "timezone";
    public const string Locale = "locale";
    public const string Dns = "dns";
    public const string DnsLeak = "dns-leak";
    public const string Ipv6 = "ipv6";
    public const string WebRtc = "webrtc";
    public const string LiveRoutes = "live-routes";
    public const string ActiveConnections = "active-connections";
    public const string CliProcess = "cli-" + ClaudeProcess;
    public const string CliConnections = "cli-" + ActiveConnections;
    public static bool IsCli(string id) => id is CliProcess or CliConnections;
    public static string BaseId(string id) => IsCli(id) ? id[4..] : id;
    public const string HelperService = "helper-service";
    public const string WfpPolicy = "wfp-policy";
    public const string FirewallReadiness = "firewall-readiness";
    public const string TcpOnlyPolicy = "tcp-only-policy";
    public const string ClashRules = "clash-rules";
    public const string ClientLanguage = "client-language";
    public const string Asn = "asn";
    public const string ClaudeDomains = "claude-domains";
    public const string ClaudeRouting = "claude-routing";
    public const string IpRepScore = "ip-rep-score";
    public const string IpRepProxy = "ip-rep-proxy";
    public const string IpRepHosting = "ip-rep-hosting";
    public const string IpRepBlacklist = "ip-rep-blacklist";

    public static readonly IReadOnlyList<string> OptionalIds = new[]
    {
        IpConsistency,
        Timezone,
        Locale,
        Dns,
        DnsLeak,
        WebRtc,
        ClashRules,
        ClientLanguage,
        Asn,
        ClaudeDomains,
        IpRepScore,
        IpRepProxy,
        IpRepHosting,
        IpRepBlacklist
    };

    public static readonly IReadOnlyList<string> IpReputationIds = new[]
    {
        IpRepScore,
        IpRepProxy,
        IpRepHosting,
        IpRepBlacklist
    };

    public static readonly IReadOnlyDictionary<string, string> OptionalTitles =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [IpConsistency] = "出口 IP 稳定性 / 48h 漂移",
            [Timezone] = "时区一致性",
            [Locale] = "系统地区 Locale",
            [Dns] = "DNS 隧道验证",
            [DnsLeak] = "DNS 泄露（独立网关）",
            [WebRtc] = "WebRTC 泄露（STUN + ICE）",
            [ClashRules] = "Clash 置顶路由",
            [ClientLanguage] = "Claude 客户端语言",
            [Asn] = "ASN 网络类型",
            [ClaudeDomains] = "Claude HTTPS 生态可达性",
            [IpRepScore] = "IP 纯净度（风险分）",
            [IpRepProxy] = "IP 代理标记",
            [IpRepHosting] = "IP 机房属性",
            [IpRepBlacklist] = "IP 黑名单"
        };

    public static bool IsOptional(string id) =>
        OptionalIds.Contains(id, StringComparer.OrdinalIgnoreCase);
}

public sealed record CheckResult(
    string Id,
    string Title,
    CheckStatus Status,
    bool Blocking,
    string Detail,
    IReadOnlyDictionary<string, string> Evidence,
    DateTimeOffset? ObservedAt = null,
    bool IsCached = false)
{
    [JsonIgnore]
    public IReadOnlyList<ClaudeHttpsResult>? HttpsResults { get; init; }

    public bool Passed =>
        Status == CheckStatus.Ok ||
        Status == CheckStatus.Skip ||
        (Status == CheckStatus.Warn && !Blocking);

    /// <summary>Waits for a click. Nothing was sent, so there is no result to judge.</summary>
    [JsonIgnore]
    public bool NotQueried => Status == CheckStatus.Skip && Evidence.GetValueOrDefault("collection_state") == "not-queried";

    public string StatusSymbol => Status switch
    {
        CheckStatus.Ok => "✓",
        CheckStatus.Warn => "⚠",
        CheckStatus.Fail => "✕",
        CheckStatus.Skip => "⏭",
        _ => "?"
    };

    public string StatusLabel => Status switch
    {
        CheckStatus.Ok => "✓ 通过",
        CheckStatus.Warn => "⚠ 警告",
        CheckStatus.Fail => "✕ 失败",
        CheckStatus.Skip => NotQueried ? "⏭ 未检测" : "⏭ 已跳过",
        _ => "? 未验证"
    };
}

public sealed record ProcessInfo(
    int ProcessId,
    int ParentProcessId,
    string Name,
    string Path,
    string UserSid)
{
    // T3 Code can select a custom binary. Finding it is not proof that WFP covers it.
    public bool UncoveredCli { get; init; }
}

public sealed record StunResult(
    string Server,
    int Port,
    string Status,
    string Address,
    string Detail);

public sealed record WebRtcCandidate(
    string Address,
    string Kind,
    string AddressFamily);

public sealed record WebRtcIceError(
    string Url,
    int Code,
    string Text);

public sealed record WebRtcBrowserResult(
    bool Supported,
    string Status,
    bool Complete,
    IReadOnlyList<WebRtcCandidate> Candidates,
    string Detail,
    string Error = "",
    IReadOnlyList<WebRtcIceError>? Errors = null)
{
    public static WebRtcBrowserResult Unsupported(string detail) =>
        new(false, "unsupported", false, Array.Empty<WebRtcCandidate>(), detail);
}

public sealed record IpReputationConfig(
    string Url = "",
    string Key = "",
    double Threshold = 25,
    int CacheDays = 7,
    int? CacheHours = null,
    bool CrossValidate = true,
    bool QueryIsc = false)
{
    [JsonIgnore] public bool QueryDrop { get; init; } = true;
    public const string DefaultFreeUrl = "https://api.ipquery.io/{ip}";

    [JsonIgnore]
    public bool UseBuiltInSources => CrossValidate && Url == DefaultFreeUrl;

    // Old installations saved the seven-day default explicitly. Keep other TTLs and custom endpoints intact.
    [JsonIgnore]
    public int EffectiveCacheHours => CacheHours ?? (Url == DefaultFreeUrl && CacheDays == 7 ? 1 : CacheDays * 24);

    public IpReputationConfig WithCacheHours(int hours) =>
        this with { CacheHours = hours, CacheDays = Math.Max(1, hours / 24) };

    public static IpReputationConfig CreateDefault() =>
        new(DefaultFreeUrl, CacheDays: 1, CacheHours: 1);
}

public sealed record IpReputationRecord(
    DateTimeOffset CheckedAt,
    double? Score = null,
    string? Level = null,
    bool? IsProxy = null,
    bool? IsVpn = null,
    bool? IsTor = null,
    bool? IsHosting = null,
    double? BlacklistCount = null,
    IReadOnlyList<IpSourceReading>? Sources = null)
{
    public DropReading? Drop { get; init; }
    public IscReading? Isc { get; init; }
    public IReadOnlyDictionary<string, string>? SourceErrors { get; init; }
}

public sealed record CollectionObservation(
    bool Succeeded,
    DateTimeOffset ObservedAt,
    string Error = "",
    bool IsCached = false);

/// <param name="PeerName">Program on the other end of a local connection. Set only when it is proven to be outside Claude.</param>
public sealed record TransportEndpoint(int ProcessId, string Protocol, string LocalAddress, int LocalPort,
    string RemoteAddress = "", int RemotePort = 0, string PeerName = "")
{
    // The other side connected to a port that Claude itself listens on.
    internal bool Accepted { get; init; }
    internal bool IsLoopback => System.Net.IPAddress.TryParse(RemoteAddress, out var address) &&
        System.Net.IPAddress.IsLoopback(address);
    // Windows uses the same address on both ends when this PC talks to itself, also through its LAN or WSL address.
    internal bool IsLocal => IsLoopback || RemoteAddress == LocalAddress && System.Net.IPAddress.TryParse(RemoteAddress, out _);
    // Another device opened a page that Claude serves. The network it is in already knows this PC.
    internal bool IsLanVisit => Accepted && System.Net.IPAddress.TryParse(RemoteAddress, out var address) &&
        WindowsEnvironmentProbe.IsNearby(address);
    internal bool UsesGateway => RemoteAddress == "127.0.0.1" && RemotePort == ClaudeDamnConfig.IndependentPort;
}

public sealed record DestinationRoute(string Destination, int InterfaceIndex, int ExpectedInterfaceIndex,
    bool Succeeded, string Error = "")
{
    public bool Matches => Succeeded && InterfaceIndex > 0 && InterfaceIndex == ExpectedInterfaceIndex;
}

public sealed record NetworkSnapshot(
    string AdapterName,
    string AdapterDescription,
    string LocalAddress,
    string Gateway,
    string ExitIp,
    string ExitCountry,
    string ExitIpv6,
    string ExitIpv6Country,
    IReadOnlyList<string> DnsServers,
    IReadOnlyList<StunResult> StunResults,
    IReadOnlyList<string> ActiveConnections,
    bool HasIpv6,
    IReadOnlyDictionary<string, string> ClaudeHttps,
    string ExitTimezone = "",
    string ExitWindowsTimezone = "",
    string CurrentWindowsTimezone = "",
    string Ipv6ProbeDetail = "",
    string Ipv4ProbeDetail = "",
    WebRtcBrowserResult? BrowserWebRtc = null,
    string AdapterGuid = "",
    bool AdapterIsFakeIp = false,
    bool AdapterHasDefaultRoute = true,
    string AdapterDiagnostic = "",
    string ProxyClientName = "",
    bool ProxyClientAlive = true,
    string ProxyClientDetail = "",
    string ExitIpSource = "",
    bool ProxyPathSkipped = false,
    IReadOnlyList<string>? ResolvedClaudeIps = null,
    string DnsProbeDetail = "",
    IReadOnlyList<string>? PublicIpv6Routes = null,
    string CurrentLocale = "",
    string ExpectedLocale = "",
    string ClientLanguage = "",
    string ClientLanguageSource = "",
    string AsnOrg = "",
    string AsnType = "",
    string AsnDetail = "",
    string ClashMode = "",
    string ClashRulesStatus = "",
    string ClashRulesDetail = "",
    bool? ClashRulesLoaded = null,
    string WfpPolicyState = "off",
    string WfpPolicyDetail = "",
    IpReputationRecord? IpReputation = null,
    string IpReputationError = "",
    int IpDriftCount48h = 0,
    string PreviousExitIp = "",
    bool HelperAlive = true,
    string HelperDetail = "",
    bool FirewallApiOk = true,
    int FirewallActiveRuleCount = 0,
    string FirewallDetail = "",
    bool SystemProxyConfigured = false,
    string SystemProxyUri = "",
    string TunDirectExitIp = "",
    string TunDirectExitCountry = "",
    string TunDirectProbeDetail = "",
    long LastCycleDurationMs = 0,
    bool LastCycleTimedOut = false,
    IReadOnlyDictionary<string, CollectionObservation>? Observations = null,
    IReadOnlyList<TransportEndpoint>? UdpEndpoints = null,
    IReadOnlyList<DestinationRoute>? DestinationRoutes = null,
    string NetworkContext = "",
    DateTimeOffset? CapturedAt = null,
    bool ContextChanged = false,
    bool? FirewallPolicyEffective = null,
    string? TcpOnlyState = null,
    string TcpOnlyDetail = "",
    ClaudeEgressEvidence? ClaudeEgress = null,
    bool LocalPolicyPending = false,
    IReadOnlyList<TransportEndpoint>? TcpEndpoints = null,
    LiveRouteAudit? LiveRoutes = null,
    DomainExitEvidence? DomainExits = null,
    GatewayHealth? IndependentGateway = null,
    int InternalSocketPairs = 0,
    bool ClaudeUsageActive = false,
    string? CliProtectionIssue = null,
    bool CliRelayBlocked = false,
    bool? T3SettingsVerified = null,
    bool DesktopRelayBlocked = false);

public sealed record LaunchGateDecision(
    bool Allowed,
    string Reason,
    IReadOnlyList<CheckResult> BlockingFailures);

public sealed record HelperStatusSnapshot(
    bool HelperAlive,
    string HelperDetail,
    string? WfpState,
    string? WfpDetail,
    bool FirewallApiOk,
    int FirewallActiveRuleCount,
    string FirewallDetail,
    bool? FirewallPolicyEffective = null,
    string? TcpOnlyState = null,
    string TcpOnlyDetail = "",
    bool GatewayReady = false,
    string? CliProtectionIssue = null,
    bool CliRelayBlocked = false,
    bool T3OnlyBound = false,
    bool DesktopRelayBlocked = false);

public sealed record ClaudeDamnReport(
    DateTimeOffset ObservedAt,
    IReadOnlyList<CheckResult> Checks,
    NetworkSnapshot Network,
    IReadOnlyList<ProcessInfo> ProtectedProcesses)
{
    /// <summary>
    /// The same cycle judged for the standalone Claude CLI, including T3 Code sessions.
    /// Null while the CLI is not connected to the independent gateway.
    /// </summary>
    public ClaudeDamnReport? Cli { get; init; }

    /// <summary>
    /// Every row once, for logs and text output. The rows that belong to the CLI alone carry a "cli-" prefix;
    /// all others are shared with Desktop.
    /// </summary>
    public IReadOnlyList<CheckResult> AllChecks => Cli is null ? Checks :
        [.. Checks, .. Cli.Checks.Where(IsCliOwn).Select(check => check with { Id = "cli-" + check.Id })];

    public static bool IsCliOwn(CheckResult check) =>
        check.Id is ClaudeDamnCheckIds.ClaudeProcess or ClaudeDamnCheckIds.ActiveConnections;

    public bool HasConfirmedWebRtcLeak =>
        Checks.Any(check =>
            check.Id == ClaudeDamnCheckIds.WebRtc &&
            check.Status == CheckStatus.Fail);

    public bool CanRecover =>
        Checks.All(check =>
            check.Status == CheckStatus.Ok ||
            check.Status == CheckStatus.Skip ||
            (check.Status == CheckStatus.Warn && !check.Blocking));

    public IReadOnlyList<CheckResult> BlockingFailures =>
        Checks.Where(check =>
            check.Blocking &&
            check.Status != CheckStatus.Ok &&
            check.Status != CheckStatus.Skip).ToArray();

    public string TripReason =>
        string.Join("；", BlockingFailures.Select(check =>
            $"{check.Title}（{check.Status}）：{check.Detail}"));
}

public sealed record ClaudeDamnState(
    bool Blocked,
    string TripReason,
    DateTimeOffset? BlockedAt,
    DateTimeOffset? LastCheckedAt,
    bool TimezoneOverrideActive = false,
    string? OriginalWindowsTimezone = null,
    string? AppliedWindowsTimezone = null,
    DateTimeOffset? TimezoneOverrideAt = null,
    bool IgnoreWebRtc = false,
    bool CompactWindowEnabled = false,
    bool BlockUnconfirmed = false,
    bool CliBlocked = false,
    string? CliTripReason = null,
    DateTimeOffset? CliBlockedAt = null,
    bool CliBlockUnconfirmed = false)
{
    public ClaudeDamnState WithoutCliBlock() => this with
    {
        CliBlocked = false, CliTripReason = null, CliBlockedAt = null, CliBlockUnconfirmed = false
    };
}

public enum GatewayCliScope { Off, All, T3Only }

public sealed record ClaudeDamnConfig(
    string? VpnAdapterPattern = null,
    string? ExpectedExitCountry = null,
    string? ExpectedExitIp = null,
    int LightIntervalSeconds = 5,
    int FullIntervalMinutes = 30,
    bool BlockOnWarning = false,
    IReadOnlyList<string>? ClaudeDomains = null,
    IReadOnlyList<(string Host, int Port)>? StunServers = null,
    string ProxyClientMode = ProxyClientModes.Auto,
    string? ExpectedLocale = null,
    string? FlClashController = null,
    string ClashProxyGroup = "GLOBAL",
    bool WfpStrictEnabled = false,
    bool WfpAllowLoopback = false,
    bool AllowOptionalFailures = false,
    bool LoggingEnabled = true,
    IReadOnlyList<string>? DisabledOptionalChecks = null,
    IpReputationConfig? IpReputation = null,
    string WebRtcPolicy = WebRtcPolicies.Proxy,
    bool TcpOnlyEnabled = false,
    bool ClaudeRoutingEnabled = false,
    string? RoutingGatewayPublicKey = null,
    bool BlockDesktopTelemetry = false,
    bool ManagedGatewayEnabled = false,
    bool IndependentGatewayEnabled = false,
    bool GatewayCliEnabled = false,
    bool ExitIpAllowlistEnabled = false,
    IReadOnlyList<string>? ExitIpAllowlist = null,
    bool BlockGatewayAnalytics = false,
    bool DisableCliTelemetry = false,
    bool GatewayT3Only = false,
    bool GatewayBrowserEnabled = false,
    // The list begins by itself with the first verified exit, but only once: switching it off stays the user's choice.
    bool ExitIpAllowlistStarted = false,
    // Set for a portable Clash client, whose settings are not in the user profile.
    string? ClashFolder = null,
    // Null until the user was asked. The lines in the ssh configuration follow this and the gateway switch.
    bool? GatewaySshEnabled = null,
    IReadOnlyList<string>? GatewayToolPaths = null,
    bool GatewayTimezoneSyncEnabled = true)
{
    [JsonIgnore] public bool SyncExitTimezone => (!IndependentGatewayEnabled || GatewayTimezoneSyncEnabled) &&
        !IsCheckDisabled(ClaudeDamnCheckIds.Timezone);

    // Keep the legacy all-installations switch off in T3-only mode. An old helper
    // must never mistake that selection for permission to take over the terminal.
    [JsonIgnore] public GatewayCliScope CliScope => GatewayT3Only ? GatewayCliScope.T3Only
        : GatewayCliEnabled ? GatewayCliScope.All : GatewayCliScope.Off;
    public ClaudeDamnConfig WithCliScope(GatewayCliScope scope) => this with
    {
        GatewayCliEnabled = scope == GatewayCliScope.All, GatewayT3Only = scope == GatewayCliScope.T3Only
    };
    [JsonIgnore] public bool RequiresGatewayTelemetry => BlockDesktopTelemetry || BlockGatewayAnalytics;
    public const int IndependentPort = 37429;
    // A port of its own: Claude's processes cannot reach it, and browsers cannot use theirs.
    public const int BrowserPort = 37430;
    // The window of its own for Claude. Here every site is forwarded.
    public const int WindowPort = 37431;
    public static bool IsGatewayPort(int port) => port is IndependentPort or BrowserPort or WindowPort;
    /// <summary>Set only for an explicit request. Without it no check sends the exit IP to a reputation provider.</summary>
    [JsonIgnore] public bool RefreshReputation { get; init; }
    /// <summary>The gateway reads the exit's ASN from the reputation sources, so asking for it is the same query.</summary>
    public bool QueriesReputation(string checkId) => ClaudeDamnCheckIds.IpReputationIds.Contains(checkId) ||
        (IndependentGatewayEnabled && checkId == ClaudeDamnCheckIds.Asn);
    [JsonIgnore] public bool ProtectCli => IndependentGatewayEnabled && CliScope != GatewayCliScope.Off;
    public const string GatewayAdapter = "claude-damn-tun";

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveClaudeDomains =>
        ClaudeDomainCatalog.ProbeHostsFor(this);

    [JsonIgnore]
    public IReadOnlyList<(string Host, int Port)> EffectiveStunServers =>
        StunServers is { Count: > 0 }
            ? StunServers
            : new[]
            {
                ("stun.cloudflare.com", 3478),
                ("stun.l.google.com", 19302),
                ("stun.miwifi.com", 3478),
                ("stun.chat.bilibili.com", 3478)
            };

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveStunUrls =>
        EffectiveStunServers
            .Select(server => $"stun:{server.Host}:{server.Port}")
            .ToArray();

    public bool AllowsExitIp(string ip) => !ExitIpAllowlistEnabled ||
        (ClaudeEgress.IsPublicTarget(ip) && ExitIpAllowlist?.Contains(ip, StringComparer.Ordinal) == true);

    public bool IsCheckDisabled(string id) =>
        ClaudeDamnCheckIds.IsOptional(id) &&
        DisabledOptionalChecks is { Count: > 0 } &&
        DisabledOptionalChecks.Contains(id, StringComparer.OrdinalIgnoreCase);

    public static ClaudeDamnConfig CreateDefault() =>
        new(IpReputation: IpReputationConfig.CreateDefault());
}

public sealed record AccountSlotInfo(
    string Slot,
    bool IsCurrent,
    bool HasArchive,
    long ArchiveBytes,
    DateTimeOffset? LastArchivedAt,
    string Name = "")
{
    public string Label => LabelOf(Slot, Name);

    /// <summary>The letter, with the user's name for the slot if it has one.</summary>
    public static string LabelOf(string slot, string name) => name.Length == 0 ? slot : $"{slot}（{name}）";

    public string StatusText => IsCurrent
        ? "当前使用中"
        : HasArchive
            ? $"已归档 · {FormatBytes(ArchiveBytes)}"
            : "空槽位（首次切换将初始化）";

    public string TimestampText => LastArchivedAt.HasValue
        ? $"归档时间：{LastArchivedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
        : "尚未归档";

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 40) return $"{bytes / (double)(1L << 40):0.#} TB";
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.#} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.#} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):0.#} KB";
        return $"{bytes} B";
    }
}

public static class ProcessDiagnostics
{
    public static string FormatFailure(
        string fileName,
        int exitCode,
        string standardOutput,
        string standardError)
    {
        var detail = string.IsNullOrWhiteSpace(standardError)
            ? standardOutput.Trim()
            : standardError.Trim();

        return string.IsNullOrWhiteSpace(detail)
            ? $"{fileName} 退出码 {exitCode}，未返回错误信息"
            : $"{fileName} 退出码 {exitCode}：{detail}";
    }
}

public interface IEnvironmentProbe
{
    Task<NetworkSnapshot> CaptureNetworkAsync(
        ClaudeDamnConfig config,
        IReadOnlyList<ProcessInfo> protectedProcesses,
        bool full,
        CancellationToken cancellationToken);

    /// <summary>
    /// Live sockets of another process group, without pairs that stay inside that group.
    /// A probe that reads no sockets reports a failed collection, which never passes.
    /// </summary>
    (ConnectionTableEvidence Table, int InternalPairs) CaptureConnections(
        IReadOnlyList<ProcessInfo> processes, DateTimeOffset now) =>
        (new([], [], new(false, now, "NotSupported")), 0);
}

public interface ISingleCheckProbe
{
    Task<NetworkSnapshot> CaptureSingleCheckAsync(
        NetworkSnapshot previous,
        string checkId,
        ClaudeDamnConfig config,
        IReadOnlyList<ProcessInfo> protectedProcesses,
        CancellationToken cancellationToken);
}

public interface IWebRtcBrowserProbe
{
    Task<WebRtcBrowserResult> ProbeAsync(
        IReadOnlyList<string> stunUrls,
        CancellationToken cancellationToken);
}

public interface IProcessInspector
{
    IReadOnlyList<ProcessInfo> FindClaudeProcessTree();

    /// <summary>Standalone Claude CLI sessions, including those started by T3 Code. Never overlaps with Desktop.</summary>
    IReadOnlyList<ProcessInfo> FindCliProcessTree() => [];
}

public interface IClaudeDamnClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClaudeDamnClock : IClaudeDamnClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
