using System.Globalization;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private GatewayHealth? _gatewayHealth;
    private DateTimeOffset _gatewayProbeAt;

    private async Task<NetworkSnapshot> CaptureIndependentAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
        bool full, CancellationToken token)
    {
        ActiveProbeRoute.Value = null;
        var helper = _helperStatusProvider is null
            ? await ClaudeDamnHelperClient.QueryStatusAsync("", false, token)
            : await _helperStatusProvider("", false, token);
        var now = _clock.UtcNow;
        GatewayHealth health = new(false, "独立网关未就绪，请检查 gateway-status");
        if (helper is { HelperAlive: true, WfpState: "active", FirewallPolicyEffective: true } &&
            !config.ManagedGatewayEnabled && config.WfpStrictEnabled && !config.WfpAllowLoopback &&
            !config.ClaudeRoutingEnabled && !config.BlockDesktopTelemetry)
        {
            try
            {
                if (!full && _gatewayHealth is { Ready: true } cached && now >= _gatewayProbeAt &&
                    now - _gatewayProbeAt < TimeSpan.FromSeconds(45))
                {
                    var status = await ClaudeDamnHelperClient.SendAsync("gateway-flow", token);
                    if (status.TryGetProperty("flow", out var flow) && flow.ValueKind == JsonValueKind.Object &&
                        flow.GetProperty("Session").GetGuid() == cached.Session) health = cached;
                }
                if (!health.Ready)
                {
                    var reply = await ClaudeDamnHelperClient.SendAsync("gateway-probe", token);
                    if (reply.TryGetProperty("health", out var value)) health = value.Deserialize<GatewayHealth>() ?? health;
                    else health = new(false, "上游连接失败，无法验证独立网关出口");
                    _gatewayProbeAt = now;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "独立网关未响应或返回了无效数据"); }
        }
        var changed = health.Session != _gatewayHealth?.Session;
        _gatewayHealth = health;
        var table = _nativeEvidence.CaptureConnections(processes, now);
        var observations = new Dictionary<string, CollectionObservation>
        {
            [ClaudeDamnCheckIds.ClaudeProcess] = new(true, now),
            [ClaudeDamnCheckIds.ProxyClient] = new(health.Ready, now),
            [ClaudeDamnCheckIds.DefaultRoute] = new(health.Ready, now),
            [ClaudeDamnCheckIds.WfpPolicy] = new(helper?.WfpState == "active", now),
            [ClaudeDamnCheckIds.HelperService] = new(helper != null, now),
            [ClaudeDamnCheckIds.FirewallReadiness] = new(helper?.FirewallPolicyEffective == true, now),
            [ClaudeDamnCheckIds.ActiveConnections] = table.Observation,
            [ClaudeDamnCheckIds.EgressIp] = new(health.Ready, health.Ready ? _gatewayProbeAt : now, IsCached: health.Ready && now != _gatewayProbeAt)
        };
        return new("", "", "127.0.0.1", "", health.Ip, health.Country, "", "", [], [],
            table.Tcp.Select(t => $"{t.RemoteAddress}:{t.RemotePort}").ToArray(), false, new Dictionary<string,string>(),
            ProxyClientName: "Claude 独立网关", ProxyClientAlive: health.Ready, ProxyClientDetail: health.Detail,
            ProxyPathSkipped: !health.Ready, LocalPolicyPending: !health.Ready, Ipv4ProbeDetail: health.Detail,
            ExitIpSource: "SOCKS5 上游探测", CurrentLocale: CultureInfo.CurrentCulture.Name,
            ExpectedLocale: config.ExpectedLocale ?? CountryDefaults.GetExpectedLocale(config.ExpectedExitCountry ?? health.Country),
            WfpPolicyState: helper?.WfpState ?? "unavailable", WfpPolicyDetail: helper?.WfpDetail ?? "",
            HelperAlive: helper?.HelperAlive == true, HelperDetail: helper?.HelperDetail ?? "",
            FirewallApiOk: helper?.FirewallApiOk == true, FirewallPolicyEffective: helper?.FirewallPolicyEffective,
            FirewallDetail: helper?.FirewallDetail ?? "", FirewallActiveRuleCount: helper?.FirewallActiveRuleCount ?? 0,
            TcpOnlyState: helper?.TcpOnlyState, TcpOnlyDetail: helper?.TcpOnlyDetail ?? "",
            Observations: observations, TcpEndpoints: table.Tcp, UdpEndpoints: table.Udp, CapturedAt: now,
            ContextChanged: changed, IndependentGateway: health);
    }
}
