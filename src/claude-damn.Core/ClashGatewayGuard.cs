using System.Net;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed class GatewayRouteException(string reason) : HttpRequestException(reason);

public delegate Task GatewayRouteCheck(string host, CancellationToken token);

public sealed partial class ClashInspector
{
    // Cache only the controller address. Never reuse a previous decision or
    // fall back to the YAML mode when the running controller cannot answer.
    private ClashEndpoint? _gatewayController;

    public static GatewayRouteCheck? GatewayGuard(GatewayUpstream upstream)
    {
        upstream.ValidateIndependent();
        if (upstream.Server != "127.0.0.1" || upstream.ExitOnly) return null;
        return GatewayGuard(upstream.Port, token =>
        {
            var config = new ClaudeDamnConfigStore().Load();
            return ResolveEndpointAsync(config, IsFlClashActive(ProxyClientModes.Normalize(config.ProxyClientMode)), token);
        });
    }

    internal static GatewayRouteCheck GatewayGuard(int port, Func<CancellationToken, Task<ClashEndpoint?>> resolve)
    {
        var inspector = new ClashInspector();
        return (host, token) => inspector.CheckRouteAsync(port, host, resolve, token);
    }

    private async Task CheckRouteAsync(int port, string host, Func<CancellationToken, Task<ClashEndpoint?>> resolve,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var endpoint = Volatile.Read(ref _gatewayController);
            if (endpoint == null)
            {
                endpoint = await resolve(timeout.Token);
                if (endpoint == null || !endpoint.IsNamedPipe &&
                    (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback))
                    throw new IOException();
                Volatile.Write(ref _gatewayController, endpoint);
            }

            async Task<JsonDocument> Read(string path)
            {
                var reply = await SendApiGetAsync(endpoint, path, TimeSpan.FromSeconds(1), timeout.Token);
                if (reply.StatusCode != 200) throw new IOException();
                return JsonDocument.Parse(reply.Body);
            }

            using var settings = await Read("/configs");
            var mode = GatewayMode(settings.RootElement, port);
            using var rules = mode == "rule" ? await Read("/rules") : null;
            using var groups = await Read("/proxies");
            VerifyGatewayRoute(mode, host, groups.RootElement.GetProperty("proxies"), rules?.RootElement);
            // Mode can change while a large proxy/rules response is in flight.
            using var latest = await Read("/configs");
            if (GatewayMode(latest.RootElement, port) != mode)
                throw new GatewayRouteException("检查期间 Clash 模式已改变，已暂停转发");
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (GatewayRouteException)
        {
            Volatile.Write(ref _gatewayController, null);
            throw;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _gatewayController, null);
            throw new GatewayRouteException("无法实时核验本机 Clash，请检查控制器和上游端口，已暂停转发");
        }
    }

    internal static string GatewayMode(JsonElement settings, int port)
    {
        bool Matches(string key) => settings.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var actual) && actual == port;
        if (!Matches("mixed-port") && !Matches("socks-port"))
            throw new GatewayRouteException("Clash 实时端口与独立网关上游不一致，已暂停转发");
        return settings.GetProperty("mode").GetString()?.Trim().ToLowerInvariant() switch
        {
            "global" => "global",
            "rule" => "rule",
            "direct" => throw new GatewayRouteException("Clash 已切换到 DIRECT 直连模式，已暂停转发"),
            _ => throw new GatewayRouteException("Clash 模式未识别，已暂停转发")
        };
    }

    internal static void VerifyGatewayRoute(string mode, string host, JsonElement proxies, JsonElement? rules)
    {
        var policy = mode switch
        {
            "global" => "GLOBAL",
            "rule" when rules is { } table => GatewayRule(host, table.GetProperty("rules")),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(policy))
            throw new GatewayRouteException("无法确定 Clash 规则的首个匹配项，请使用全局代理或置顶域名代理规则");
        var status = ClaudeRouting.GatewayPolicyStatus(policy, proxies);
        if (status == CheckStatus.Fail)
            throw new GatewayRouteException("Clash 当前策略或回退节点可直连 (DIRECT)，已暂停转发");
        if (status != CheckStatus.Ok)
            throw new GatewayRouteException("无法确认 Clash 策略使用代理节点，已暂停转发");
    }

    private static string? GatewayRule(string host, JsonElement rules)
    {
        // Do not guess how process, geolocation, rule sets or DNS-dependent
        // predicates will be evaluated by the remote rule engine.
        var name = ClaudeDomainCatalog.Normalize(host);
        if (name.Length == 0 || IPAddress.TryParse(host, out _)) return null;
        foreach (var rule in ClaudeRouting.EnumerateRules(rules))
        {
            var type = rule.Type.Replace("-", "").ToLowerInvariant();
            if (type == "match") return rule.Proxy;
            if (type is not ("domain" or "domainsuffix")) return null;
            var payload = ClaudeDomainCatalog.Normalize(rule.Payload);
            if (payload.Length == 0) return null;
            if (type == "domain" ? name == payload : ClaudeDomainCatalog.BelongsTo(name, payload)) return rule.Proxy;
        }
        return null;
    }
}
