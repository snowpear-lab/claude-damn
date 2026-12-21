using System.Globalization;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private Guid? _gatewaySession;

    internal async Task<GatewayHealth> ReadGatewayHealthAsync(bool full,
        Func<string, CancellationToken, Task<JsonElement>> send, CancellationToken token)
    {
        // Only an explicit full check should interrupt the Helper's retry backoff.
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
        if (!health.Ready) return health;
        if (health.CheckedAt == null) return new(false, GatewayHealth.UpdateHelper);
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            health.Session == Guid.Empty || !health.IsFresh(_clock.UtcNow))
            return new(false, "出口探测已过期或未通过核验，请重新自检");
        return health;
    }

    private async Task<NetworkSnapshot> CaptureIndependentAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
        bool full, CancellationToken token)
    {
        ActiveProbeRoute.Value = null;
        var helper = _helperStatusProvider is null
            ? await ClaudeDamnHelperClient.QueryStatusAsync("", false, token)
            : await _helperStatusProvider("", false, token);
        GatewayHealth health = new(false, "独立网关未就绪，请检查 gateway-status");
        if (helper is { HelperAlive: true, WfpState: "active", FirewallPolicyEffective: true } &&
            !config.ManagedGatewayEnabled && config.WfpStrictEnabled && !config.WfpAllowLoopback &&
            !config.ClaudeRoutingEnabled && !config.BlockDesktopTelemetry)
        {
            try
            {
                health = await ReadGatewayHealthAsync(full, static (command, ct) =>
                    ClaudeDamnHelperClient.SendAsync(command, ct), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { health = new(false, "独立网关未响应或返回了无效数据"); }
        }
        var now = _clock.UtcNow;
        var changed = health.Session != _gatewaySession;
        _gatewaySession = health.Session;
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
            [ClaudeDamnCheckIds.EgressIp] = new(health.Ready, health.CheckedAt ?? now, IsCached: health.Ready && !full)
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
