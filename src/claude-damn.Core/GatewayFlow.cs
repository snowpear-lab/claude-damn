namespace ClaudeDamn.Core;

public sealed record GatewayEvent(DateTimeOffset At, long Id, string Stage, string Target, long? Milliseconds,
    string Reason = "")
{
    public bool IsFailure() => Stage is "协商失败" or "传输中断" or "上游失败" or "策略拒绝" or "上游策略阻断";
}

public sealed record GatewayFlow(Guid Session, DateTimeOffset At, long Attempts, int Active, long Connected,
    long Errors, long Upload, long Download, long? ConnectMs, IReadOnlyList<GatewayEvent> Events,
    string Upstream = "", GatewayHealth? Health = null, int Reconnects = 0, int[]? ClientPorts = null,
    GatewayEvent? LastFailure = null);

public sealed record GatewayDomainProbe(DateTimeOffset CheckedAt, int? HttpStatus, string Error = "")
{
    public const string Host = "claude.ai";
    public bool Responded => HttpStatus is >= 100 and <= 599;
}

public sealed record GatewayHealth(bool Ready, string Detail, string Ip = "", string Country = "", Guid Session = default,
    long? ProbeMs = null, DateTimeOffset? CheckedAt = null, GatewayDomainProbe? Domain = null)
{
    // Traffic is closed. A light poll may request one fresh verification before
    // reporting a policy failure to the desktop monitor.
    public bool Rechecking { get; init; }

    public const string UpdateHelper = "当前助手不支持 Clash 直连防护，请更新并重启管理员助手。";

    public static bool SupportsRouteGuard(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsGatewayRouteGuard", out var support) &&
        support.ValueKind == System.Text.Json.JsonValueKind.True;

    public const string UpdateHelperForCli = "当前助手不支持独立安装的 Claude CLI，请更新并重启管理员助手。";

    public static bool SupportsCli(System.Text.Json.JsonElement response) =>
        response.TryGetProperty("supportsGatewayCli", out var support) &&
        support.ValueKind == System.Text.Json.JsonValueKind.True;

    public bool IsFresh(DateTimeOffset now) => CheckedAt is { } at && at <= now && now - at <= TimeSpan.FromSeconds(45);

    public bool MatchesPolicy(ClaudeDamnConfig config) => Ready && ClaudeEgress.IsPublicTarget(Ip)
        && WindowsEnvironmentProbe.ValidCountryCode(Country)
        && ClaudeDamnCheckEngine.IsExpectedExit(Ip, Country, config);
}
