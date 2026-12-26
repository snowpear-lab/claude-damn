using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed record RegionAdaptProbeResult(
    bool Success,
    string Country,
    string IanaTimezone,
    string WindowsTimezone,
    string Locale,
    string Source,
    string Error);

public sealed partial class WindowsEnvironmentProbe : IEnvironmentProbe, ISingleCheckProbe
{
    private static readonly HttpClient Http = CreateHttpClient(AddressFamily.InterNetwork, useSystemProxy: true);
    private static readonly HttpClient ReputationHttp = CreateHttpClient(AddressFamily.InterNetwork, useSystemProxy: true, followRedirects: false);
    private static readonly HttpClient DirectTunHttp = CreateHttpClient(AddressFamily.InterNetwork, useSystemProxy: false);
    private static readonly HttpClient Ipv6Http = CreateHttpClient(AddressFamily.InterNetworkV6, useSystemProxy: false);

    private readonly IpHistoryStore _ipHistoryStore;
    private readonly IpReputationService _ipReputationService;
    private readonly ClashInspector _clashInspector;
    private readonly ProbeCooldown _httpsCooldown = new();
    private readonly Func<string, bool, CancellationToken, Task<string?>>? _wfpStatusProvider;
    private readonly Func<string, bool, CancellationToken, Task<HelperStatusSnapshot?>>? _helperStatusProvider;

    private TraceResolution _lastIpv4Trace = TraceResolution.Empty;
    private TraceResolution _lastTunDirectTrace = TraceResolution.Empty;
    private bool _lastSystemProxyConfigured;
    private string _lastSystemProxyUri = string.Empty;
    private TraceResolution _lastIpv6Trace = TraceResolution.Empty;
    private TimezoneResolution? _lastTimezone;
    private IReadOnlyList<StunResult> _lastStunResults = Array.Empty<StunResult>();
    private IReadOnlyList<string> _lastResolvedClaudeIps = Array.Empty<string>();
    private string _lastDnsDetail = string.Empty;
    private sealed record HttpsBatch(IReadOnlyDictionary<string, string> Codes, DomainExitEvidence? Exits);
    private HttpsBatch _lastClaudeHttps = new(new Dictionary<string, string>(), null);
    private (string Org, string Type, string Detail) _lastAsn = (string.Empty, string.Empty, string.Empty);
    private ClashAuditResult? _lastClashAudit;
    private (string Previous, int Count) _usageHistory = (string.Empty, 0);
    private DateTimeOffset? _usageSampleAt;
    private DateTimeOffset? _usageStartedAt;

    private NetworkSnapshot WithUsageHistory(ClaudeDamnConfig config, bool running, NetworkSnapshot snapshot)
    {
        if (!running && config.ProtectCli &&
            !config.IsCheckDisabled(ClaudeDamnCheckIds.IpConsistency))
        {
            CheckSteps.Enter("cli-processes");
            // Keep standalone CLI processes out of Desktop termination and account switching.
            try { running = new WindowsProcessInspector().FindCliProcessTree().Any(process => !process.UncoveredCli); }
            catch (Exception) { running = false; } // The independent CLI check reports collection errors.
        }
        var observation = snapshot.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.EgressIp);
        if (!running || config.IsCheckDisabled(ClaudeDamnCheckIds.IpConsistency))
        {
            _usageStartedAt = _usageSampleAt = null;
            _usageHistory = (string.Empty, 0);
        }
        else if (!snapshot.ProxyPathSkipped && !snapshot.LocalPolicyPending &&
                 ClaudeEgress.IsPublicTarget(snapshot.ExitIp) && config.AllowsExitIp(snapshot.ExitIp) &&
                 observation is { Succeeded: true })
        {
            // A light poll may still be showing a pre-launch probe. Only a new
            // measurement may add a record or extend the 48-hour window.
            _usageStartedAt ??= _clock.UtcNow;
            var at = observation.ObservedAt;
            if (!observation.IsCached || (at > _usageStartedAt && at != _usageSampleAt))
            {
                try
                {
                    _usageHistory = _ipHistoryStore.RecordAndInspect(snapshot.ExitIp, at);
                    _usageSampleAt = at;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Diagnostic history must never interrupt protection.
                    _usageHistory = (string.Empty, 0);
                }
            }
        }
        else _usageHistory = (string.Empty, 0);
        return snapshot with { PreviousExitIp = _usageHistory.Previous, IpDriftCount48h = _usageHistory.Count,
            ClaudeUsageActive = running };
    }

    public WindowsEnvironmentProbe(
        IpHistoryStore? ipHistoryStore = null,
        IpReputationService? ipReputationService = null,
        ClashInspector? clashInspector = null,
        Func<string, bool, CancellationToken, Task<string?>>? wfpStatusProvider = null,
        Func<string, bool, CancellationToken, Task<HelperStatusSnapshot?>>? helperStatusProvider = null,
        INativeNetworkApi? nativeNetwork = null,
        IClaudeDamnClock? clock = null)
    {
        _ipHistoryStore = ipHistoryStore ?? new IpHistoryStore();
        _ipReputationService = ipReputationService ?? new IpReputationService(ReputationHttp);
        _clashInspector = clashInspector ?? new ClashInspector();
        _wfpStatusProvider = wfpStatusProvider;
        _helperStatusProvider = helperStatusProvider;
        _nativeEvidence = new NativeNetworkEvidence(nativeNetwork);
        _clock = clock ?? new SystemClaudeDamnClock();
    }

    public async Task<RegionAdaptProbeResult> ProbeRegionForAdaptAsync(
        ClaudeDamnConfig config,
        CancellationToken cancellationToken)
    {
        if (config.IndependentGatewayEnabled)
            return new(false, "", "", "", "", "", "独立网关不修改系统地区和时区");
        var (_, proxyClientAlive, proxyDetail) = DetectProxyClient(config.ProxyClientMode);
        var (adapter, _, _, adapterDiag) = await FindBestVpnAdapterAsync(config, cancellationToken);
        if (adapter is null || !proxyClientAlive)
        {
            return new RegionAdaptProbeResult(
                false,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                $"代理或 TUN 未就绪（{(proxyClientAlive ? adapterDiag : proxyDetail)}），已中止地区适配以防真实 IP 暴露");
        }

        PrepareEvidence(adapter, Array.Empty<ProcessInfo>(), config);
        var trace = await ProbeIpv4EgressMultiSourceAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(trace.Country))
        {
            return new RegionAdaptProbeResult(
                false,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                $"出口国家探测失败：{trace.Detail}");
        }

        var country = trace.Country.Trim().ToUpperInvariant();
        if (country == "CN")
        {
            return new RegionAdaptProbeResult(
                false,
                country,
                string.Empty,
                string.Empty,
                string.Empty,
                trace.Source,
                "出口国家为 CN，拒绝适配地区（请先切换非 CN 代理节点）");
        }

        var tz = await new ExitTimezoneResolver(Http).ResolveAsync(cancellationToken, country);
        var ianaTz = tz?.IanaId ?? CountryDefaults.GetDefaultIanaTimezone(country) ?? "America/New_York";
        var winTz = tz?.WindowsId ?? (WindowsTimezoneMapper.TryMap(ianaTz, out var mapped) ? mapped : "Eastern Standard Time");
        var locale = CountryDefaults.GetExpectedLocale(country);
        return new RegionAdaptProbeResult(true, country, ianaTz, winTz, locale, trace.Source, string.Empty);
    }

    public async Task<NetworkSnapshot> CaptureSingleCheckAsync(NetworkSnapshot previous, string checkId,
        ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> protectedProcesses, CancellationToken cancellationToken) =>
        WithUsageHistory(config, protectedProcesses.Count > 0,
            await CaptureSingleCheckCoreAsync(previous, checkId, config, protectedProcesses, cancellationToken));

    private async Task<NetworkSnapshot> CaptureSingleCheckCoreAsync(
        NetworkSnapshot previous,
        string checkId,
        ClaudeDamnConfig config,
        IReadOnlyList<ProcessInfo> protectedProcesses,
        CancellationToken cancellationToken)
    {
        if (checkId.Equals(ClaudeDamnCheckIds.ClaudeDomains, StringComparison.OrdinalIgnoreCase)) _httpsCooldown.Reset();
        if (config.QueriesReputation(checkId)) config = config with { RefreshReputation = true };
        if (config.IndependentGatewayEnabled)
            return await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
        if (config.ManagedGatewayEnabled || config.ClaudeRoutingEnabled || previous.ProxyPathSkipped || previous.LocalPolicyPending)
        {
            var full = await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
            return full with { ContextChanged = true };
        }
        var (proxyClientName, proxyClientAlive, proxyClientDetail) = DetectProxyClient(config.ProxyClientMode);
        var (adapter, isFakeIp, hasDefaultRoute, adapterDiagnostic) = await FindBestVpnAdapterAsync(config, cancellationToken);

        var adapterGuid = adapter?.Id ?? string.Empty;
        var localAddress = adapter?.GetIPProperties().UnicastAddresses
            .FirstOrDefault(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            ?.Address.ToString() ?? string.Empty;
        var gateway = adapter?.GetIPProperties().GatewayAddresses
            .FirstOrDefault(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            ?.Address.ToString() ?? string.Empty;
        var dnsServers = adapter?.GetIPProperties().DnsAddresses
            .Select(address => address.ToString())
            .ToArray() ?? Array.Empty<string>();

        TimeZoneInfo.ClearCachedData();
        var currentWindowsTimezone = TimeZoneInfo.Local.Id;
        var currentLocale = UserLocale();

        PrepareEvidence(adapter, protectedProcesses, config);
        if (_contextChanged || EgressRefreshDue())
        {
            var refreshed = await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
            return refreshed with { ContextChanged = true };
        }
        var hasAdapterIpv6 = _adapterHasIpv6Route;
        var publicIpv6Routes = _publicIpv6Routes;
        var hasIpv6 = hasAdapterIpv6 || publicIpv6Routes.Count > 0;

        var helper = await QueryHelperAndWfpAsync(adapter, config, cancellationToken);
        MarkHelperEvidence(helper);
        var connections = _connections;
        var (clientLang, clientLangSource) = ReadClaudeClientLanguage();

        if (adapter is null || !proxyClientAlive)
        {
            return BuildSkippedSnapshot(
                config,
                adapter,
                localAddress,
                gateway,
                dnsServers,
                connections,
                hasIpv6,
                currentWindowsTimezone,
                adapterGuid,
                isFakeIp,
                hasDefaultRoute,
                adapterDiagnostic,
                proxyClientName,
                proxyClientAlive,
                proxyClientDetail,
                publicIpv6Routes,
                currentLocale,
                clientLang,
                clientLangSource,
                helper);
        }

        var snapshot = previous with
        {
            AdapterName = adapter.Name,
            AdapterDescription = adapter.Description,
            LocalAddress = localAddress,
            Gateway = gateway,
            DnsServers = dnsServers,
            ActiveConnections = connections,
            HasIpv6 = hasIpv6,
            CurrentWindowsTimezone = currentWindowsTimezone,
            AdapterGuid = adapterGuid,
            AdapterIsFakeIp = isFakeIp,
            AdapterHasDefaultRoute = hasDefaultRoute,
            AdapterDiagnostic = adapterDiagnostic,
            ProxyClientName = proxyClientName,
            ProxyClientAlive = proxyClientAlive,
            ProxyClientDetail = proxyClientDetail,
            ProxyPathSkipped = false,
            PublicIpv6Routes = publicIpv6Routes,
            CurrentLocale = currentLocale,
            ClientLanguage = clientLang,
            ClientLanguageSource = clientLangSource,
            WfpPolicyState = helper.WfpState ?? "unavailable",
            WfpPolicyDetail = helper.WfpDetail ?? string.Empty,
            HelperAlive = helper.HelperAlive,
            HelperDetail = helper.HelperDetail,
            FirewallApiOk = helper.FirewallApiOk,
            FirewallActiveRuleCount = helper.FirewallActiveRuleCount,
            FirewallDetail = helper.FirewallDetail,
            FirewallPolicyEffective = helper.FirewallPolicyEffective,
            TcpOnlyState = helper.TcpOnlyState,
            TcpOnlyDetail = helper.TcpOnlyDetail
        };

        await CheckLiveRoutesAsync(config, proxyClientName, cancellationToken);
        snapshot = CompleteEvidence(snapshot);
        if (!ClaudeDamnCheckEngine.LocalPolicyReady(config, snapshot))
            return snapshot with { ProxyPathSkipped = true, LocalPolicyPending = true, Ipv4ProbeDetail = "本地保护未就绪，已跳过外网探测" };

        var normalizedId = checkId.Trim().ToLowerInvariant();
        if (config.IsCheckDisabled(normalizedId))
        {
            return CompleteEvidence(snapshot);
        }

        switch (normalizedId)
        {
            case ClaudeDamnCheckIds.EgressIp:
            case ClaudeDamnCheckIds.IpConsistency:
            {
                var (sysProxyOn, sysProxyUri) = DetectSystemProxy();
                _lastSystemProxyConfigured = sysProxyOn;
                _lastSystemProxyUri = sysProxyUri;

                var traceTask = ProbeIpv4EgressMultiSourceAsync(Http, cancellationToken);
                var tunDirectTask = sysProxyOn
                    ? ProbeIpv4EgressMultiSourceAsync(DirectTunHttp, cancellationToken)
                    : Task.FromResult(TraceResolution.Empty);
                var trace = await traceTask;
                var tunDirect = await tunDirectTask;
                _lastIpv4Trace = trace;
                _lastTunDirectTrace = tunDirect;
                MarkObserved(ClaudeDamnCheckIds.EgressIp, !string.IsNullOrWhiteSpace(trace.Ip), trace.Detail);
                var expectedLocale = !string.IsNullOrWhiteSpace(config.ExpectedLocale)
                    ? config.ExpectedLocale
                    : CountryDefaults.GetExpectedLocale(
                        !string.IsNullOrWhiteSpace(config.ExpectedExitCountry)
                            ? config.ExpectedExitCountry
                            : trace.Country);
                snapshot = snapshot with
                {
                    ExitIp = trace.Ip,
                    ExitCountry = trace.Country,
                    Ipv4ProbeDetail = trace.Detail,
                    ExitIpSource = trace.Source,
                    ExpectedLocale = expectedLocale,
                    SystemProxyConfigured = sysProxyOn,
                    SystemProxyUri = sysProxyUri,
                    TunDirectExitIp = tunDirect.Ip,
                    TunDirectExitCountry = tunDirect.Country,
                    TunDirectProbeDetail = tunDirect.Detail
                };
                break;
            }
            case ClaudeDamnCheckIds.Timezone:
            {
                var country = !string.IsNullOrWhiteSpace(snapshot.ExitCountry)
                    ? snapshot.ExitCountry
                    : config.ExpectedExitCountry;
                var tz = await new ExitTimezoneResolver(Http).ResolveAsync(cancellationToken, country);
                if (tz is null && hasAdapterIpv6)
                {
                    tz = await new ExitTimezoneResolver(Ipv6Http).ResolveAsync(cancellationToken, country);
                }

                RecordTimezone(tz);
                snapshot = snapshot with
                {
                    ExitTimezone = tz?.IanaId ?? string.Empty,
                    ExitWindowsTimezone = tz?.WindowsId ?? string.Empty
                };
                break;
            }
            case ClaudeDamnCheckIds.Dns:
            {
                var (resolvedIps, dnsDetail) = await ProbeClaudeDnsAsync(cancellationToken);
                _lastResolvedClaudeIps = resolvedIps;
                _lastDnsDetail = dnsDetail;
                MarkObserved(ClaudeDamnCheckIds.Dns, resolvedIps.Count > 0, dnsDetail);
                snapshot = snapshot with
                {
                    ResolvedClaudeIps = resolvedIps,
                    DnsProbeDetail = dnsDetail
                };
                break;
            }
            case ClaudeDamnCheckIds.Ipv6:
            {
                var v6 = hasAdapterIpv6
                    ? await TryGetCloudflareTraceAsync(Ipv6Http, AddressFamily.InterNetworkV6, cancellationToken)
                    : TraceResolution.Empty;
                _lastIpv6Trace = v6;
                MarkObserved("ipv6-egress", ValidIpv6Observation(v6), v6.Detail);
                snapshot = snapshot with
                {
                    ExitIpv6 = v6.Ip,
                    ExitIpv6Country = v6.Country,
                    Ipv6ProbeDetail = v6.Detail
                };
                break;
            }
            case ClaudeDamnCheckIds.WebRtc:
            {
                if (string.IsNullOrWhiteSpace(snapshot.ExitIp))
                {
                    var trace = await ProbeIpv4EgressMultiSourceAsync(cancellationToken);
                    _lastIpv4Trace = trace;
                    snapshot = snapshot with
                    {
                        ExitIp = trace.Ip,
                        ExitCountry = trace.Country,
                        Ipv4ProbeDetail = trace.Detail,
                        ExitIpSource = trace.Source
                    };
                }

                var stun = await ProbeStunAsync(config.EffectiveStunServers, hasAdapterIpv6, cancellationToken);
                _lastStunResults = stun;
                MarkObserved(ClaudeDamnCheckIds.WebRtc, true);
                snapshot = snapshot with { StunResults = stun };
                break;
            }
            case ClaudeDamnCheckIds.ClashRules:
            {
                var clash = await _clashInspector.InspectAsync(config, cancellationToken);
                RecordClashRules(clash);
                snapshot = snapshot with
                {
                    ClashMode = clash.Mode,
                    ClashRulesStatus = clash.Status,
                    ClashRulesDetail = clash.Detail,
                    ClashRulesLoaded = clash.PinnedRulesLoaded
                };
                break;
            }
            case ClaudeDamnCheckIds.Asn:
            {
                var exitIp = snapshot.ExitIp;
                if (string.IsNullOrWhiteSpace(exitIp))
                {
                    var trace = await ProbeIpv4EgressMultiSourceAsync(cancellationToken);
                    _lastIpv4Trace = trace;
                    exitIp = trace.Ip;
                    snapshot = snapshot with
                    {
                        ExitIp = trace.Ip,
                        ExitCountry = trace.Country,
                        Ipv4ProbeDetail = trace.Detail,
                        ExitIpSource = trace.Source
                    };
                }

                RecordAsn(string.IsNullOrWhiteSpace(exitIp) ? ("", "", "未取得出口 IP")
                    : await ProbeAsnAsync(exitIp, cancellationToken));
                snapshot = snapshot with { AsnOrg = _lastAsn.Org, AsnType = _lastAsn.Type, AsnDetail = _lastAsn.Detail };
                break;
            }
            case ClaudeDamnCheckIds.ClaudeDomains:
            {
                var current = CompleteEvidence(snapshot);
                if (!ClaudeDamnCheckEngine.LocalPolicyReady(config, current) || !ClaudeDamnCheckEngine.ExternalPolicyReady(config, current))
                    return await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
                var https = await ProbeClaudeHttpsAsync(config, snapshot.ExitIp, cancellationToken, force: true);
                _lastClaudeHttps = https;
                MarkObserved(ClaudeDamnCheckIds.ClaudeDomains, HasHttpResponses(config, https.Codes));
                snapshot = snapshot with { ClaudeHttps = https.Codes, DomainExits = https.Exits };
                break;
            }
            case ClaudeDamnCheckIds.IpRepScore:
            case ClaudeDamnCheckIds.IpRepProxy:
            case ClaudeDamnCheckIds.IpRepHosting:
            case ClaudeDamnCheckIds.IpRepBlacklist:
            {
                var exitIp = snapshot.ExitIp;
                if (string.IsNullOrWhiteSpace(exitIp))
                {
                    var trace = await ProbeIpv4EgressMultiSourceAsync(cancellationToken);
                    _lastIpv4Trace = trace;
                    exitIp = trace.Ip;
                    snapshot = snapshot with
                    {
                        ExitIp = trace.Ip,
                        ExitCountry = trace.Country,
                        Ipv4ProbeDetail = trace.Detail,
                        ExitIpSource = trace.Source
                    };
                }

                var reputation = ClaudeDamnCheckEngine.ExternalPolicyReady(config, snapshot)
                    ? await CaptureReputationAsync(config, exitIp, cancellationToken)
                    : null;
                snapshot = snapshot with
                {
                    IpReputation = reputation?.Record,
                    IpReputationError = reputation?.Observation.Error ?? "出口未通过核验，已跳过 IP 信誉查询"
                };
                RecordReputation(_observations, reputation?.Observation);
                break;
            }
        }

        if (!ClaudeDamnCheckIds.IpReputationIds.Contains(normalizedId) &&
            (snapshot.IpReputation != null || snapshot.IpReputationError.Length > 0) &&
            (snapshot.ExitIp != previous.ExitIp || config.IpReputation is not { } settings ||
             (snapshot.IpReputation is { } last && !IpReputationService.IsFresh(last, settings, _clock.UtcNow))))
        {
            // The result belongs to another exit or is too old. The user can ask for a new one.
            _lastReputation = null;
            snapshot = snapshot with { IpReputation = null, IpReputationError = "" };
            RecordReputation(_observations, null);
        }
        if (normalizedId is not (ClaudeDamnCheckIds.Dns or ClaudeDamnCheckIds.ClaudeDomains or ClaudeDamnCheckIds.EgressIp or
            ClaudeDamnCheckIds.IpConsistency or ClaudeDamnCheckIds.Ipv6 or ClaudeDamnCheckIds.ActiveConnections or ClaudeDamnCheckIds.LiveRoutes or ClaudeDamnCheckIds.DefaultRoute or
            ClaudeDamnCheckIds.HelperService or ClaudeDamnCheckIds.FirewallReadiness or ClaudeDamnCheckIds.WfpPolicy or ClaudeDamnCheckIds.TcpOnlyPolicy or
            ClaudeDamnCheckIds.Timezone or ClaudeDamnCheckIds.ClashRules or ClaudeDamnCheckIds.Asn or
            ClaudeDamnCheckIds.IpRepScore or ClaudeDamnCheckIds.IpRepProxy or ClaudeDamnCheckIds.IpRepHosting or ClaudeDamnCheckIds.IpRepBlacklist))
            MarkObserved(normalizedId, true);
        return CompleteEvidence(snapshot);
    }

    public async Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config,
        IReadOnlyList<ProcessInfo> protectedProcesses, bool full, CancellationToken cancellationToken) =>
        WithUsageHistory(config, protectedProcesses.Count > 0,
            await CaptureNetworkCoreAsync(config, protectedProcesses, full, cancellationToken));

    private async Task<NetworkSnapshot> CaptureNetworkCoreAsync(
        ClaudeDamnConfig config,
        IReadOnlyList<ProcessInfo> protectedProcesses,
        bool full,
        CancellationToken cancellationToken)
    {
        if (config.IndependentGatewayEnabled)
        {
            if (_gatewaySession is null) InvalidateCachedEvidence();
            return await CaptureIndependentAsync(config, protectedProcesses, full, cancellationToken);
        }
        _gatewaySession = null;
        var (proxyClientName, proxyClientAlive, proxyClientDetail) = DetectProxyClient(config.ProxyClientMode);
        CheckSteps.Enter("vpn-adapter");
        var (adapter, isFakeIp, hasDefaultRoute, adapterDiagnostic) = await FindBestVpnAdapterAsync(config, cancellationToken);

        var adapterGuid = adapter?.Id ?? string.Empty;
        var localAddress = adapter?.GetIPProperties().UnicastAddresses
            .FirstOrDefault(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            ?.Address.ToString() ?? string.Empty;
        var gateway = adapter?.GetIPProperties().GatewayAddresses
            .FirstOrDefault(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            ?.Address.ToString() ?? string.Empty;
        var dnsServers = adapter?.GetIPProperties().DnsAddresses
            .Select(address => address.ToString())
            .ToArray() ?? Array.Empty<string>();

        TimeZoneInfo.ClearCachedData();
        var currentWindowsTimezone = TimeZoneInfo.Local.Id;
        var currentLocale = UserLocale();

        CheckSteps.Enter("tcp-table");
        PrepareEvidence(adapter, protectedProcesses, config, refreshDestinations: full);
        full |= _contextChanged;
        var hasAdapterIpv6 = _adapterHasIpv6Route;
        var publicIpv6Routes = _publicIpv6Routes;
        var hasIpv6 = hasAdapterIpv6 || publicIpv6Routes.Count > 0;

        CheckSteps.Enter("helper");
        var helper = await QueryHelperAndWfpAsync(adapter, config, cancellationToken);
        MarkHelperEvidence(helper);
        var connections = _connections;
        var (clientLang, clientLangSource) = ReadClaudeClientLanguage();

        // Strict path gate: NEVER issue external probes if proxy client or TUN adapter is offline!
        if (adapter is null || !proxyClientAlive)
        {
            return BuildSkippedSnapshot(
                config,
                adapter,
                localAddress,
                gateway,
                dnsServers,
                connections,
                hasIpv6,
                currentWindowsTimezone,
                adapterGuid,
                isFakeIp,
                hasDefaultRoute,
                adapterDiagnostic,
                proxyClientName,
                proxyClientAlive,
                proxyClientDetail,
                publicIpv6Routes,
                currentLocale,
                clientLang,
                clientLangSource,
                helper);
        }

        CheckSteps.Enter("clash-routes");
        await CheckLiveRoutesAsync(config, proxyClientName, cancellationToken);
        var preflight = BuildSkippedSnapshot(config, adapter, localAddress, gateway, dnsServers, connections,
            hasIpv6, currentWindowsTimezone, adapterGuid, isFakeIp, hasDefaultRoute, adapterDiagnostic,
            proxyClientName, proxyClientAlive, proxyClientDetail, publicIpv6Routes, currentLocale,
            clientLang, clientLangSource, helper);
        if (!ClaudeDamnCheckEngine.LocalPolicyReady(config, preflight))
            return preflight with { LocalPolicyPending = true, Ipv4ProbeDetail = "本地保护未就绪，已跳过外网探测" };

        ClaudeEgressEvidence? egress = null;
        if (config.ClaudeRoutingEnabled)
        {
            CheckSteps.Enter("claude-routing");
            egress = await ClaudeEgress.CaptureAsync(config, adapterGuid, protectedProcesses, _clock, cancellationToken);
            if (_lastRoutingRows is null || !_lastRoutingRows.SequenceEqual(egress.Routes))
            {
                full = true;
                _contextChanged = true;
                _httpsCooldown.Reset();
            }
            _lastRoutingRows = egress.Routes;
            _observations[ClaudeDamnCheckIds.ClaudeRouting] = new(egress.Error.Length == 0, egress.ObservedAt, egress.Error);
            preflight = CompleteEvidence(preflight with { ClaudeEgress = egress });
            var decision = ClaudeEgress.Evaluate(config, preflight, _clock.UtcNow);
            if (decision.Status != CheckStatus.Ok)
            {
                _lastRoutingRows = null;
                return preflight with { LocalPolicyPending = true, Ipv4ProbeDetail = decision.Detail + "，已跳过外网探测" };
            }
        }

        // Detect whether Windows/environment system HTTP proxy is enabled
        var (systemProxyConfigured, systemProxyUri) = DetectSystemProxy();
        _lastSystemProxyConfigured = systemProxyConfigured;
        _lastSystemProxyUri = systemProxyUri;

        // Run network probes through the verified active VPN/TUN path
        CheckSteps.Enter("exit-ip");
        using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var roundToken = roundCts.Token;
        var runIpv4 = full || EgressRefreshDue();
        var traceTask = runIpv4
            ? ProbeIpv4EgressMultiSourceAsync(Http, roundToken)
            : Task.FromResult(_lastIpv4Trace);

        var tunDirectTask = !systemProxyConfigured
            ? Task.FromResult(TraceResolution.Empty)
            : runIpv4 || string.IsNullOrWhiteSpace(_lastTunDirectTrace.Ip)
                ? ProbeIpv4EgressMultiSourceAsync(DirectTunHttp, roundToken)
                : Task.FromResult(_lastTunDirectTrace);

        var ipv6TraceTask = !full
            ? Task.FromResult(_lastIpv6Trace)
            : hasAdapterIpv6
                ? TryGetCloudflareTraceAsync(Ipv6Http, AddressFamily.InterNetworkV6, roundToken)
                : Task.FromResult(TraceResolution.Empty);

        var trace = await traceTask;
        if (runIpv4)
        {
            var exitChanged = EvidenceFreshness.EgressBaselineChanged(_lastIpv4Trace.Ip, _lastIpv4Trace.Country, trace.Ip, trace.Country);
            _lastIpv4Trace = trace;
            MarkObserved(ClaudeDamnCheckIds.EgressIp, !string.IsNullOrWhiteSpace(trace.Ip), trace.Detail);
            if (exitChanged && !full)
            {
                roundCts.Cancel();
                InvalidateCachedEvidence();
                return await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
            }
        }

        var tunDirectTrace = await tunDirectTask;
        if (!full && runIpv4 && systemProxyConfigured && EvidenceFreshness.EgressBaselineChanged(
            _lastTunDirectTrace.Ip, _lastTunDirectTrace.Country, tunDirectTrace.Ip, tunDirectTrace.Country))
        {
            roundCts.Cancel();
            InvalidateCachedEvidence();
            return await CaptureNetworkCoreAsync(config, protectedProcesses, true, cancellationToken);
        }
        _lastTunDirectTrace = systemProxyConfigured ? tunDirectTrace : TraceResolution.Empty;

        var ipv6Trace = await ipv6TraceTask;
        if (full)
        {
            _lastIpv6Trace = ipv6Trace;
            if (hasAdapterIpv6) MarkObserved("ipv6-egress", ValidIpv6Observation(ipv6Trace), ipv6Trace.Detail);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var core = CompleteEvidence(preflight with
        {
            ProxyPathSkipped = false,
            ExitIp = trace.Ip, ExitCountry = trace.Country, ExitIpSource = trace.Source, Ipv4ProbeDetail = trace.Detail,
            ExitIpv6 = ipv6Trace.Ip, ExitIpv6Country = ipv6Trace.Country, Ipv6ProbeDetail = ipv6Trace.Detail,
            SystemProxyConfigured = systemProxyConfigured, SystemProxyUri = systemProxyUri,
            TunDirectExitIp = tunDirectTrace.Ip, TunDirectExitCountry = tunDirectTrace.Country,
            TunDirectProbeDetail = tunDirectTrace.Detail
        });
        if (!ClaudeDamnCheckEngine.ExternalPolicyReady(config, core) || !ClaudeDamnCheckEngine.LocalPolicyReady(config, core))
        {
            InvalidateCachedEvidence();
            return core with { LocalPolicyPending = true };
        }

        var runStun = !config.IsCheckDisabled(ClaudeDamnCheckIds.WebRtc) &&
                      (full || _lastStunResults.Count == 0);
        var stunTask = config.IsCheckDisabled(ClaudeDamnCheckIds.WebRtc)
            ? Task.FromResult<IReadOnlyList<StunResult>>(Array.Empty<StunResult>())
            : runStun
                ? ProbeStunAsync(config.EffectiveStunServers, hasAdapterIpv6, roundToken)
                : Task.FromResult(_lastStunResults);
        var dnsTask = full && !config.IsCheckDisabled(ClaudeDamnCheckIds.Dns)
            ? ProbeClaudeDnsAsync(roundToken)
            : Task.FromResult((_lastResolvedClaudeIps, _lastDnsDetail));
        var claudeTask = full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClaudeDomains)
            ? ProbeClaudeHttpsAsync(config, trace.Ip, roundToken)
            : Task.FromResult(_lastClaudeHttps);
        Task<ClashAuditResult?> clashTask = full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClashRules)
            ? InspectClashNullableAsync(config, roundToken)
            : Task.FromResult(_lastClashAudit);

        CheckSteps.Enter("dns-stun-https-clash");
        var (resolvedClaudeIps, dnsProbeDetail) = await dnsTask;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.Dns))
        {
            _lastResolvedClaudeIps = resolvedClaudeIps;
            _lastDnsDetail = dnsProbeDetail;
            MarkObserved(ClaudeDamnCheckIds.Dns, resolvedClaudeIps.Count > 0, dnsProbeDetail);
        }

        var stunResults = await stunTask;
        if (runStun)
        {
            _lastStunResults = stunResults;
            MarkObserved(ClaudeDamnCheckIds.WebRtc, true);
        }

        var claudeHttps = await claudeTask;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClaudeDomains))
        {
            _lastClaudeHttps = claudeHttps;
            MarkObserved(ClaudeDamnCheckIds.ClaudeDomains, HasHttpResponses(config, claudeHttps.Codes));
        }

        var clashAudit = await clashTask;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.ClashRules))
        {
            RecordClashRules(clashAudit);
        }

        // Timezone resolution
        CheckSteps.Enter("timezone");
        var timezone = _lastTimezone;
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.Timezone))
        {
            timezone = await new ExitTimezoneResolver(Http).ResolveAsync(cancellationToken, trace.Country);
            if (timezone is null && hasAdapterIpv6)
            {
                timezone = await new ExitTimezoneResolver(Ipv6Http).ResolveAsync(cancellationToken, trace.Country);
            }

            RecordTimezone(timezone);
        }

        CheckSteps.Enter("reputation-asn");
        var repTask = CaptureReputationAsync(config, trace.Ip, cancellationToken);
        if (full && !config.IsCheckDisabled(ClaudeDamnCheckIds.Asn) && !string.IsNullOrWhiteSpace(trace.Ip))
            RecordAsn(await ProbeAsnAsync(trace.Ip, cancellationToken));
        var asnResult = _lastAsn;
        var reputation = await repTask;
        RecordReputation(_observations, reputation?.Observation);

        var expectedLocale = !string.IsNullOrWhiteSpace(config.ExpectedLocale)
            ? config.ExpectedLocale
            : CountryDefaults.GetExpectedLocale(
                !string.IsNullOrWhiteSpace(config.ExpectedExitCountry)
                    ? config.ExpectedExitCountry
                    : trace.Country);

        return CompleteEvidence(new NetworkSnapshot(
            adapter.Name,
            adapter.Description,
            localAddress,
            gateway,
            trace.Ip,
            trace.Country,
            ipv6Trace.Ip,
            ipv6Trace.Country,
            dnsServers,
            stunResults,
            connections,
            hasIpv6,
            claudeHttps.Codes,
            timezone?.IanaId ?? string.Empty,
            timezone?.WindowsId ?? string.Empty,
            currentWindowsTimezone,
            ipv6Trace.Detail,
            trace.Detail,
            null,
            adapterGuid,
            isFakeIp,
            hasDefaultRoute,
            adapterDiagnostic,
            proxyClientName,
            proxyClientAlive,
            proxyClientDetail,
            trace.Source,
            ProxyPathSkipped: false,
            ResolvedClaudeIps: resolvedClaudeIps,
            DnsProbeDetail: dnsProbeDetail,
            PublicIpv6Routes: publicIpv6Routes,
            CurrentLocale: currentLocale,
            ExpectedLocale: expectedLocale,
            ClientLanguage: clientLang,
            ClientLanguageSource: clientLangSource,
            AsnOrg: asnResult.Org,
            AsnType: asnResult.Type,
            AsnDetail: asnResult.Detail,
            ClashMode: clashAudit?.Mode ?? string.Empty,
            ClashRulesStatus: clashAudit?.Status ?? string.Empty,
            ClashRulesDetail: clashAudit?.Detail ?? string.Empty,
            ClashRulesLoaded: clashAudit?.PinnedRulesLoaded,
            WfpPolicyState: helper.WfpState ?? "unavailable",
            WfpPolicyDetail: helper.WfpDetail ?? string.Empty,
            IpReputation: reputation?.Record,
            IpReputationError: reputation?.Observation.Error ?? "",
            HelperAlive: helper.HelperAlive,
            HelperDetail: helper.HelperDetail,
            FirewallApiOk: helper.FirewallApiOk,
            FirewallActiveRuleCount: helper.FirewallActiveRuleCount,
            FirewallDetail: helper.FirewallDetail,
            SystemProxyConfigured: systemProxyConfigured,
            SystemProxyUri: systemProxyUri,
            TunDirectExitIp: tunDirectTrace.Ip,
            TunDirectExitCountry: tunDirectTrace.Country,
            TunDirectProbeDetail: tunDirectTrace.Detail,
            ClaudeEgress: egress,
            FirewallPolicyEffective: helper.FirewallPolicyEffective,
            TcpOnlyState: helper.TcpOnlyState,
            TcpOnlyDetail: helper.TcpOnlyDetail, DomainExits: claudeHttps.Exits));
    }

    private NetworkSnapshot BuildSkippedSnapshot(
        ClaudeDamnConfig config,
        NetworkInterface? adapter,
        string localAddress,
        string gateway,
        string[] dnsServers,
        IReadOnlyList<string> connections,
        bool hasIpv6,
        string currentWindowsTimezone,
        string adapterGuid,
        bool isFakeIp,
        bool hasDefaultRoute,
        string adapterDiagnostic,
        string proxyClientName,
        bool proxyClientAlive,
        string proxyClientDetail,
        IReadOnlyList<string> publicIpv6Routes,
        string currentLocale,
        string clientLang,
        string clientLangSource,
        HelperStatusSnapshot helper)
    {
        var fallbackExpectedLocale = !string.IsNullOrWhiteSpace(config.ExpectedLocale)
            ? config.ExpectedLocale
            : CountryDefaults.GetExpectedLocale(config.ExpectedExitCountry);

        return CompleteEvidence(new NetworkSnapshot(
            adapter?.Name ?? string.Empty,
            adapter?.Description ?? string.Empty,
            localAddress,
            gateway,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            dnsServers,
            Array.Empty<StunResult>(),
            connections,
            hasIpv6,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            string.Empty,
            string.Empty,
            currentWindowsTimezone,
            string.Empty,
            "代理路径不可用，已跳过外网探测（避免真实 IP 直连暴露）",
            null,
            adapterGuid,
            isFakeIp,
            hasDefaultRoute,
            adapterDiagnostic,
            proxyClientName,
            proxyClientAlive,
            proxyClientDetail,
            string.Empty,
            ProxyPathSkipped: true,
            ResolvedClaudeIps: Array.Empty<string>(),
            DnsProbeDetail: "代理路径不可用，已跳过 DNS 探测",
            PublicIpv6Routes: publicIpv6Routes,
            CurrentLocale: currentLocale,
            ExpectedLocale: fallbackExpectedLocale,
            ClientLanguage: clientLang,
            ClientLanguageSource: clientLangSource,
            AsnOrg: string.Empty,
            AsnType: string.Empty,
            AsnDetail: "代理路径不可用，已跳过 ASN 查询",
            ClashMode: _lastClashAudit?.Mode ?? string.Empty,
            ClashRulesStatus: _lastClashAudit?.Status ?? string.Empty,
            ClashRulesDetail: _lastClashAudit?.Detail ?? string.Empty,
            ClashRulesLoaded: _lastClashAudit?.PinnedRulesLoaded,
            WfpPolicyState: helper.WfpState ?? "unavailable",
            WfpPolicyDetail: helper.WfpDetail ?? string.Empty,
            IpReputation: null,
            IpReputationError: config.RefreshReputation ? "代理路径失效，已跳过信誉探测" : "",
            HelperAlive: helper.HelperAlive,
            HelperDetail: helper.HelperDetail,
            FirewallApiOk: helper.FirewallApiOk,
            FirewallActiveRuleCount: helper.FirewallActiveRuleCount,
            FirewallDetail: helper.FirewallDetail,
            FirewallPolicyEffective: helper.FirewallPolicyEffective,
            TcpOnlyState: helper.TcpOnlyState,
            TcpOnlyDetail: helper.TcpOnlyDetail));
    }

    public static (string ClientName, bool Alive, string Detail) DetectProxyClient(string proxyClientMode)
    {
        var mode = ProxyClientModes.Normalize(proxyClientMode);
        var display = ProxyClientModes.DisplayName(mode);

        if (mode == ProxyClientModes.Other)
        {
            return (display, true, "按配置仅校验 VPN/TUN 网卡");
        }

        static bool HasAnyProcess(params string[] names)
        {
            foreach (var name in names)
            {
                try
                {
                    if (Process.GetProcessesByName(name).Length > 0)
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        static bool HasRunningWireGuardService()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, State FROM Win32_Service WHERE Name LIKE 'WireGuardTunnel%'");
                foreach (var obj in searcher.Get())
                {
                    var state = obj["State"]?.ToString();
                    if (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        switch (mode)
        {
            case ProxyClientModes.ClashVerge:
                return HasAnyProcess("verge-mihomo", "clash-verge")
                    ? (display, true, "verge-mihomo 运行中")
                    : (display, false, "Clash Verge 内核（verge-mihomo）未运行");
            case ProxyClientModes.FlClash:
                return HasAnyProcess("FlClashCore", "FlClash")
                    ? (display, true, "FlClash 内核运行中")
                    : (display, false, "FlClashCore / FlClash 未运行");
            case ProxyClientModes.SingBox:
                return HasAnyProcess("sing-box")
                    ? (display, true, "sing-box 运行中")
                    : (display, false, "sing-box 未运行");
            case ProxyClientModes.ClashNyanpasu:
                return HasAnyProcess(ClashSource.NyanpasuPrograms)
                    ? (display, true, "Clash Nyanpasu 运行中")
                    : (display, false, "Clash Nyanpasu 未运行");
            case ProxyClientModes.MihomoParty:
                return HasAnyProcess(ClashSource.PartyPrograms)
                    ? (display, true, "Mihomo Party 运行中")
                    : (display, false, "Mihomo Party 未运行");
            case ProxyClientModes.V2RayN:
                return HasAnyProcess("v2rayN")
                    ? (display, true, "v2rayN 运行中")
                    : (display, false, "v2rayN 未运行");
            case ProxyClientModes.WireGuard:
                return HasRunningWireGuardService()
                    ? (display, true, "WireGuardTunnel 服务运行中")
                    : (display, false, "WireGuardTunnel 服务未运行");
            default: // auto
                if (HasAnyProcess("verge-mihomo")) return ("Clash Verge", true, "自动识别：verge-mihomo 运行中");
                if (HasAnyProcess("FlClashCore", "FlClash")) return ("FlClash", true, "自动识别：FlClash 运行中");
                if (HasAnyProcess(ClashSource.PartyPrograms)) return ("Mihomo Party", true, "自动识别：Mihomo Party 运行中");
                if (HasAnyProcess(ClashSource.NyanpasuPrograms)) return ("Clash Nyanpasu", true, "自动识别：Clash Nyanpasu 运行中");
                if (HasAnyProcess("v2rayN")) return ("v2rayN", true, "自动识别：v2rayN 运行中");
                if (HasAnyProcess("sing-box")) return ("sing-box", true, "自动识别：sing-box 运行中");
                if (HasRunningWireGuardService()) return ("WireGuard", true, "自动识别：WireGuard 服务运行中");
                // In auto mode, fall back to TUN-only verification so custom VPNs (Tailscale/Astrill/OpenVPN) aren't false-killed
                return ("自动识别（仅 TUN）", true, "未检测到已知代理内核进程，将按在线 VPN/TUN 网卡校验");
        }
    }

    private static async Task<(NetworkInterface? Adapter, bool IsFakeIp, bool HasDefaultRoute, string Diagnostic)> FindBestVpnAdapterAsync(
        ClaudeDamnConfig config,
        CancellationToken cancellationToken)
    {
        var result = FindBestVpnAdapter(config);
        if (result.Adapter is null && config.ManagedGatewayEnabled)
            return (null, false, false, "托管 TUN 未就绪，请检查 gateway-status，禁止切换到其他网卡");
        if (result.Adapter is null)
        {
            var diagnostic = await ClashInspector.ReadClashVergeTunDiagnosticAsync(config, cancellationToken);
            if (!string.IsNullOrEmpty(diagnostic))
            {
                return (null, false, false, diagnostic);
            }
        }

        return result;
    }

    public static (NetworkInterface? Adapter, bool IsFakeIp, bool HasDefaultRoute, string Diagnostic) FindBestVpnAdapter(
        ClaudeDamnConfig config)
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up)
            .Where(item => item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .ToArray();

        IEnumerable<NetworkInterface> matched;
        if (config.ManagedGatewayEnabled)
        {
            matched = interfaces.Where(item => item.Name.Equals(ClaudeDamnConfig.GatewayAdapter, StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(config.VpnAdapterPattern))
        {
            matched = interfaces.Where(item =>
                item.Name.Contains(config.VpnAdapterPattern, StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains(config.VpnAdapterPattern, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            matched = interfaces.Where(item =>
                item.Description.Contains("Meta Tunnel", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("Mihomo", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("Clash", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("TUN", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                HasFakeIpAddress(item));
        }

        var candidates = matched
            .Where(HasValidIpv4Address)
            .ToArray();

        if (candidates.Length == 0)
        {
            var diagnostic = matched.Any()
                ? "检测到虚拟网卡，但没有有效 IPv4 地址"
                : "没有识别到在线 VPN/TUN 网卡";
            return (null, false, false, diagnostic);
        }

        var defaultRouteIfIndexes = GetIpv4DefaultRouteInterfaceIndexes();

        // Priority 1: 198.18.* Fake-IP TUN adapter (prefer one with IPv4 default route)
        var fakeIpAdapters = candidates.Where(HasFakeIpAddress).ToArray();
        var chosen = fakeIpAdapters.FirstOrDefault(a => defaultRouteIfIndexes.Contains(GetIpv4InterfaceIndex(a)))
                     ?? fakeIpAdapters.FirstOrDefault()
                     ?? candidates.FirstOrDefault(a => defaultRouteIfIndexes.Contains(GetIpv4InterfaceIndex(a)))
                     ?? candidates[0];

        var isFakeIp = HasFakeIpAddress(chosen);
        var ifIndex = GetIpv4InterfaceIndex(chosen);
        var hasGateway = chosen.GetIPProperties().GatewayAddresses
            .Any(gw => gw.Address.AddressFamily == AddressFamily.InterNetwork);
        var hasDefaultRoute = defaultRouteIfIndexes.Contains(ifIndex) || hasGateway;

        return (chosen, isFakeIp, hasDefaultRoute, isFakeIp ? "198.18 假 IP 段 TUN" : "通用虚拟网卡");
    }

    /// <summary>The region format of the current user as Windows has it now. .NET keeps the one from program start.</summary>
    internal static string UserLocale()
    {
        using var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\International");
        return settings?.GetValue("LocaleName") is string { Length: > 0 } name ? name : CultureInfo.CurrentCulture.Name;
    }

    /// <summary>Where Windows sends a public address, against the adapter that should carry it.</summary>
    internal static DestinationRoute PublicRoute(NetworkInterface adapter) =>
        new NativeNetworkEvidence().InspectRoute(IPAddress.Parse("1.1.1.1"), GetIpv4InterfaceIndex(adapter));

    private static bool HasFakeIpAddress(NetworkInterface item) =>
        item.GetIPProperties().UnicastAddresses.Any(addr =>
            addr.Address.AddressFamily == AddressFamily.InterNetwork &&
            addr.Address.ToString().StartsWith("198.18.", StringComparison.Ordinal));

    private static bool HasValidIpv4Address(NetworkInterface item) =>
        item.GetIPProperties().UnicastAddresses.Any(addr =>
            addr.Address.AddressFamily == AddressFamily.InterNetwork &&
            !addr.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));

    private static int GetIpv4InterfaceIndex(NetworkInterface item)
    {
        try
        {
            return item.GetIPProperties().GetIPv4Properties()?.Index ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    private async Task<ClashAuditResult?> InspectClashNullableAsync(
        ClaudeDamnConfig config,
        CancellationToken cancellationToken) =>
        await _clashInspector.InspectAsync(config, cancellationToken);

    private async Task<HelperStatusSnapshot> QueryHelperAndWfpAsync(
        NetworkInterface? adapter,
        ClaudeDamnConfig config,
        CancellationToken cancellationToken)
    {
        if (_helperStatusProvider is not null)
        {
            try
            {
                var helperStatus = await _helperStatusProvider(adapter?.Id ?? string.Empty, config.WfpAllowLoopback, cancellationToken);
                if (helperStatus is not null)
                {
                    if (config.ManagedGatewayEnabled)
                        return RequireManagedGateway(helperStatus, adapter?.Name, config.WfpAllowLoopback);
                    var wfpState = string.IsNullOrWhiteSpace(helperStatus.WfpState)
                        ? (await QueryWfpStateDirectAsync(adapter, config)).State
                        : helperStatus.WfpState;
                    var wfpDetail = !string.IsNullOrWhiteSpace(helperStatus.WfpDetail)
                        ? helperStatus.WfpDetail
                        : FormatWfpDetail(wfpState, config.WfpStrictEnabled, config.WfpAllowLoopback);
                    return helperStatus with { WfpState = wfpState, WfpDetail = wfpDetail };
                }
            }
            catch
            {
            }
        }

        if (config.ManagedGatewayEnabled)
            return new(false, "托管网关助手离线", "unavailable", "无法确认托管 TUN，已拒绝使用其他网卡", false, 0, "");
        var (directState, directDetail) = await QueryWfpStateAsync(adapter, config, cancellationToken);
        return new HelperStatusSnapshot(
            HelperAlive: false,
            HelperDetail: "管理员助手未配置或命名管道无响应",
            WfpState: directState,
            WfpDetail: directDetail,
            FirewallApiOk: false,
            FirewallActiveRuleCount: 0,
            FirewallDetail: "管理员助手离线，无法核验防火墙规则");
    }

    internal static HelperStatusSnapshot RequireManagedGateway(HelperStatusSnapshot status, string? name, bool loopback) =>
        status.HelperAlive && status.GatewayReady && !loopback &&
        string.Equals(name, ClaudeDamnConfig.GatewayAdapter, StringComparison.OrdinalIgnoreCase)
            ? status with { WfpDetail = "托管 TUN 在线 · " + status.WfpDetail }
            : status with { WfpState = "unavailable", WfpDetail = "未确认助手托管的 TUN 和接口绑定，请检查 gateway-status" };

    private async Task<(string State, string Detail)> QueryWfpStateAsync(
        NetworkInterface? adapter,
        ClaudeDamnConfig config,
        CancellationToken cancellationToken)
    {
        if (_wfpStatusProvider is not null)
        {
            try
            {
                var raw = await _wfpStatusProvider(adapter?.Id ?? string.Empty, config.WfpAllowLoopback, cancellationToken);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return (raw, FormatWfpDetail(raw, config.WfpStrictEnabled, config.WfpAllowLoopback));
                }
            }
            catch
            {
            }
        }

        return await QueryWfpStateDirectAsync(adapter, config);
    }

    private static Task<(string State, string Detail)> QueryWfpStateDirectAsync(
        NetworkInterface? adapter,
        ClaudeDamnConfig config)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(("off", "非 Windows 环境"));
        }

        try
        {
            using var policy = new WfpNetworkPolicy();
            if (policy.Status(null, Array.Empty<string>(), 0, config.WfpAllowLoopback) == "off")
            {
                return Task.FromResult(("off", FormatWfpDetail("off", config.WfpStrictEnabled, config.WfpAllowLoopback)));
            }

            if (adapter is null || !Guid.TryParse(adapter.Id, out var guid))
            {
                return Task.FromResult(("stale", "已写入 WFP 规则，但当前未识别到匹配 TUN 接口"));
            }

            var install = ClaudeInstallDiscovery.Discover();
            var luid = WfpNetworkPolicy.InterfaceLuid(guid);
            var status = policy.Status(install.PackageFamilyName, install.NetworkPaths, luid, config.WfpAllowLoopback);
            return Task.FromResult((status, FormatWfpDetail(status, config.WfpStrictEnabled, config.WfpAllowLoopback)));
        }
        catch
        {
            return Task.FromResult(("unavailable", "无法直接读取 WFP 状态（请确认管理员助手在线）"));
        }
    }

    private static string FormatWfpDetail(string state, bool strictEnabled, bool allowLoopback) => state switch
    {
        "active" => allowLoopback
            ? "WFP 内核出站白名单已生效（仅允许指定 TUN + 回环）"
            : "WFP 内核出站白名单已生效（仅允许指定 TUN，拦截直连与回环）",
        "stale" => "WFP 规则已过期（Claude 路径、TUN 接口或回环策略已变化），请刷新 WFP 规则",
        "off" => strictEnabled
            ? "已开启 WFP 严格模式但规则尚未生效，请点击启用/刷新 WFP 出站锁"
            : "未启用 WFP 内核出站锁（当前由防火墙急停 + 进程监控守护）",
        _ => "无法验证 WFP 内核策略状态"
    };

    public static (bool Configured, string RedactedProxyUri) DetectSystemProxy(Uri? probeUri = null)
    {
        try
        {
            var target = probeUri ?? new Uri("https://www.cloudflare.com/cdn-cgi/trace");
            var proxy = WebRequest.GetSystemWebProxy();
            if (proxy is null || proxy.IsBypassed(target))
            {
                return (false, string.Empty);
            }

            var resolved = proxy.GetProxy(target);
            if (resolved is null || Uri.Compare(resolved, target, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return (false, string.Empty);
            }

            return (true, $"{resolved.Scheme}://{resolved.Host}:{resolved.Port}");
        }
        catch
        {
            return (false, string.Empty);
        }
    }

    private static Task<TraceResolution> ProbeIpv4EgressMultiSourceAsync(CancellationToken cancellationToken) =>
        ProbeIpv4EgressMultiSourceAsync(Http, cancellationToken);

    private static async Task<TraceResolution> ProbeIpv4EgressMultiSourceAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<string>();

        // 1. Cloudflare trace (2 attempts)
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var cf = await TryGetCloudflareTraceAsync(client, AddressFamily.InterNetwork, cancellationToken);
            if (!string.IsNullOrWhiteSpace(cf.Ip) && !string.IsNullOrWhiteSpace(cf.Country))
            {
                return cf;
            }

            if (attempt == 1 && !string.IsNullOrWhiteSpace(cf.Detail))
            {
                diagnostics.Add($"cloudflare: {cf.Detail}");
            }
            else if (attempt == 0)
            {
                await Task.Delay(350, cancellationToken);
            }
        }

        // 2. Fallback JSON endpoints: ipinfo -> ipwho.is -> api.ip.sb
        var jsonSources = new[]
        {
            ("ipinfo.io", "https://ipinfo.io/json", "ip", new[] { "country" }),
            ("ipwho.is", "https://ipwho.is/", "ip", new[] { "country_code", "country" }),
            ("api.ip.sb", "https://api.ip.sb/geoip", "ip", new[] { "country_code", "country" })
        };

        foreach (var (name, url, ipField, countryFields) in jsonSources)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.UserAgent.ParseAdd("claude-damn/2.0");
                    using var response = await client.SendAsync(request, cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (attempt == 1) diagnostics.Add($"{name}: HTTP {(int)response.StatusCode}");
                        continue;
                    }

                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    using var doc = JsonDocument.Parse(body);
                    var ip = doc.RootElement.TryGetProperty(ipField, out var ipProp)
                        ? ipProp.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    var country = string.Empty;
                    foreach (var cfField in countryFields)
                    {
                        if (doc.RootElement.TryGetProperty(cfField, out var cProp) &&
                            cProp.ValueKind == JsonValueKind.String)
                        {
                            country = cProp.GetString()?.Trim().ToUpperInvariant() ?? string.Empty;
                            if (country.Length == 2)
                            {
                                break;
                            }
                        }
                    }

                    if (ClaudeEgress.IsPublicTarget(ip) && ValidCountryCode(country))
                    {
                        return new TraceResolution(ip, country, string.Empty, name);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (attempt == 1)
                    {
                        diagnostics.Add($"{name}: {ex.GetType().Name}");
                    }
                    else
                    {
                        await Task.Delay(350, cancellationToken);
                    }
                }
            }
        }

        return new TraceResolution(
            string.Empty,
            string.Empty,
            diagnostics.Count == 0 ? "多源出口探测均失败" : string.Join("；", diagnostics),
            string.Empty);
    }

    internal static bool ValidCountryCode(string? country) =>
        country is { Length: 2 } && country.All(char.IsAsciiLetterUpper) && country != "XX";

    private static bool ValidTraceAddress(string text, IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork) return ClaudeEgress.IsPublicTarget(text);
        var bytes = address.GetAddressBytes();
        // Global unicast (2000::/3), excluding documentation prefixes.
        return address.ScopeId == 0 && (bytes[0] & 0xe0) == 0x20 &&
            bytes is not ([0x20, 0x01, 0x0d, 0xb8, ..] or [0x3f, 0xff, < 0x10, ..]);
    }

    internal static async Task<TraceResolution> TryGetCloudflareTraceAsync(
        HttpClient client,
        AddressFamily addressFamily,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.cloudflare.com/cdn-cgi/trace");
            request.Headers.UserAgent.ParseAdd("claude-damn/2.0");
            using var response = await client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var values = body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());
            var ip = values.GetValueOrDefault("ip", string.Empty);
            var country = values.GetValueOrDefault("loc", string.Empty).ToUpperInvariant();
            // Only a genuine IPv4 trace on the IPv6 path can support the no-IPv6 verdict.
            if (!ValidCountryCode(country) || !IPAddress.TryParse(ip, out var parsedIp) ||
                !ValidTraceAddress(ip, parsedIp))
                return new TraceResolution("", "", "出口服务未返回有效的公网地址和国家代码", "cloudflare");
            if (parsedIp.AddressFamily != addressFamily)
            {
                var familyName = addressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
                return new TraceResolution(
                    string.Empty,
                    country,
                    $"{familyName} 连接已建立，但出口服务返回的地址不是 {familyName}",
                    "cloudflare");
            }

            return new TraceResolution(
                ip,
                country,
                addressFamily == AddressFamily.InterNetworkV6
                    ? "已通过 VPN IPv6 路由取得公网 IPv6 出口"
                    : string.Empty,
                "cloudflare");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var familyName = addressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            return new TraceResolution(
                string.Empty,
                string.Empty,
                $"{familyName} 出口探测失败：{exception.GetType().Name}",
                string.Empty);
        }
    }

    private static async Task<(IReadOnlyList<string> Ips, string Detail)> ProbeClaudeDnsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var addresses = (await Dns.GetHostAddressesAsync("claude.ai", cancellationToken))
                .Where(addr => addr.AddressFamily == AddressFamily.InterNetwork)
                .Select(addr => addr.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (addresses.Length == 0)
            {
                return (Array.Empty<string>(), "claude.ai 未解析到 IPv4 记录");
            }

            var isFakeIp = addresses.All(ip => ip.StartsWith("198.18.", StringComparison.Ordinal));
            var detail = isFakeIp
                ? $"claude.ai 解析到 Fake-IP（{string.Join(", ", addresses)}），已走代理隧道"
                : $"claude.ai 解析为 {string.Join(", ", addresses)}";
            return (addresses, detail);
        }
        catch (Exception ex)
        {
            return (Array.Empty<string>(), $"claude.ai DNS 解析失败：{ex.Message}");
        }
    }

    private static async Task<(string Org, string Type, string Detail)> ProbeAsnAsync(
        string exitIp,
        CancellationToken cancellationToken)
    {
        var org = string.Empty;
        var asnType = string.Empty;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://ipinfo.io/{Uri.EscapeDataString(exitIp)}/json");
            req.Headers.UserAgent.ParseAdd("claude-damn/2.0");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var resp = await Http.SendAsync(req, timeout.Token);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(timeout.Token);
                using var doc = JsonDocument.Parse(body);
                var returnedIp = doc.RootElement.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() : string.Empty;
                if (string.Equals(returnedIp, exitIp, StringComparison.OrdinalIgnoreCase) &&
                    doc.RootElement.TryGetProperty("org", out var orgEl))
                {
                    org = orgEl.GetString()?.Trim() ?? string.Empty;
                }
            }
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(org))
        {
            return (string.Empty, string.Empty, "未获取到 ASN 归属信息");
        }

        var match = Regex.Match(org, @"^AS(\d+)\s", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var asn = match.Groups[1].Value;
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"https://www.peeringdb.com/api/net?asn={asn}&fields=asn,info_type");
                req.Headers.UserAgent.ParseAdd("claude-damn/2.0");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                using var resp = await Http.SendAsync(req, timeout.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(timeout.Token);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("data", out var dataProp) &&
                        dataProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataProp.EnumerateArray())
                        {
                            var itemAsn = item.TryGetProperty("asn", out var aEl) ? aEl.ToString() : string.Empty;
                            if (string.Equals(itemAsn, asn, StringComparison.Ordinal))
                            {
                                asnType = item.TryGetProperty("info_type", out var tEl)
                                    ? tEl.GetString()?.Trim() ?? string.Empty
                                    : string.Empty;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        var detail = string.Equals(asnType, "Cable/DSL/ISP", StringComparison.OrdinalIgnoreCase)
            ? $"ISP（{org}）；注：ASN 类型不等于具体 IP 住宅认证"
            : !string.IsNullOrWhiteSpace(asnType)
                ? $"{asnType}（{org}）；请核实节点是否为数据中心/机房"
                : $"网络类型未确认（{org}）";

        return (org, asnType, detail);
    }

    private static (string Language, string Source) ReadClaudeClientLanguage()
    {
        var install = ClaudeInstallDiscovery.Discover();
        var candidates = new List<string> { Path.Combine(install.ActiveDataPath, "config.json") };
        if (!string.IsNullOrWhiteSpace(install.MsixDataPath))
        {
            var msixConfig = Path.Combine(install.MsixDataPath, "config.json");
            if (!candidates.Contains(msixConfig, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(msixConfig);
            }
        }

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var raw = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("locale", out var localeProp) &&
                    localeProp.ValueKind == JsonValueKind.String)
                {
                    var locale = localeProp.GetString()?.Trim() ?? string.Empty;
                    if (Regex.IsMatch(locale, @"^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$", RegexOptions.IgnoreCase))
                    {
                        return (locale, path);
                    }
                }
            }
            catch
            {
            }
        }

        return (string.Empty, string.Empty);
    }

    private static bool HasIpv6Route(NetworkInterface? adapter, int ipv6Index, IReadOnlyList<NativeRoute> routes)
    {
        if (adapter is null || adapter.OperationalStatus != OperationalStatus.Up)
        {
            return false;
        }

        var properties = adapter.GetIPProperties();
        var hasIpv6Address = properties.UnicastAddresses.Any(address =>
            address.Address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !address.Address.IsIPv6LinkLocal &&
            !address.Address.IsIPv6Multicast &&
            !IPAddress.IsLoopback(address.Address));
        var hasIpv6Gateway = properties.GatewayAddresses.Any(address =>
            address.Address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !address.Address.IsIPv6Multicast);
        return HasAdapterPublicIpv6Route(hasIpv6Address, hasIpv6Gateway, ipv6Index, routes);
    }

    public static IReadOnlyList<string> InspectPublicIpv6Routes(NetworkInterface? vpnAdapter)
    {
        var evidence = new NativeNetworkEvidence().CaptureRoutes(DateTimeOffset.UtcNow);
        if (!evidence.Observation.Succeeded) throw new InvalidOperationException(evidence.Observation.Error);
        var vpnIndex = vpnAdapter is not null ? GetIpv6InterfaceIndex(vpnAdapter) : -1;
        var names = NetworkInterface.GetAllNetworkInterfaces().GroupBy(GetIpv6InterfaceIndex)
            .ToDictionary(group => group.Key, group => group.First().Name);
        return evidence.Routes.Where(route => route.InterfaceIndex != vpnIndex &&
                route.Prefix.AddressFamily == AddressFamily.InterNetworkV6 &&
                IsPublicOrNat64Ipv6Prefix(route.Prefix.GetAddressBytes(), route.PrefixLength))
            .Select(route => names.GetValueOrDefault(route.InterfaceIndex, $"ifIndex={route.InterfaceIndex}"))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool IsPublicOrNat64Ipv6Prefix(byte[] addressBytes, int prefixLength)
    {
        if (addressBytes.Length != 16)
        {
            return false;
        }

        // Default route ::/0 or global unicast 2000::/3
        var bits = Math.Min(Math.Max(prefixLength, 0), 3);
        var mask = bits == 0 ? 0 : (0xFF << (8 - bits)) & 0xFF;
        if ((addressBytes[0] & mask) == (0x20 & mask))
        {
            return true;
        }

        // Well-known NAT64 prefix 64:ff9b::/96 or 64:ff9b:1::/48
        if (addressBytes[0] == 0x00 && addressBytes[1] == 0x64 &&
            addressBytes[2] == 0xFF && addressBytes[3] == 0x9B)
        {
            return true;
        }

        return false;
    }

    private static int GetIpv6InterfaceIndex(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GetIPv6Properties()?.Index ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    private static HashSet<int> GetIpv4DefaultRouteInterfaceIndexes()
    {
        var result = new HashSet<int>();
        if (!OperatingSystem.IsWindows())
        {
            return result;
        }

        if (GetIpForwardTable2(2 /* AF_INET */, out var tablePtr) != 0 || tablePtr == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            var numEntries = Marshal.ReadInt32(tablePtr);
            const int offset = 8;
            const int rowSize = 104;
            for (var i = 0; i < numEntries; i++)
            {
                var rowPtr = IntPtr.Add(tablePtr, offset + i * rowSize);
                var prefixLen = Marshal.ReadByte(rowPtr, 40);
                var destIpv4 = Marshal.ReadInt32(rowPtr, 16);
                if (prefixLen == 0 && destIpv4 == 0)
                {
                    result.Add(Marshal.ReadInt32(rowPtr, 8));
                }
            }
        }
        catch
        {
        }
        finally
        {
            FreeMibTable(tablePtr);
        }

        return result;
    }

    private async Task<HttpsBatch> ProbeClaudeHttpsAsync(
        ClaudeDamnConfig config, string exitIp, CancellationToken cancellationToken, bool force = false)
    {
        // Reuse the process-matched controller snapshot. Other apps must not expand our probe list.
        var observed = _liveRoutes is { Collected: true } ? _liveRoutes.HttpsRoutes : null;
        var domains = AuditTargets(config, observed?.Keys ?? []);
        var reasons = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var baseline = string.IsNullOrWhiteSpace(config.ExpectedExitIp) ? exitIp : config.ExpectedExitIp.Trim();
        var exits = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        using var client = CreateHttpClient(AddressFamily.InterNetwork, false, (address, proxy) =>
        {
            if (!ShouldRequireTunRoute(address) || IPAddress.IsLoopback(address))
                throw new ProbeRouteException("拒绝本地地址");
            ValidateProbeRoute(address, proxy);
        }, followRedirects: false);
        client.MaxResponseContentBufferSize = 8192;
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(domains.Distinct(StringComparer.OrdinalIgnoreCase),
            new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = cancellationToken }, async (domain, token) =>
        {
            if (!force && _httpsCooldown.IsCooling(domain, _clock.UtcNow))
            {
                reasons[domain] = "冷却中，未发起回显";
                results[domain] = "cooldown";
                return;
            }
            var traceTask = ProbeExitAsync(client, domain, token);
            var status = string.Empty;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var path = domain.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase)
                        ? "/v1/models"
                        : "/";
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{domain}{path}");
                    request.Headers.UserAgent.ParseAdd("claude-damn/2.0");
                    using var response = await client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        token);
                    status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                    break;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    status = ClaudeHttpsResult.FailureCode(exception);
                }

                if (attempt == 0)
                {
                    await Task.Delay(350, token);
                }
            }

            var trace = await traceTask;
            if (trace.Ip is { } ip) exits[domain] = ip;
            else reasons[domain] = trace.Reason;
            token.ThrowIfCancellationRequested();
            _httpsCooldown.Record(domain, ClaudeHttpsResult.HasResponse(status), _clock.UtcNow);
            results[domain] = status;
        });
        return new(results, new(baseline, observed is not null, exits, reasons));
    }

    private static async Task<IReadOnlyList<StunResult>> ProbeStunAsync(
        IReadOnlyList<(string Host, int Port)> servers,
        bool probeIpv6,
        CancellationToken cancellationToken)
    {
        var groups = await Task.WhenAll(
            servers.SelectMany(server =>
            {
                var families = probeIpv6
                    ? new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 }
                    : new[] { AddressFamily.InterNetwork };
                return families.Select(family =>
                    ProbeOneStunAsync(server.Host, server.Port, family, cancellationToken));
            }));
        return groups.SelectMany(group => group).ToArray();
    }

    private static async Task<StunResult[]> ProbeOneStunAsync(
        string host,
        int port,
        AddressFamily addressFamily,
        CancellationToken cancellationToken)
    {
        try
        {
            var addresses = (await Dns.GetHostAddressesAsync(host, cancellationToken))
                .Where(item => item.AddressFamily == addressFamily)
                .Distinct()
                .ToArray();
            if (addresses.Length == 0)
            {
                return [new(host, port, "unknown", string.Empty, $"未取得 {FormatAddressFamily(addressFamily)} 地址")];
            }

            var targetAddresses = addresses.Take(4).ToArray();
            var probeResults = await Task.WhenAll(
                targetAddresses.Select(address => ProbeStunAddressAsync(host, port, address, addressFamily, cancellationToken)));
            // A later answer can expose a second egress even when the first answer matches.
            var answers = probeResults.Where(r => r.Status == "ok").DistinctBy(r => r.Address).ToArray();
            if (answers.Length > 0) return answers;
            var details = DeduplicateStunDetails(probeResults.Select(r => r.Detail));
            return [new(host, port, "unknown", string.Empty, details)];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return [new(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} STUN 超时")];
        }
        catch (SocketException exception)
        {
            return [new(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} DNS 解析失败（{exception.SocketErrorCode}）")];
        }
        catch (Exception exception)
        {
            return [new(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} {exception.GetType().Name}")];
        }
    }

    private static async Task<StunResult> ProbeStunAddressAsync(
        string host,
        int port,
        IPAddress address,
        AddressFamily addressFamily,
        CancellationToken cancellationToken)
    {
        try
        {
            using var udp = new UdpClient(addressFamily);
            var transaction = new byte[12];
            System.Security.Cryptography.RandomNumberGenerator.Fill(transaction);
            var request = new byte[20];
            request[0] = 0x00;
            request[1] = 0x01;
            request[4] = 0x21;
            request[5] = 0x12;
            request[6] = 0xA4;
            request[7] = 0x42;
            Buffer.BlockCopy(transaction, 0, request, 8, 12);

            ValidateProbeRoute(address, systemProxy: false);
            cancellationToken.ThrowIfCancellationRequested();
            await udp.SendAsync(request, request.Length, new IPEndPoint(address, port));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var received = await udp.ReceiveAsync(timeout.Token);
            var mapped = received.RemoteEndPoint.Equals(new IPEndPoint(address, port))
                ? ParseMappedAddress(received.Buffer, transaction) : null;
            return mapped is null
                ? new StunResult(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} 响应未包含有效映射地址")
                : new StunResult(host, port, "ok", mapped, $"{FormatAddressFamily(addressFamily)} 收到 STUN 映射地址");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return new StunResult(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} STUN 超时");
        }
        catch (Exception exception)
        {
            return new StunResult(host, port, "unknown", string.Empty, $"{FormatAddressFamily(addressFamily)} {exception.GetType().Name}");
        }
    }

    internal static string? ParseMappedAddress(byte[] response, byte[] transaction)
    {
        if (response.Length < 20 || transaction.Length != 12 || response[0] != 1 || response[1] != 1 ||
            ((response[2] << 8) | response[3]) != response.Length - 20 || response.Length % 4 != 0 ||
            !response.AsSpan(4, 4).SequenceEqual(new byte[] { 0x21, 0x12, 0xA4, 0x42 }) ||
            !response.AsSpan(8, 12).SequenceEqual(transaction))
        {
            return null;
        }

        for (var position = 20; position + 4 <= response.Length;)
        {
            var type = (response[position] << 8) | response[position + 1];
            var length = (response[position + 2] << 8) | response[position + 3];
            if (position + 4 + length > response.Length)
            {
                return null;
            }

            if ((type == 0x0001 || type == 0x0020) && length >= 8 && response[position + 5] == 0x01)
            {
                var bytes = new byte[4];
                Buffer.BlockCopy(response, position + 8, bytes, 0, 4);
                if (type == 0x0020)
                {
                    var cookie = new byte[] { 0x21, 0x12, 0xA4, 0x42 };
                    for (var index = 0; index < 4; index++)
                    {
                        bytes[index] ^= cookie[index];
                    }
                }

                return new IPAddress(bytes).ToString();
            }

            if ((type == 0x0001 || type == 0x0020) && length >= 20 && response[position + 5] == 0x02)
            {
                var bytes = new byte[16];
                Buffer.BlockCopy(response, position + 8, bytes, 0, 16);
                if (type == 0x0020)
                {
                    var cookie = new byte[] { 0x21, 0x12, 0xA4, 0x42 };
                    for (var index = 0; index < 4; index++)
                    {
                        bytes[index] ^= cookie[index];
                    }

                    for (var index = 0; index < 12; index++)
                    {
                        bytes[index + 4] ^= transaction[index];
                    }
                }

                return new IPAddress(bytes).ToString();
            }

            position += 4 + length + ((4 - (length % 4)) % 4);
        }

        return null;
    }

    private static string FormatAddressFamily(AddressFamily addressFamily) =>
        addressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";

    internal static string DeduplicateStunDetails(IEnumerable<string> rawDetails)
    {
        var distinct = rawDetails
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return distinct.Length == 0 ? "STUN 超时" : string.Join("；", distinct);
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);

    internal static HttpClient CreateHttpClient(AddressFamily addressFamily, bool useSystemProxy,
        Action<IPAddress, bool>? routeValidator = null, bool followRedirects = true)
    {
        var handler = new SocketsHttpHandler { UseProxy = useSystemProxy, AllowAutoRedirect = followRedirects, UseCookies = followRedirects, PooledConnectionLifetime = TimeSpan.Zero };

        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken))
                .Where(item => item.AddressFamily == addressFamily)
                .Distinct()
                .ToArray();
            if (addresses.Length == 0)
                throw new HttpRequestException(HttpRequestError.NameResolutionError, $"没有找到 {addressFamily} 出口地址");

            Exception? lastException = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    (routeValidator ?? ValidateProbeRoute)(address, useSystemProxy);
                    using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    attemptTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), attemptTimeout.Token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception exception)
                {
                    lastException = exception;
                    socket.Dispose();
                }
            }

            throw new HttpRequestException($"无法连接 {context.DnsEndPoint.Host} 的 {addressFamily} 地址", lastException);
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    internal sealed record TraceResolution(string Ip, string Country, string Detail, string Source = "")
    {
        public static TraceResolution Empty { get; } = new(string.Empty, string.Empty, string.Empty, string.Empty);
    }
}
