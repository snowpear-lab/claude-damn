using System.Net;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private sealed record ReputationSample(string Ip, IpReputationConfig Settings, Guid? GatewaySession,
        IpReputationRecord? Record, CollectionObservation Observation);

    private ReputationSample? _lastReputation;

    internal Func<string, CancellationToken, Task<JsonElement>> GatewayRequest { get; init; } =
        static (command, token) => ClaudeDamnHelperClient.SendAsync(command, token);
    internal Func<GatewayUpstream, HttpClient> GatewayProbeClient { get; init; } =
        static upstream => upstream.CreateProbeClient();

    private static void RecordReputation(IDictionary<string, CollectionObservation> observations,
        CollectionObservation? observation)
    {
        foreach (var id in ClaudeDamnCheckIds.IpReputationIds)
        {
            if (observation is null) observations.Remove(id);
            else observations[id] = observation;
        }
    }

    private async Task<ReputationSample?> CaptureReputationAsync(ClaudeDamnConfig config, string ip,
        CancellationToken token, GatewayHealth? gateway = null)
    {
        token.ThrowIfCancellationRequested();
        var now = _clock.UtcNow;
        if (config.IpReputation is not { } settings || string.IsNullOrWhiteSpace(settings.Url) ||
            ClaudeDamnCheckIds.IpReputationIds.All(config.IsCheckDisabled) || string.IsNullOrWhiteSpace(ip) ||
            config.IndependentGatewayEnabled != (gateway != null) ||
            (gateway != null && (gateway.Ip != ip || !gateway.MatchesPolicy(config) ||
                gateway.Session == Guid.Empty || !gateway.IsFresh(now))))
            return _lastReputation = null;

        if (config.IsCheckDisabled(ClaudeDamnCheckIds.IpRepBlacklist)) settings = settings with { QueryDrop = false };
        // Only an explicit request may send the exit IP to a provider. Every other
        // check repeats the last answer for this exit, with its real collection time.
        if (!config.RefreshReputation)
        {
            if (_lastReputation is { } last && last.Ip == ip && last.Settings == settings &&
                last.GatewaySession == gateway?.Session &&
                (last.Record is { } kept ? IpReputationService.IsFresh(kept, settings, now)
                    : now >= last.Observation.ObservedAt && now - last.Observation.ObservedAt < TimeSpan.FromHours(1)))
                return last with { Observation = last.Observation with { IsCached = true } };
            return _lastReputation = _ipReputationService.ReadFresh(ip, settings, now) is { } stored
                ? new(ip, settings, gateway?.Session, stored, new(true, stored.CheckedAt, IsCached: true)) : null;
        }

        var (record, error) = gateway is null
            ? await _ipReputationService.LookupAsync(ip, settings, now, token)
            : await LookupGatewayReputationAsync(gateway, settings, now, token);
        token.ThrowIfCancellationRequested();
        var sample = new ReputationSample(ip, settings, gateway?.Session, record,
            new(record != null, record?.CheckedAt ?? _clock.UtcNow, error));
        if (gateway is null) _lastReputation = sample;
        return sample;
    }

    private async Task<GatewayUpstream?> VerifiedUpstreamAsync(GatewayHealth expected, CancellationToken token)
    {
        var reply = await GatewayRequest("gateway-status", token);
        if (reply.GetProperty("ok").ValueKind != JsonValueKind.True ||
            reply.GetProperty("mode").GetString() != "claude-only" ||
            reply.GetProperty("online").ValueKind != JsonValueKind.True ||
            reply.GetProperty("wfpState").GetString() != "active" ||
            reply.GetProperty("flow").Deserialize<GatewayFlow>() is not { Health: { Ready: true } latest } flow ||
            flow.Session != expected.Session || latest.Session != expected.Session ||
            latest.Ip != expected.Ip || latest.Country != expected.Country || !latest.IsFresh(_clock.UtcNow) ||
            !IPEndPoint.TryParse(flow.Upstream, out var endpoint) || endpoint.ToString() != flow.Upstream)
            return null;
        var upstream = new GatewayUpstream(endpoint.Address.ToString(), endpoint.Port) { ExitOnly = flow.ExitOnly };
        upstream.ValidateIndependent();
        return upstream;
    }

    private async Task<(IpReputationRecord? Record, string Error)> LookupGatewayReputationAsync(
        GatewayHealth gateway, IpReputationConfig settings, DateTimeOffset now, CancellationToken token)
    {
        // Keep provider URLs and keys in the unprivileged client. Never fall back
        // to the system proxy or the ordinary TUN client in independent mode.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var upstream = await VerifiedUpstreamAsync(gateway, timeout.Token);
            if (upstream is null) return (null, "独立网关上游或出口未通过核验，已跳过信誉查询");
            using var client = GatewayProbeClient(upstream);
            var result = await _ipReputationService.WithClient(client).LookupAsync(
                gateway.Ip, settings, now, timeout.Token, deferCacheWrite: true);
            if (result.Record != null && (await VerifiedUpstreamAsync(gateway, timeout.Token) != upstream ||
                !gateway.IsFresh(_clock.UtcNow)))
                return (null, "查询期间网关会话或出口已变化，请重新检测");
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (null, "独立网关信誉查询超时，请稍后复检");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or
            KeyNotFoundException or ArgumentException or UnauthorizedAccessException or TimeoutException)
        {
            return (null, "未能核验独立网关上游，已跳过信誉查询");
        }
    }
}
