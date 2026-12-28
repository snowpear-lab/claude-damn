namespace ClaudeDamn.Core;

public sealed record GatewayEvent(DateTimeOffset At, long Id, string Stage, string Target, long? Milliseconds,
    string Reason = "")
{
    public bool IsFailure() => Stage is "协商失败" or "传输中断" or "上游失败" or "策略拒绝" or "上游策略阻断";
}

public sealed record GatewayFlow(Guid Session, DateTimeOffset At, long Attempts, int Active, long Connected,
    long Errors, long Upload, long Download, long? ConnectMs, IReadOnlyList<GatewayEvent> Events,
    string Upstream = "", GatewayHealth? Health = null, int Reconnects = 0, int[]? ClientPorts = null,
    GatewayEvent? LastFailure = null, int[]? CliPorts = null, bool CliBlocked = false)
{
    public bool MatchesClient(TransportEndpoint endpoint, bool cli) =>
        endpoint.UsesGateway && endpoint.LocalAddress == "127.0.0.1" &&
        ClientPorts?.Contains(endpoint.LocalPort) == true && (CliPorts?.Contains(endpoint.LocalPort) == true) == cli;

    // Null when the assistant only reports totals.
    public IReadOnlyList<TelemetryBlock>? TelemetryBlocks { get; init; }

    /// <summary>The upstream is a local proxy whose rules cannot be read.</summary>
    public bool ExitOnly { get; init; }

    /// <summary>Claude Desktop is blocked, and Claude's web pages with it.</summary>
    public bool DesktopBlocked { get; init; }

    // Null when the assistant predates the browser entrance.
    public BrowserFlow? Browser { get; init; }

    // Null when the assistant predates the window of its own for Claude.
    public BrowserFlow? Window { get; init; }

    // Null when the assistant predates the record of refused direct connections.
    public DirectWatch? Direct { get; init; }
}

/// <summary>One browser entrance. <c>Error</c> is why it is closed, or why the last site could not be reached.</summary>
public sealed record BrowserFlow(bool Listening, int Active, long Connected, long Refused, string Error = "");

/// <summary>Refused requests to one known telemetry host during this gateway session. Shown on screen, never logged.</summary>
public sealed record TelemetryBlock(TelemetryTarget Service, string Host, int Port, bool Cli, long Count,
    DateTimeOffset First, DateTimeOffset Last)
{
    /// <summary>Sent by the Claude Code inside Desktop, not by Desktop itself.</summary>
    public bool Code { get; init; }
}

/// <summary>
/// Names Claude asked the system DNS service for since <c>Since</c>. An empty list proves nothing unless <c>Listening</c>
/// is set. Shown on screen, never logged.
/// </summary>
public sealed record DnsWatch(DateTimeOffset Since, bool Listening, IReadOnlyList<DnsLookup> Lookups, string Error = "")
{
    /// <summary>Claude's own domains and the user's additions. Everything else mostly comes from the browser inside Claude Desktop.</summary>
    public static bool IsClaude(ClaudeDamnConfig config, string host) => BrowserScript.Classify(config, host) == BrowserHost.Claude;

    public IReadOnlyList<DnsLookup> OfClaude(ClaudeDamnConfig config) => Lookups.Where(lookup => IsClaude(config, lookup.Host)).ToArray();
}

/// <summary><c>Servers</c> are the DNS servers Windows sent the query to. The local cache can answer without one.</summary>
public sealed record DnsLookup(string Host, bool Cli, long Count, DateTimeOffset First, DateTimeOffset Last,
    IReadOnlyList<string> Servers)
{
    // The TUN adapter of Clash has its DNS server in the Fake-IP range.
    private static bool IsClash(string server) => server.StartsWith("198.18.", StringComparison.Ordinal);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ByClash => Servers.Count > 0 && Servers.All(IsClash);

    /// <summary>The TUN was on, but Windows asked the DNS server of another adapter as well.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BesidesClash => Servers.Any(IsClash) && !ByClash;

    public string Name => Cli ? $"{Host}（CLI）" : Host;

    public string Describe() => $"{Count} 次 · 最近 {Last.ToLocalTime():MM-dd HH:mm:ss} · " +
        (Servers.Count == 0 ? "没有记录到 DNS 服务器，可能由本机缓存答复"
            : $"{(ByClash ? "由 Clash 处理" : "发往")} {string.Join("、", Servers)}");
}

public sealed record GatewayDomainProbe(DateTimeOffset CheckedAt, int? HttpStatus, string Error = "")
{
    public const string Host = "claude.ai";
    public bool Responded => HttpStatus is >= 100 and <= 599;
}

public sealed record AnalyticsCounts(int Datadog, int Segment, int Statsig)
{
    [System.Text.Json.Serialization.JsonIgnore] public int Total => Datadog + Segment + Statsig;
}

public sealed record GatewayTelemetry(bool Enabled, int Sentry, int DesktopIngest, int Analytics, long Blocked)
{
    // Absent on assistants that only support the desktop Sentry rule.
    public bool? BlockAnalytics { get; init; }
    public AnalyticsCounts? Services { get; init; }
    public long AnalyticsBlocked { get; init; }
    public int CliActive { get; init; }
    public long CliBlocked { get; init; }
    // The Claude Code inside Desktop. Null on assistants that count it as Desktop.
    public int? CodeActive { get; init; }
    public long? CodeBlocked { get; init; }
    // Open connections to the device bridge. Null on assistants that cannot refuse them.
    public int? DeviceActive { get; init; }
    public long DeviceBlocked { get; init; }

    public bool Matches(ClaudeDamnConfig config) =>
        Enabled == config.BlockDesktopTelemetry && (!Enabled || DesktopIngest == 0 && DeviceActive is null or 0) &&
        (BlockAnalytics ?? false) == config.BlockGatewayAnalytics &&
        (!config.BlockGatewayAnalytics || Services != null && Analytics == 0) &&
        (Services == null || Services is { Datadog: >= 0, Segment: >= 0, Statsig: >= 0 } && Services.Total == Analytics) &&
        DesktopIngest >= 0 && Sentry >= DesktopIngest && Analytics >= 0 && Blocked >= 0 &&
        CliActive >= 0 && CliActive <= Active && CliBlocked >= 0 && CliBlocked <= Blocked &&
        !(CodeActive < 0 || CodeActive > Active - CliActive || CodeBlocked < 0 || CodeBlocked > Blocked - CliBlocked) &&
        AnalyticsBlocked >= 0 && DeviceBlocked >= 0 && AnalyticsBlocked + DeviceBlocked <= Blocked;

    [System.Text.Json.Serialization.JsonIgnore] public int Active => Sentry + Analytics + (DeviceActive ?? 0);
}

public sealed record GatewayHealth(bool Ready, string Detail, string Ip = "", string Country = "", Guid Session = default,
    long? ProbeMs = null, DateTimeOffset? CheckedAt = null, GatewayDomainProbe? Domain = null)
{
    public GatewayAuditSnapshot? Audit { get; init; }
    public string ToolBinding { get; init; } = "";
    // Traffic is closed. A light poll may request one fresh verification before
    // reporting a policy failure to the desktop monitor.
    public bool Rechecking { get; init; }
    // Forwarding is paused only because the upstream dropped or timed out. Policy failures never set this.
    public bool Recoverable { get; init; }
    public GatewayTelemetry? Telemetry { get; init; }
    // Null when the assistant predates the DNS check.
    public DnsWatch? Dns { get; init; }
    public bool SupportsExitIpAllowlist { get; init; }

    public string ExitPolicyError(ClaudeDamnConfig config) =>
        !string.IsNullOrWhiteSpace(Ip) && !config.AllowsExitIp(Ip)
            ? $"上游出口 {Ip} 不在出口 IP 白名单内，已暂停转发"
            : "上游未返回符合出口策略的公网 IPv4";

    public const string UpdateHelper = "当前助手不支持 Clash 直连防护，请更新并重启管理员助手。";

    public static bool SupportsRouteGuard(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsGatewayRouteGuard", out var support) &&
        support.ValueKind == System.Text.Json.JsonValueKind.True;

    public const string UpdateHelperForCli = "当前助手不支持独立安装的 Claude CLI，请更新并重启管理员助手。";

    public static bool SupportsCli(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsGatewayCli", out var support) &&
        support.ValueKind == System.Text.Json.JsonValueKind.True;

    public const string UpdateHelperForCliBlock = "当前助手不能单独断开 Claude CLI，请更新并重启管理员助手。";
    public const string UpdateHelperForT3Only = "当前助手不支持仅保护 T3 Code，请更新并重启管理员助手。";
    public const string T3BindingMissing = "尚未核验 T3 Code 专用 Claude 的 WFP 规则，请检查专用程序和管理员助手。";

    public static bool SupportsT3Only(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsT3Only", out var support) && support.ValueKind == System.Text.Json.JsonValueKind.True;

    public static bool T3OnlyBound(System.Text.Json.JsonElement response) =>
        SupportsT3Only(response) && response.TryGetProperty("t3OnlyBound", out var bound) &&
        bound.ValueKind == System.Text.Json.JsonValueKind.True;

    // An older helper would have to stop the whole gateway, which also stops Desktop.
    public static bool SupportsCliBlock(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsCliBlock", out var support) &&
        support.ValueKind == System.Text.Json.JsonValueKind.True;

    /// <summary>Why this helper cannot take the standalone CLI, or null when it can.</summary>
    public static string? CliIssue(bool supportsCli, bool supportsCliBlock) =>
        !supportsCli ? UpdateHelperForCli : !supportsCliBlock ? UpdateHelperForCliBlock : null;

    public static string? CliIssue(System.Text.Json.JsonElement response) =>
        CliIssue(SupportsCli(response), SupportsCliBlock(response));

    public bool IsFresh(DateTimeOffset now) => CheckedAt is { } at && at <= now && now - at <= TimeSpan.FromSeconds(45);

    /// <summary>Only too old. A reading without a time or from the future is not expired but invalid.</summary>
    public bool IsExpired(DateTimeOffset now) => CheckedAt is { } at && at <= now && !IsFresh(now);

    public bool MatchesPolicy(ClaudeDamnConfig config) => Ready && ClaudeEgress.IsPublicTarget(Ip)
        && WindowsEnvironmentProbe.ValidCountryCode(Country)
        && ClaudeDamnCheckEngine.IsExpectedExit(Ip, Country, config);
}
