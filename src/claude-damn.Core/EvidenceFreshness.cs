namespace ClaudeDamn.Core;

public static class EvidenceFreshness
{
    private const string TimeoutPrefix = "本轮检查超时，以下为旧证据，等待重新验证；";
    private const string FailedPrefix = "本轮采集失败，以下为旧证据，等待重新验证；";

    public static bool EgressBaselineChanged(string previousIp, string previousCountry, string ip, string country) =>
        !string.IsNullOrWhiteSpace(previousIp) &&
        !string.IsNullOrWhiteSpace(ip) &&
        (previousIp != ip || previousCountry != country);

    public static bool NeedsEgressRefresh(DateTimeOffset now, CollectionObservation? observation, string exitIp) =>
        string.IsNullOrWhiteSpace(exitIp) || observation is null || !observation.Succeeded ||
        now < observation.ObservedAt || now - observation.ObservedAt >= TimeSpan.FromSeconds(60);

    public static ClaudeDamnReport AfterTimeout(ClaudeDamnReport previous, long durationMs) => AfterFailedCheck(previous, durationMs, true);

    public static ClaudeDamnReport AfterFailedCheck(ClaudeDamnReport previous, long durationMs, bool timedOut) => previous with
    {
        Checks = previous.Checks.Select(check => MarkStale(check, timedOut)).ToArray(),
        Network = previous.Network with { LastCycleDurationMs = durationMs, LastCycleTimedOut = timedOut },
        Cli = previous.Cli is { } cli ? AfterFailedCheck(cli, durationMs, timedOut) : null
    };

    public static ClaudeDamnReport AfterSingleCheckFailure(
        ClaudeDamnReport previous,
        string checkId,
        long durationMs,
        bool timedOut)
    {
        var id = checkId.Trim().ToLowerInvariant();
        if (ClaudeDamnCheckIds.IsCli(id))
            return previous with
            {
                Cli = previous.Cli is { } side
                    ? AfterSingleCheckFailure(side, ClaudeDamnCheckIds.BaseId(id), durationMs, timedOut) : null
            };
        var gatewayPolicy = previous.Network.IndependentGateway != null &&
            id is ClaudeDamnCheckIds.WfpPolicy or ClaudeDamnCheckIds.HelperService or
                ClaudeDamnCheckIds.FirewallReadiness or ClaudeDamnCheckIds.DefaultRoute or ClaudeDamnCheckIds.ProxyClient;
        var reputation = gatewayPolicy || ClaudeDamnCheckIds.IpReputationIds.Contains(id) ||
            id is ClaudeDamnCheckIds.EgressIp or ClaudeDamnCheckIds.IpConsistency;
        return previous with
        {
            Checks = previous.Checks.Select(check =>
                string.Equals(check.Id, id, StringComparison.OrdinalIgnoreCase) ||
                (reputation && ClaudeDamnCheckIds.IpReputationIds.Contains(check.Id)) ||
                (gatewayPolicy && (check.Id is ClaudeDamnCheckIds.Dns or ClaudeDamnCheckIds.DnsLeak or ClaudeDamnCheckIds.LiveRoutes ||
                    check.Evidence.GetValueOrDefault("udp_source") == "gateway-wfp"))
                    ? MarkStale(check, timedOut)
                    : check).ToArray(),
            Network = previous.Network with { LastCycleDurationMs = durationMs, LastCycleTimedOut = timedOut },
            Cli = id is ClaudeDamnCheckIds.ClaudeProcess or ClaudeDamnCheckIds.ActiveConnections
                ? previous.Cli
                : previous.Cli is { } cli ? AfterSingleCheckFailure(cli, checkId, durationMs, timedOut) : null
        };
    }

    private static CheckResult MarkStale(CheckResult check, bool timedOut)
    {
        if (check.Status == CheckStatus.Skip) return check;
        var prefix = timedOut ? TimeoutPrefix : FailedPrefix;
        return check with
        {
            Status = check.Status == CheckStatus.Fail ? CheckStatus.Fail : CheckStatus.Unknown,
            // These checks set Blocking only on failure. Losing their evidence
            // must have the same effect as a failed read during a normal check.
            Blocking = check.Blocking || check.Id is ClaudeDamnCheckIds.ActiveConnections
                or ClaudeDamnCheckIds.HelperService or ClaudeDamnCheckIds.FirewallReadiness ||
                check.Id == ClaudeDamnCheckIds.LiveRoutes && (check.Evidence.GetValueOrDefault("telemetry_enabled") == "True" ||
                    check.Evidence.GetValueOrDefault("analytics_enabled") == "True"),
            Detail = prefix + StripStalePrefix(check.Detail),
            IsCached = true,
            Evidence = new Dictionary<string, string>(check.Evidence)
            {
                ["cached"] = "true", ["stale"] = "true", ["collection_state"] = timedOut ? "timeout" : "failed"
            }
        };
    }

    private static string StripStalePrefix(string detail)
    {
        var current = detail;
        while (current.StartsWith(TimeoutPrefix, StringComparison.Ordinal) ||
               current.StartsWith(FailedPrefix, StringComparison.Ordinal))
        {
            current = current.StartsWith(TimeoutPrefix, StringComparison.Ordinal)
                ? current[TimeoutPrefix.Length..]
                : current[FailedPrefix.Length..];
        }

        return current;
    }
}
