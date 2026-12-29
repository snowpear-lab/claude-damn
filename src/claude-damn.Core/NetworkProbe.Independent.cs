using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private Guid? _gatewaySession;
    private sealed record GatewayTimezone(Guid Session, string Ip, string Country, TimezoneResolution? Zone,
        CollectionObservation Observation);
    private GatewayTimezone? _gatewayTimezone;

    private async Task<GatewayTimezone?> CaptureGatewayTimezoneAsync(ClaudeDamnConfig config, GatewayHealth health,
        bool full, CancellationToken token)
    {
        var now = _clock.UtcNow;
        if (!config.SyncExitTimezone || !health.Ready || !health.IsFresh(now))
            return _gatewayTimezone = null;

        // A node switch need not change the relay session. Never reuse an answer across exits or outages.
        if (!full && _gatewayTimezone is { } last && last.Session == health.Session &&
            last.Ip == health.Ip && last.Country == health.Country && now >= last.Observation.ObservedAt &&
            now - last.Observation.ObservedAt < TimeSpan.FromMinutes(last.Zone == null ? 1 : 30))
            return last with { Observation = last.Observation with { IsCached = true } };

        _gatewayTimezone = null;
        CheckSteps.Enter("gateway-timezone");
        var zone = await LookupGatewayTimezoneAsync(health, token);
        return new(health.Session, health.Ip, health.Country, zone,
            new(zone != null, _clock.UtcNow, zone == null ? "未能核实网关出口 IP 对应的时区，保留当前时区" : ""));
    }

    private async Task<TimezoneResolution?> LookupGatewayTimezoneAsync(GatewayHealth health, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var upstream = await VerifiedUpstreamAsync(health, timeout.Token);
            if (upstream == null) return null;
            using var client = GatewayProbeClient(upstream);
            var zone = await new ExitTimezoneResolver(client).ResolveAsync(health.Ip, health.Country, timeout.Token);
            return zone != null && await VerifiedUpstreamAsync(health, timeout.Token) == upstream ? zone : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or ArgumentException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    // Match both ends in ONE established TCP table. Both owners must be verified members of the
    // Claude tree, whose own outbound connections stay checked. A later disappearance or a
    // listener outside the tree proves nothing.
    internal static IReadOnlyList<TransportEndpoint> WithoutInternalPairs(
        IReadOnlyList<TransportEndpoint> tcp, IReadOnlyList<ProcessInfo> processes,
        Func<int, (string Path, string Sid)> inspect)
    {
        static bool Candidate(TransportEndpoint t) =>
            t.Protocol == "TCP" && t.IsLocal && t.LocalAddress == t.RemoteAddress && t.LocalPort != t.RemotePort &&
            t.LocalPort is > 0 and <= 65535 && t.RemotePort is > 0 and <= 65535 &&
            t.LocalPort != ClaudeDamnConfig.IndependentPort && t.RemotePort != ClaudeDamnConfig.IndependentPort;

        if (!tcp.Any(Candidate)) return tcp;
        var pairs = new HashSet<TransportEndpoint>();
        var rows = tcp.Where(Candidate).ToLookup(t => (t.LocalAddress, t.LocalPort, t.RemotePort));
        var identities = new Dictionary<int, bool>();
        bool Verified(int processId)
        {
            if (identities.TryGetValue(processId, out var known)) return known;
            var owner = processes.FirstOrDefault(p => p.ProcessId == processId);
            return identities[processId] = owner != null && !string.IsNullOrWhiteSpace(owner.Path) &&
                !string.IsNullOrWhiteSpace(owner.UserSid) && inspect(processId) == (owner.Path, owner.UserSid);
        }
        foreach (var group in rows)
        {
            var t = group.First();
            if (t.LocalPort >= t.RemotePort || group.Count() != 1) continue;
            var reverse = rows[(t.LocalAddress, t.RemotePort, t.LocalPort)];
            if (reverse.Count() != 1 || !Verified(t.ProcessId) || !Verified(reverse.First().ProcessId)) continue;
            pairs.Add(t);
            pairs.Add(reverse.First());
        }
        return pairs.Count == 0 ? tcp : tcp.Where(t => !pairs.Contains(t)).ToArray();
    }

    // Leaves the connections that Claude itself makes, and names their peers. A program on this PC that connects
    // to a service Claude runs, such as a browser on a test page, is not Claude going out.
    // Only a program proven to be outside the tree gets a name. A peer that has exited, or that Claude
    // started after the tree was read, stays unnamed so the engine can look again before blocking.
    internal static IReadOnlyList<TransportEndpoint> WithPeerNames(
        IReadOnlyList<TransportEndpoint> tcp, IReadOnlyList<ProcessInfo> processes,
        Func<IReadOnlyList<TransportEndpoint>, IReadOnlyDictionary<TransportEndpoint, int>> findPeers,
        Func<IReadOnlyList<RawProcessEntry>> readProcesses, Func<RawProcessEntry, bool>? isOpened = null,
        Func<RawProcessEntry, bool>? isKeyAgent = null, Func<RawProcessEntry, bool>? isLeftover = null)
    {
        tcp = tcp.Where(t => !(t.Accepted && t.IsLocal || t.IsLanVisit)).ToArray();
        var local = tcp.Where(t => t.IsLocal && !t.UsesGateway).ToArray();
        if (local.Length == 0) return tcp;
        var peers = findPeers(local);
        var running = readProcesses().DistinctBy(p => p.ProcessId).ToDictionary(p => p.ProcessId);
        var tree = processes.Select(p => p.ProcessId).ToHashSet();

        // A window program opened from Claude may serve a debugging port. Its
        // console children (for example a proxy core) are still external peers.
        string? OutsideName(RawProcessEntry peer)
        {
            var chain = new List<RawProcessEntry>();
            var seen = new HashSet<int>();
            // A listed parent counts even after it exits: its child may be newer than the tree.
            for (var at = peer.ProcessId; seen.Add(at); )
            {
                if (tree.Contains(at))
                {
                    if (chain.Count == 0 || isOpened == null) return "";
                    if (isOpened(peer)) return null;
                    return chain.Skip(1).Any(isOpened) ? peer.Name : "";
                }
                if (!running.TryGetValue(at, out var entry)) break;
                chain.Add(entry);
                at = entry.ParentProcessId;
            }
            // Left behind by Claude after the tree was read, so the next reading lists it.
            return chain.Count > 0 && isLeftover?.Invoke(chain[^1]) == true ? "" : peer.Name;
        }

        var names = new Dictionary<int, string?>();
        var result = new List<TransportEndpoint>(tcp.Count);
        foreach (var t in tcp)
        {
            if (!peers.TryGetValue(t, out var id) || !running.TryGetValue(id, out var peer))
            {
                result.Add(t);
                continue;
            }
            if (!names.TryGetValue(id, out var name))
                names[id] = name = isKeyAgent?.Invoke(peer) == true ? null : OutsideName(peer);
            if (name != null) result.Add(t with { PeerName = name });
        }
        return result;
    }

    public (ConnectionTableEvidence Table, int InternalPairs) CaptureConnections(
        IReadOnlyList<ProcessInfo> processes, DateTimeOffset now)
    {
        var table = _nativeEvidence.CaptureConnections(processes, now);
        if (!table.Observation.Succeeded) return (table, 0);
        var tcp = WithoutInternalPairs(table.Tcp, processes, ProcessSnapshot.InspectProcess);
        var isWindowProgram = ProcessSnapshot.CreateWindowProgramLookup();
        var leftovers = ClaudeLeftovers.Create();
        var named = WithPeerNames(tcp, processes, _nativeEvidence.FindLoopbackPeers, ProcessSnapshot.ReadRawEntries,
            peer => WindowsProcessInspector.IsOpenedProgram(peer.Name, ProcessSnapshot.InspectProcess(peer.ProcessId).Path,
                isWindowProgram),
            peer => ClaudeGit.IsKeyAgent(peer.Name, () => ProcessSnapshot.InspectProcess(peer.ProcessId).Path),
            peer => leftovers.StartedBy(peer.ProcessId).Length > 0);
        return (table with { Tcp = named }, (table.Tcp.Count - tcp.Count) / 2);
    }

    internal async Task<GatewayHealth> ReadGatewayHealthAsync(bool full,
        Func<string, CancellationToken, Task<JsonElement>> send, CancellationToken token)
    {
        // Ordinary light checks must not interrupt the Helper's retry backoff.
        CheckSteps.Enter("gateway");
        var reply = await send(full ? "gateway-probe" : "gateway-flow", token);
        GatewayHealth? health = null;
        if (full && reply.TryGetProperty("health", out var value))
            health = value.Deserialize<GatewayHealth>();
        else if (!full && reply.TryGetProperty("flow", out var flow) && flow.ValueKind == JsonValueKind.Object)
        {
            var sample = flow.Deserialize<GatewayFlow>()!;
            if (sample.Health == null) return new(false, GatewayHealth.UpdateHelper);
            if (sample.Session != sample.Health.Session) return new(false, "网关会话已变化，请执行完整检查");
            health = sample.Health;
        }
        if (health == null) return new(false, "独立网关未启动或未响应，请重新启用");
        // The PC slept since the last probe. The helper pauses forwarding for such a reading and probes again.
        var expired = health.Ready && health.IsExpired(_clock.UtcNow);
        if (!full && (expired || !health.Ready && health.Rechecking && health.IsFresh(_clock.UtcNow)) &&
            health.Session != Guid.Empty && GatewayHealth.SupportsRouteGuard(reply) &&
            reply.TryGetProperty("ok", out var online) && online.ValueKind == JsonValueKind.True)
        {
            // Keep the UI flow snapshot immediate. Only the policy decision waits
            // for the paused session, once, and never trusts the previous exit.
            var session = health.Session;
            CheckSteps.Enter("gateway-recheck");
            reply = await send("gateway-recheck", token);
            const string changed = "网关复核期间会话已改变";
            if (!reply.TryGetProperty("health", out var updated) ||
                updated.Deserialize<GatewayHealth>() is not { } verified) return new(false, changed);
            // Clash was switched again meanwhile. The next poll reads the new session from the start.
            // An expired reading always ends its session, so there the new one is the answer.
            if (!expired && verified.Ready && verified.Session != session)
                return new(false, changed, CheckedAt: verified.CheckedAt) { Recoverable = true };
            health = verified;
        }
        if (!health.Ready) return health;
        if (health.Rechecking) return new(false, "网关复核尚未完成");
        if (!GatewayHealth.SupportsRouteGuard(reply) || health.CheckedAt == null) return new(false, GatewayHealth.UpdateHelper);
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            health.Session == Guid.Empty || !health.IsFresh(_clock.UtcNow))
            return new(false, "出口探测已过期或未通过核验，请执行完整检查");
        return health;
    }

    private async Task<NetworkSnapshot> CaptureIndependentAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
        bool full, CancellationToken token)
    {
        ActiveProbeRoute.Value = null;
        CheckSteps.Enter("windows-settings");
        TimeZoneInfo.ClearCachedData();
        var currentWindowsTimezone = TimeZoneInfo.Local.Id;
        var currentLocale = UserLocale();
        var (clientLang, clientLangSource) = ReadClaudeClientLanguage();
        CheckSteps.Enter("helper");
        var helper = _helperStatusProvider is null
            ? await ClaudeDamnHelperClient.QueryStatusAsync("", false, token)
            : await _helperStatusProvider("", false, token);
        var policyAt = _clock.UtcNow;
        GatewayHealth health = new(false, "独立网关未就绪，请检查 gateway-status");
        if (helper is { HelperAlive: true, WfpState: "active", FirewallApiOk: true, FirewallPolicyEffective: true } &&
            !config.ManagedGatewayEnabled && config.WfpStrictEnabled && !config.WfpAllowLoopback &&
            !config.ClaudeRoutingEnabled)
        {
            try
            {
                health = await ReadGatewayHealthAsync(full, GatewayRequest, token);
                if (health.Ready && !GatewayTools.Ready(health, config))
                    health = health with { Ready = false, Detail = GatewayTools.NotBound, Ip = "" };
                if (health.Ready && !health.MatchesPolicy(config))
                    health = health with { Ready = false, Detail = health.ExitPolicyError(config) };
                else if (health.Ready && config.ExitIpAllowlistEnabled && !health.SupportsExitIpAllowlist)
                    health = health with { Ready = false, Detail = "管理员助手不支持出口 IP 白名单，请更新并重启助手" };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "独立网关未响应或返回了无效数据"); }
        }
        ClashAuditResult? clashAudit = _lastClashAudit;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClashRules))
        {
            CheckSteps.Enter("clash");
            clashAudit = await InspectClashNullableAsync(config, token);
            RecordClashRules(clashAudit);
        }
        var timezone = await CaptureGatewayTimezoneAsync(config, health, full, token);
        CheckSteps.Enter("reputation");
        var reputation = await CaptureReputationAsync(config, health.Ip, token, health);
        // An optional provider may take several seconds. Re-read the local relay
        // after a lookup, even if it timed out, without interrupting its backoff.
        if (health.Ready && (reputation is { Observation.IsCached: false } || timezone is { Observation.IsCached: false }))
        {
            try
            {
                var latest = await ReadGatewayHealthAsync(false, GatewayRequest, token);
                health = !latest.Ready || (GatewayTools.Ready(latest, config) && latest.Session == health.Session && latest.Ip == health.Ip &&
                    latest.Country == health.Country && latest.MatchesPolicy(config) &&
                    (!config.ExitIpAllowlistEnabled || latest.SupportsExitIpAllowlist))
                    ? latest : new(false, "查询期间网关会话或出口已变化，请重新检测");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "无法复核独立网关会话，请执行完整检查"); }
            if (!health.Ready) reputation = null;
        }
        var now = _clock.UtcNow;
        if (health.Ready && !health.IsFresh(now))
        {
            health = new(false, "出口探测已过期，请执行完整检查");
            reputation = null;
        }
        // Only publish a new reading after both the upstream and relay have
        // confirmed the same exit. A cancelled cycle must leave no new cache entry.
        token.ThrowIfCancellationRequested();
        if (reputation is { Record: { } verified, Observation.IsCached: false })
            _ipReputationService.StoreVerified(reputation.Ip, reputation.Settings, verified);
        _lastReputation = reputation;
        if (!health.Ready) timezone = null;
        _gatewayTimezone = timezone;
        var changed = health.Session != _gatewaySession;
        _gatewaySession = health.Session;
        CheckSteps.Enter("tcp-table");
        var (table, internalPairs) = CaptureConnections(processes, now);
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
            health.CheckedAt ?? now, health.Ready ? "" : health.Detail, IsCached: !full);
        observations[ClaudeDamnCheckIds.Timezone] = timezone?.Observation ?? new(false, now, health.Detail);
        // Independent mode has no system TUN or browser ICE session. Keep
        // these diagnostic rows explicit instead of silently dropping them.
        observations[ClaudeDamnCheckIds.Ipv6] = new(true, policyAt,
            "独立网关仅转发已授权 TCP，Claude 的 IPv6 直连由 WFP 阻断");
        // WebRTC is judged by the WFP readback, so it shares that observation.
        observations[ClaudeDamnCheckIds.WebRtc] = observations[ClaudeDamnCheckIds.WfpPolicy];
        observations[ClaudeDamnCheckIds.ClientLanguage] = new(!string.IsNullOrWhiteSpace(clientLang), now,
            string.IsNullOrWhiteSpace(clientLang) ? "未读取 Claude config.json 的 locale" : clientLangSource);
        var owners = reputation?.Record?.Sources?.Where(s => !string.IsNullOrEmpty(s.Asn)).ToArray() ?? [];
        var networks = owners.Select(s => s.Asn!.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
            ? s.Asn : "AS" + s.Asn).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var types = owners.Select(s => s.NetworkType).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var asnDetail = owners.Length == 0 ? "当前网关信誉数据未提供 ASN，未发起系统直连查询"
            : string.Join(" · ", owners.Select(s => $"{s.Name} {s.Asn} {s.NetworkType ?? "类型未知"}"));
        observations[ClaudeDamnCheckIds.Asn] = owners.Length > 0 ? reputation!.Observation : new(false, now, asnDetail);
        RecordReputation(observations, reputation?.Observation);
        observations[ClaudeDamnCheckIds.TcpOnlyPolicy] = config.TcpOnlyEnabled
            ? new(helper is { HelperAlive: true, TcpOnlyState: "active" or "off" or "stale" or "invalid" }, policyAt)
            : observations[ClaudeDamnCheckIds.WfpPolicy];
        if (!config.IsCheckDisabled(ClaudeDamnCheckIds.Dns) && health is { Ready: true, Domain: { } domain })
            observations[ClaudeDamnCheckIds.Dns] = new(domain.Responded, domain.CheckedAt, domain.Error, IsCached: !full);
        if (health is { Ready: true, Dns: { } dns })
            observations[ClaudeDamnCheckIds.DnsLeak] = new(dns.Listening || dns.Lookups.Count > 0, now, dns.Error);
        return new("", "", "127.0.0.1", "", health.Ip, health.Country, "", "", [], [],
            table.Tcp.Select(t => $"{t.RemoteAddress}:{t.RemotePort}").ToArray(), false, new Dictionary<string,string>(),
            ProxyClientName: "Claude 独立网关", ProxyClientAlive: health.Ready, ProxyClientDetail: health.Detail,
            ProxyPathSkipped: !health.Ready, LocalPolicyPending: !health.Ready, Ipv4ProbeDetail: health.Detail,
            ExitIpSource: "SOCKS5 上游探测", CurrentLocale: currentLocale,
            ExitTimezone: timezone?.Zone?.IanaId ?? "", ExitWindowsTimezone: timezone?.Zone?.WindowsId ?? "",
            CurrentWindowsTimezone: currentWindowsTimezone,
            Ipv6ProbeDetail: "独立网关仅转发已授权 TCP，Claude 的 IPv6 直连由 WFP 阻断",
            ClientLanguage: clientLang, ClientLanguageSource: clientLangSource,
            AsnOrg: string.Join(" / ", networks), AsnType: string.Join(" / ", types), AsnDetail: asnDetail,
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
            IpReputation: reputation?.Record, IpReputationError: reputation?.Observation.Error ?? "",
            Observations: observations, TcpEndpoints: table.Tcp, UdpEndpoints: table.Udp, CapturedAt: now,
            ContextChanged: changed, IndependentGateway: health, InternalSocketPairs: internalPairs,
            CliProtectionIssue: helper?.CliProtectionIssue ??
                (config.GatewayT3Only && helper?.T3OnlyBound != true ? GatewayHealth.T3BindingMissing : null),
            CliRelayBlocked: helper?.CliRelayBlocked == true,
            DesktopRelayBlocked: helper?.DesktopRelayBlocked == true,
            T3SettingsVerified: config.GatewayT3Only ?
                T3CodeLauncher.HasDedicatedCopy() && T3CodeLauncher.CheckProviders(config.DisableCliTelemetry, true).Count == 0 : null);
    }
}
