using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private readonly NativeNetworkEvidence _nativeEvidence;
    private readonly IClaudeDamnClock _clock;
    private readonly Dictionary<string, CollectionObservation> _observations = new(StringComparer.OrdinalIgnoreCase);
    private string _networkContext = "";
    private bool _contextChanged;
    private DateTimeOffset _cycleStartedAt;
    private IReadOnlyList<string> _connections = Array.Empty<string>();
    private IReadOnlyList<TransportEndpoint> _udpEndpoints = Array.Empty<TransportEndpoint>();
    private IReadOnlyList<TransportEndpoint> _tcpEndpoints = Array.Empty<TransportEndpoint>();
    private LiveRouteAudit? _liveRoutes;
    private IReadOnlyList<ClaudeRouteRow>? _lastRoutingRows;

    private async Task CheckLiveRoutesAsync(ClaudeDamnConfig config, string client, CancellationToken token)
    {
        _liveRoutes = await ClashInspector.AuditLiveAsync(config, _tcpEndpoints, token, client);
        if (_liveRoutes is not null && _observations[ClaudeDamnCheckIds.ActiveConnections].Succeeded == false)
            _liveRoutes = _liveRoutes with
            {
                Collected = false, Required = _liveRoutes.Required || config.BlockDesktopTelemetry,
                Issue = "进程端点表采集失败，无法确认上报连接"
            };
        if (_liveRoutes is not null)
            MarkObserved(ClaudeDamnCheckIds.LiveRoutes, _liveRoutes.Collected, _liveRoutes.Issue);
    }

    private IReadOnlyList<string> _publicIpv6Routes = Array.Empty<string>();
    private IReadOnlyList<string> _lastProbeDestinations = Array.Empty<string>();
    private bool _adapterHasIpv6Route;
    private ProbeRouteContext? _routeContext;
    private static readonly AsyncLocal<ProbeRouteContext?> ActiveProbeRoute = new();

    /// <summary>A device in the local network, or one reached through Tailscale and similar (100.64.0.0/10).</summary>
    internal static bool IsNearby(IPAddress address)
    {
        if (!ShouldRequireTunRoute(address)) return true;
        var bytes = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
    }

    internal static bool ShouldRequireTunRoute(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            if (bytes[0] == 0) return false;
            if (bytes[0] == 10) return false;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;
            if (bytes[0] == 192 && bytes[1] == 168) return false;
            if (bytes[0] == 169 && bytes[1] == 254) return false;
            if (bytes[0] >= 224) return false;
            return true;
        }

        if (address.Equals(IPAddress.IPv6None) || address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal)
            return false;
        if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 ULA
        return true;
    }

    internal static bool HasAdapterPublicIpv6Route(bool hasNonLinkLocalIpv6Address, bool hasIpv6Gateway,
        int ipv6Index, IReadOnlyList<NativeRoute> routes)
    {
        if (!hasNonLinkLocalIpv6Address) return false;
        if (hasIpv6Gateway) return true;
        return ipv6Index > 0 && routes.Any(route =>
            route.InterfaceIndex == ipv6Index &&
            route.Prefix.AddressFamily == AddressFamily.InterNetworkV6 &&
            IsPublicOrNat64Ipv6Prefix(route.Prefix.GetAddressBytes(), route.PrefixLength));
    }

    internal sealed record ProbeRouteContext(NativeNetworkEvidence Native, int Ipv4Index, int Ipv6Index,
        bool LocalSystemProxy, List<DestinationRoute> Results)
    {
        public void Validate(IPAddress address, bool systemProxy)
        {
            if (systemProxy && LocalSystemProxy && IPAddress.IsLoopback(address)) return;
            var result = Native.InspectRoute(address,
                address.AddressFamily == AddressFamily.InterNetwork ? Ipv4Index : Ipv6Index);
            lock (Results) Results.Add(result);
            if (!result.Matches) throw new ProbeRouteException("具体目标最佳路由不经已识别 TUN，已在发送前拒绝连接");
        }
    }

    private void PrepareEvidence(NetworkInterface? adapter, IReadOnlyList<ProcessInfo> processes, ClaudeDamnConfig config,
        bool refreshDestinations = false)
    {
        _cycleStartedAt = _clock.UtcNow;
        var routeTable = _nativeEvidence.CaptureRoutes(_cycleStartedAt);
        var proxy = DetectSystemProxy();
        var state = NetworkInterface.GetAllNetworkInterfaces().Select(nic =>
            nic.Id + ":" + nic.OperationalStatus + ":" + GetIpv4InterfaceIndex(nic) + ":" + GetIpv6InterfaceIndex(nic) + ":" +
            string.Join(",", nic.GetIPProperties().UnicastAddresses.Select(address => address.Address.ToString())) + ":" +
            string.Join(",", nic.GetIPProperties().DnsAddresses.Select(address => address.ToString())));
        var context = NativeNetworkEvidence.ContextKey(state.Append(adapter?.Id ?? ""), routeTable,
            proxy + JsonSerializer.Serialize(config));
        _contextChanged = !string.Equals(_networkContext, context, StringComparison.Ordinal);
        if (_contextChanged) InvalidateCachedEvidence();
        if (refreshDestinations) _lastProbeDestinations = Array.Empty<string>();
        _networkContext = context;
        foreach (var key in _observations.Keys.ToArray())
            _observations[key] = _observations[key] with { IsCached = true };
        foreach (var id in new[] { ClaudeDamnCheckIds.ClaudeProcess, ClaudeDamnCheckIds.ProxyClient,
                     ClaudeDamnCheckIds.VpnAdapter, ClaudeDamnCheckIds.Locale, ClaudeDamnCheckIds.ClientLanguage })
            MarkObserved(id, true);

        _liveRoutes = null;
        _observations.Remove(ClaudeDamnCheckIds.LiveRoutes);
        var connections = _nativeEvidence.CaptureConnections(processes, _cycleStartedAt);
        _observations[ClaudeDamnCheckIds.ActiveConnections] = connections.Observation;
        _observations[ClaudeDamnCheckIds.Ipv6] = routeTable.Observation;
        _udpEndpoints = connections.Udp;
        _tcpEndpoints = connections.Tcp;
        _connections = connections.Tcp.Select(endpoint =>
            $"{endpoint.ProcessId} [{endpoint.RemoteAddress}]:{endpoint.RemotePort}").ToArray();
        var ipv4Index = adapter is null ? -1 : GetIpv4InterfaceIndex(adapter);
        var ipv6Index = adapter is null ? -1 : GetIpv6InterfaceIndex(adapter);
        _adapterHasIpv6Route = HasIpv6Route(adapter, ipv6Index, routeTable.Routes);
        var ipv6Names = NetworkInterface.GetAllNetworkInterfaces()
            .GroupBy(GetIpv6InterfaceIndex).ToDictionary(group => group.Key, group => group.First().Name);
        _publicIpv6Routes = routeTable.Routes.Where(route =>
                route.Prefix.AddressFamily == AddressFamily.InterNetworkV6 && route.InterfaceIndex != ipv6Index &&
                IsPublicOrNat64Ipv6Prefix(route.Prefix.GetAddressBytes(), route.PrefixLength))
            .Select(route => ipv6Names.GetValueOrDefault(route.InterfaceIndex, $"ifIndex={route.InterfaceIndex}"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _routeContext = new(_nativeEvidence, ipv4Index, ipv6Index, proxy.Configured, new());
        ActiveProbeRoute.Value = _routeContext;
        var activeDestinations = connections.Tcp.Select(endpoint => endpoint.RemoteAddress);
        var cachedDestinations = _lastProbeDestinations.Where(destination => _adapterHasIpv6Route || !destination.Contains(':'));
        foreach (var destination in new[] { "1.1.1.1", "8.8.8.8" }.Concat(activeDestinations).Concat(cachedDestinations).Distinct())
        {
            if (!IPAddress.TryParse(destination, out var address) || !ShouldRequireTunRoute(address)) continue;
            _routeContext.Results.Add(_nativeEvidence.InspectRoute(address,
                address.AddressFamily == AddressFamily.InterNetwork ? ipv4Index : ipv6Index));
        }
        _observations[ClaudeDamnCheckIds.DefaultRoute] = routeTable.Observation;
    }

    private bool EgressRefreshDue() => EvidenceFreshness.NeedsEgressRefresh(_clock.UtcNow,
        _observations.GetValueOrDefault(ClaudeDamnCheckIds.EgressIp), _lastIpv4Trace.Ip);

    private void InvalidateCachedEvidence()
    {
        _httpsCooldown.Reset();
        _lastIpv4Trace = TraceResolution.Empty;
        _lastTunDirectTrace = TraceResolution.Empty;
        _lastIpv6Trace = TraceResolution.Empty;
        _lastTimezone = null;
        _gatewayTimezone = null;
        _lastStunResults = Array.Empty<StunResult>();
        _lastResolvedClaudeIps = Array.Empty<string>();
        _lastDnsDetail = "尚未采集";
        _lastClaudeHttps = new(new Dictionary<string, string>(), null);
        _lastAsn = ("", "", "尚未采集");
        _lastClashAudit = null;
        _lastRoutingRows = null;
        _lastReputation = null;
        _lastProbeDestinations = Array.Empty<string>();
        _observations.Clear();
        _networkContext = "";
    }

    private void MarkObserved(string id, bool succeeded, string error = "")
    {
        _observations[id] = new(succeeded, _clock.UtcNow, succeeded ? "" : error);
    }

    private void RecordTimezone(TimezoneResolution? result)
    {
        _lastTimezone = result;
        MarkObserved(ClaudeDamnCheckIds.Timezone, !string.IsNullOrWhiteSpace(result?.WindowsId), "无法根据当前出口解析时区");
    }

    private void RecordClashRules(ClashAuditResult? result)
    {
        _lastClashAudit = result;
        MarkObserved(ClaudeDamnCheckIds.ClashRules, result?.PinnedRulesLoaded.HasValue == true,
            result?.Detail ?? "未取得 Clash 路由状态");
    }

    private void RecordAsn((string Org, string Type, string Detail) result)
    {
        _lastAsn = result;
        MarkObserved(ClaudeDamnCheckIds.Asn, !string.IsNullOrWhiteSpace(result.Org), result.Detail);
    }

    private void MarkHelperEvidence(HelperStatusSnapshot helper)
    {
        MarkObserved(ClaudeDamnCheckIds.HelperService, helper.HelperAlive, helper.HelperDetail);
        MarkObserved(ClaudeDamnCheckIds.WfpPolicy, helper.HelperAlive && helper.WfpState is not (null or "unknown" or "unavailable"), helper.WfpDetail ?? "");
        MarkObserved(ClaudeDamnCheckIds.FirewallReadiness, helper.FirewallApiOk && helper.FirewallPolicyEffective is not null, helper.FirewallDetail);
        MarkObserved(ClaudeDamnCheckIds.TcpOnlyPolicy, helper.TcpOnlyState is "active" or "off" or "stale" or "invalid", helper.TcpOnlyDetail);
    }

    private static bool ValidIpv6Observation(TraceResolution trace) => !string.IsNullOrWhiteSpace(trace.Ip) ||
        trace.Detail.Contains("返回的地址不是 IPv6", StringComparison.OrdinalIgnoreCase);

    private NetworkSnapshot CompleteEvidence(NetworkSnapshot snapshot)
    {
        var observations = new Dictionary<string, CollectionObservation>(_observations);
        if (snapshot.HasIpv6 && _publicIpv6Routes.Count == 0 &&
            _observations.TryGetValue(ClaudeDamnCheckIds.Ipv6, out var routeObservation))
        {
            var exitObservation6 = _observations.GetValueOrDefault("ipv6-egress");
            observations[ClaudeDamnCheckIds.Ipv6] = new(routeObservation.Succeeded && exitObservation6?.Succeeded == true,
                exitObservation6 is not null && exitObservation6.ObservedAt < routeObservation.ObservedAt
                    ? exitObservation6.ObservedAt : routeObservation.ObservedAt,
                !routeObservation.Succeeded ? routeObservation.Error : exitObservation6?.Error ?? "缺少 IPv6 出口证据",
                exitObservation6?.IsCached == true);
        }
        if (_observations.TryGetValue(ClaudeDamnCheckIds.EgressIp, out var exitObservation))
            observations[ClaudeDamnCheckIds.IpConsistency] = exitObservation;
        DestinationRoute[] routes;
        lock (_routeContext?.Results ?? new List<DestinationRoute>())
            routes = _routeContext?.Results.ToArray() ?? Array.Empty<DestinationRoute>();
        _lastProbeDestinations = routes
            .Where(route => _adapterHasIpv6Route || !route.Destination.Contains(':'))
            .Select(route => route.Destination)
            .Distinct()
            .ToArray();
        return snapshot with
        {
            Observations = observations,
            CapturedAt = _clock.UtcNow,
            UdpEndpoints = _udpEndpoints,
            TcpEndpoints = _tcpEndpoints,
            LiveRoutes = _liveRoutes,
            DestinationRoutes = routes,
            NetworkContext = _networkContext,
            ContextChanged = _contextChanged
        };
    }

    private static bool HasHttpResponses(ClaudeDamnConfig config, IReadOnlyDictionary<string, string> responses) =>
        config.EffectiveClaudeDomains.All(domain => ClaudeHttpsResult.HasResponse(responses.GetValueOrDefault(domain)));

    private static void ValidateProbeRoute(IPAddress address, bool systemProxy)
    {
        var context = ActiveProbeRoute.Value;
        if (context is null) throw new ProbeRouteException("尚未验证 TUN 路径");
        context.Validate(address, systemProxy);
    }
}
