using System.Globalization;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private Guid? _gatewaySession;

    // Match both ends in ONE established TCP table. A later disappearance, an
    // unrelated local listener or another process in the same tree proves nothing.
    internal static IReadOnlyList<TransportEndpoint> WithoutInternalPairs(
        IReadOnlyList<TransportEndpoint> tcp, IReadOnlyList<ProcessInfo> processes,
        Func<int, (string Path, string Sid)> inspect)
    {
        static bool Candidate(TransportEndpoint t) =>
            t.Protocol == "TCP" && t.LocalAddress is "127.0.0.1" or "::1" &&
            t.LocalAddress == t.RemoteAddress && t.LocalPort != t.RemotePort &&
            t.LocalPort is > 0 and <= 65535 && t.RemotePort is > 0 and <= 65535 &&
            t.LocalPort != ClaudeDamnConfig.IndependentPort && t.RemotePort != ClaudeDamnConfig.IndependentPort;

        if (!tcp.Any(Candidate)) return tcp;
        var pairs = new HashSet<TransportEndpoint>();
        var rows = tcp.Where(Candidate).ToLookup(t => (t.LocalAddress, t.LocalPort, t.RemotePort));
        var identities = new Dictionary<int, bool>();
        foreach (var group in rows)
        {
            var t = group.First();
            if (t.LocalPort >= t.RemotePort || group.Count() != 1) continue;
            var reverse = rows[(t.LocalAddress, t.RemotePort, t.LocalPort)];
            if (reverse.Count() != 1 || reverse.First().ProcessId != t.ProcessId) continue;
            if (!identities.TryGetValue(t.ProcessId, out var verified))
            {
                var owner = processes.FirstOrDefault(p => p.ProcessId == t.ProcessId);
                verified = owner != null && !string.IsNullOrWhiteSpace(owner.Path) &&
                    !string.IsNullOrWhiteSpace(owner.UserSid) && inspect(t.ProcessId) == (owner.Path, owner.UserSid);
                identities[t.ProcessId] = verified;
            }
            if (!verified) continue;
            pairs.Add(t);
            pairs.Add(reverse.First());
        }
        return pairs.Count == 0 ? tcp : tcp.Where(t => !pairs.Contains(t)).ToArray();
    }

    internal async Task<GatewayHealth> ReadGatewayHealthAsync(bool full,
        Func<string, CancellationToken, Task<JsonElement>> send, CancellationToken token)
    {
        // Ordinary light checks must not interrupt the Helper's retry backoff.
        var reply = await send(full ? "gateway-probe" : "gateway-flow", token);
        GatewayHealth? health = null;
        if (full && reply.TryGetProperty("health", out var value))
            health = value.Deserialize<GatewayHealth>();
        else if (!full && reply.TryGetProperty("flow", out var flow) && flow.ValueKind == JsonValueKind.Object)
        {
            var sample = flow.Deserialize<GatewayFlow>()!;
            if (sample.Health == null) return new(false, GatewayHealth.UpdateHelper);
            if (sample.Session != sample.Health.Session) return new(false, "网关会话已变化，请重新自检");
            health = sample.Health;
        }
        if (health == null) return new(false, "独立网关未启动或未响应，请重新启用");
        if (!full && !health.Ready && health.Rechecking && health.Session != Guid.Empty &&
            health.IsFresh(_clock.UtcNow) && GatewayHealth.SupportsRouteGuard(reply) &&
            reply.TryGetProperty("ok", out var online) && online.ValueKind == JsonValueKind.True)
        {
            // Keep the UI flow snapshot immediate. Only the policy decision waits
            // for the paused session, once, and never trusts the previous exit.
            var session = health.Session;
            reply = await send("gateway-recheck", token);
            if (!reply.TryGetProperty("health", out var updated) ||
                updated.Deserialize<GatewayHealth>() is not { } verified || verified.Session != session)
                return new(false, "网关复核期间会话已改变");
            health = verified;
        }
        if (!health.Ready) return health;
        if (health.Rechecking) return new(false, "网关复核尚未完成");
        if (!GatewayHealth.SupportsRouteGuard(reply) || health.CheckedAt == null) return new(false, GatewayHealth.UpdateHelper);
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            health.Session == Guid.Empty || !health.IsFresh(_clock.UtcNow))
            return new(false, "出口探测已过期或未通过核验，请重新自检");
        return health;
    }

    private async Task<NetworkSnapshot> CaptureIndependentAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
        bool full, CancellationToken token)
    {
        ActiveProbeRoute.Value = null;
        TimeZoneInfo.ClearCachedData();
        var currentWindowsTimezone = TimeZoneInfo.Local.Id;
        var currentLocale = CultureInfo.CurrentCulture.Name;
        var (clientLang, clientLangSource) = ReadClaudeClientLanguage();
        var helper = _helperStatusProvider is null
            ? await ClaudeDamnHelperClient.QueryStatusAsync("", false, token)
            : await _helperStatusProvider("", false, token);
        var policyAt = _clock.UtcNow;
        GatewayHealth health = new(false, "独立网关未就绪，请检查 gateway-status");
        if (helper is { HelperAlive: true, WfpState: "active", FirewallApiOk: true, FirewallPolicyEffective: true } &&
            !config.ManagedGatewayEnabled && config.WfpStrictEnabled && !config.WfpAllowLoopback &&
            !config.ClaudeRoutingEnabled && !config.BlockDesktopTelemetry)
        {
            try
            {
                health = await ReadGatewayHealthAsync(full, GatewayRequest, token);
                if (health.Ready && !health.MatchesPolicy(config))
                    health = new(false, "上游未返回符合出口策略的公网 IPv4");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "独立网关未响应或返回了无效数据"); }
        }
        ClashAuditResult? clashAudit = _lastClashAudit;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClashRules))
        {
            clashAudit = await InspectClashNullableAsync(config, token);
            RecordClashRules(clashAudit);
        }
        var reputation = await CaptureReputationAsync(config, health.Ip, full, token, health);
        // An optional provider may take several seconds. Re-read the local relay
        // after a lookup, even if it timed out, without interrupting its backoff.
        if (health.Ready && reputation is { Observation.IsCached: false })
        {
            try
            {
                var latest = await ReadGatewayHealthAsync(false, GatewayRequest, token);
                health = !latest.Ready || (latest.Session == health.Session && latest.Ip == health.Ip &&
                    latest.Country == health.Country && latest.MatchesPolicy(config))
                    ? latest : new(false, "查询期间网关会话或出口已变化，请重新检测");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "无法复核独立网关会话，请重新自检"); }
            if (!health.Ready) reputation = null;
        }
        var now = _clock.UtcNow;
        if (health.Ready && !health.IsFresh(now))
        {
            health = new(false, "出口探测已过期，请重新自检");
            reputation = null;
        }
        // Only publish a new reading after both the upstream and relay have
        // confirmed the same exit. A cancelled cycle must leave no new cache entry.
        token.ThrowIfCancellationRequested();
        if (reputation is { Record: { } verified, Observation.IsCached: false })
            _ipReputationService.StoreVerified(reputation.Ip, reputation.Settings, verified);
        _lastReputation = reputation;
        var previousExitIp = _lastPreviousExitIp;
        var ipDrift48h = _lastIpDrift48h;
        if (full && health.Ready && !config.IsCheckDisabled(ClaudeDamnCheckIds.IpConsistency) &&
            !string.IsNullOrWhiteSpace(health.Ip))
        {
            (previousExitIp, ipDrift48h) = _ipHistoryStore.RecordAndInspect(health.Ip, DateTimeOffset.UtcNow);
            _lastPreviousExitIp = previousExitIp;
            _lastIpDrift48h = ipDrift48h;
        }
        var exitIanaTimezone = CountryDefaults.GetDefaultIanaTimezone(health.Country) ?? string.Empty;
        var exitWindowsTimezone = WindowsTimezoneMapper.TryMap(exitIanaTimezone, out var mappedTimezone)
            ? mappedTimezone : string.Empty;
        var changed = health.Session != _gatewaySession;
        _gatewaySession = health.Session;
        var table = _nativeEvidence.CaptureConnections(processes, now);
        var endpointCount = table.Tcp.Count;
        if (table.Observation.Succeeded)
            table = table with { Tcp = WithoutInternalPairs(table.Tcp, processes, ProcessSnapshot.InspectProcess) };
        var observations = new Dictionary<string, CollectionObservation>
        {
            [ClaudeDamnCheckIds.ClaudeProcess] = new(true, now),
            [ClaudeDamnCheckIds.Locale] = new(true, now),
            [ClaudeDamnCheckIds.ProxyClient] = new(health.Ready, now),
            [ClaudeDamnCheckIds.DefaultRoute] = new(health.Ready, now),
            [ClaudeDamnCheckIds.WfpPolicy] = new(helper is { HelperAlive: true, WfpState: "active" }, policyAt),
            [ClaudeDamnCheckIds.HelperService] = new(helper?.HelperAlive == true, policyAt),
            [ClaudeDamnCheckIds.FirewallReadiness] = new(helper is { FirewallApiOk: true, FirewallPolicyEffective: true }, policyAt),
            [ClaudeDamnCheckIds.ActiveConnections] = table.Observation,
            [ClaudeDamnCheckIds.EgressIp] = new(health.Ready, health.CheckedAt ?? now, IsCached: health.Ready && !full)
        };
        observations[ClaudeDamnCheckIds.IpConsistency] = new(health.Ready && !string.IsNullOrWhiteSpace(health.Ip),
            health.CheckedAt ?? now, health.Ready ? "已记录独立网关出口 IP" : health.Detail);
        observations[ClaudeDamnCheckIds.Timezone] = new(!string.IsNullOrWhiteSpace(exitWindowsTimezone), now,
            string.IsNullOrWhiteSpace(exitWindowsTimezone) ? "无法根据网关出口国家推断时区" : "根据网关出口国家推断");
        // Independent mode has no system TUN or browser ICE session. Keep
        // these diagnostic rows explicit instead of silently dropping them.
        observations[ClaudeDamnCheckIds.Ipv6] = new(true, policyAt,
            "独立网关仅转发已授权 TCP，Claude 的 IPv6 直连由 WFP 阻断");
        observations[ClaudeDamnCheckIds.WebRtc] = new(true, policyAt,
            "独立网关模式不采集浏览器 ICE/STUN，未将其当作通过");
        observations[ClaudeDamnCheckIds.ClientLanguage] = new(!string.IsNullOrWhiteSpace(clientLang), now,
            string.IsNullOrWhiteSpace(clientLang) ? "未读取 Claude config.json 的 locale" : clientLangSource);
        observations[ClaudeDamnCheckIds.Asn] = new(false, now,
            "独立网关健康探针未提供 ASN，未为此项发起系统直连查询");
        RecordReputation(observations, reputation?.Observation);
        observations[ClaudeDamnCheckIds.TcpOnlyPolicy] = config.TcpOnlyEnabled
            ? new(helper is { HelperAlive: true, TcpOnlyState: "active" or "off" or "stale" or "invalid" }, policyAt)
            : observations[ClaudeDamnCheckIds.WfpPolicy];
        if (!config.IsCheckDisabled(ClaudeDamnCheckIds.Dns) && health is { Ready: true, Domain: { } domain })
            observations[ClaudeDamnCheckIds.Dns] = new(domain.Responded, domain.CheckedAt, domain.Error, IsCached: !full);
        return new("", "", "127.0.0.1", "", health.Ip, health.Country, "", "", [], [],
            table.Tcp.Select(t => $"{t.RemoteAddress}:{t.RemotePort}").ToArray(), false, new Dictionary<string,string>(),
            ProxyClientName: "Claude 独立网关", ProxyClientAlive: health.Ready, ProxyClientDetail: health.Detail,
            ProxyPathSkipped: !health.Ready, LocalPolicyPending: !health.Ready, Ipv4ProbeDetail: health.Detail,
            ExitIpSource: "SOCKS5 上游探测", CurrentLocale: currentLocale,
            ExitTimezone: exitIanaTimezone, ExitWindowsTimezone: exitWindowsTimezone,
            CurrentWindowsTimezone: currentWindowsTimezone,
            Ipv6ProbeDetail: "独立网关仅转发已授权 TCP，Claude 的 IPv6 直连由 WFP 阻断",
            ClientLanguage: clientLang, ClientLanguageSource: clientLangSource,
            AsnDetail: "独立网关健康探针未提供 ASN，未为此项发起系统直连查询",
            ClashMode: clashAudit?.Mode ?? string.Empty,
            ClashRulesStatus: clashAudit?.Status ?? string.Empty,
            ClashRulesDetail: clashAudit?.Detail ?? string.Empty,
            ClashRulesLoaded: clashAudit?.PinnedRulesLoaded,
            ExpectedLocale: config.ExpectedLocale ?? CountryDefaults.GetExpectedLocale(config.ExpectedExitCountry ?? health.Country),
            WfpPolicyState: helper?.WfpState ?? "unavailable", WfpPolicyDetail: helper?.WfpDetail ?? "",
            HelperAlive: helper?.HelperAlive == true, HelperDetail: helper?.HelperDetail ?? "",
            FirewallApiOk: helper?.FirewallApiOk == true, FirewallPolicyEffective: helper?.FirewallPolicyEffective,
            FirewallDetail: helper?.FirewallDetail ?? "", FirewallActiveRuleCount: helper?.FirewallActiveRuleCount ?? 0,
            TcpOnlyState: helper?.TcpOnlyState, TcpOnlyDetail: helper?.TcpOnlyDetail ?? "",
            IpReputation: reputation?.Record, IpReputationError: reputation?.Observation.Error ??
                (health.Ready ? "" : "独立网关出口未通过核验，已跳过 IP 信誉查询"),
            IpDriftCount48h: ipDrift48h, PreviousExitIp: previousExitIp,
            Observations: observations, TcpEndpoints: table.Tcp, UdpEndpoints: table.Udp, CapturedAt: now,
            ContextChanged: changed, IndependentGateway: health, InternalSocketPairs: (endpointCount - table.Tcp.Count) / 2);
    }
}
