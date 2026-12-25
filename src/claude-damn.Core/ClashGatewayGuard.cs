using System.Net;
using System.Text.Json;

namespace ClaudeDamn.Core;

public enum RouteFault
{
    /// <summary>The route is not a verified proxy route. Everything stops.</summary>
    Policy,
    /// <summary>Claude's node, the mode or the local proxy has changed. Everything stops until the new exit has been read.</summary>
    Moved,
    /// <summary>The route cannot be read right now, so nothing is known to be wrong. Everything stops and is checked again at once.</summary>
    Unreadable,
    /// <summary>
    /// Only this host's route is not a verified proxy route. Claude's own passed in the same reading. Its connections end.
    /// </summary>
    Host,
    /// <summary>Only this host takes another node than Claude. Its connection alone is refused.</summary>
    OtherNode
}

public sealed class GatewayRouteException(string reason, RouteFault fault = RouteFault.Policy) : HttpRequestException(reason)
{
    public RouteFault Fault => fault;
}

/// <param name="port">The port of the connection. Clash can send each port of a host over another line.</param>
public delegate Task GatewayRouteCheck(string host, CancellationToken token, int port = 443);

/// <summary>The mode and node whose exit was verified. One gateway shares it between all its checks.</summary>
public sealed class GatewayLine
{
    private string? _verified;

    /// <summary>The next check decides the line. Call only while nothing is forwarded, right before the exit is verified.</summary>
    public void Forget() => Volatile.Write(ref _verified, null);

    internal bool Holds(string line) => (Interlocked.CompareExchange(ref _verified, line, null) ?? line) == line;
}

public sealed partial class ClashInspector
{
    // Cache only the controller address. Never reuse a previous decision or
    // fall back to the YAML mode when the running controller cannot answer.
    private ClashEndpoint? _gatewayController;

    /// <summary>The host whose connections are read for the exit. Rules can send it to another node than Claude.</summary>
    public const string ExitHost = "www.cloudflare.com";

    /// <param name="line">Null when no exit has been verified, so there is nothing to compare the node with.</param>
    public static GatewayRouteCheck? GatewayGuard(GatewayUpstream upstream, GatewayLine? line = null)
    {
        upstream.ValidateIndependent();
        if (upstream.Server != "127.0.0.1" || upstream.ExitOnly) return null;
        return GatewayGuard(upstream.Port, token =>
        {
            var config = new ClaudeDamnConfigStore().Load();
            return ResolveEndpointAsync(config, IsFlClashActive(ProxyClientModes.Normalize(config.ProxyClientMode)), token);
        }, line);
    }

    internal static GatewayRouteCheck GatewayGuard(int port, Func<CancellationToken, Task<ClashEndpoint?>> resolve,
        GatewayLine? line = null)
    {
        var inspector = new ClashInspector();
        return (host, token, target) => inspector.CheckRouteAsync(port, host, target, resolve, line, token);
    }

    private async Task CheckRouteAsync(int port, string host, int target, Func<CancellationToken, Task<ClashEndpoint?>> resolve,
        GatewayLine? line, CancellationToken token)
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
            VerifyGatewayRoute(mode, host, groups.RootElement.GetProperty("proxies"), rules?.RootElement, line, target);
            // Mode can change while a large proxy/rules response is in flight.
            using var latest = await Read("/configs");
            if (GatewayMode(latest.RootElement, port) != mode)
                throw new GatewayRouteException("检查期间 Clash 模式已改变，已暂停转发", RouteFault.Moved);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (GatewayRouteException ex)
        {
            if (ex.Fault == RouteFault.Policy) Volatile.Write(ref _gatewayController, null);
            throw;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _gatewayController, null);
            throw new GatewayRouteException("无法实时核验本机 Clash，请检查控制器和上游端口，已暂停转发", RouteFault.Unreadable);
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

    internal static void VerifyGatewayRoute(string mode, string host, JsonElement proxies, JsonElement? rules,
        GatewayLine? line = null, int port = 443)
    {
        // Claude's own route comes first: only while it holds can a fault concern a single host.
        var claude = GatewayNode(mode, GatewayDomainProbe.Host, 443, proxies, rules);
        // A changed node must be noticed by whichever connection comes first.
        if (line?.Holds($"{mode}\n{claude}") == false)
            throw new GatewayRouteException("Clash 的节点或模式已改变，已暂停转发，正在核验新出口", RouteFault.Moved);
        var name = ClaudeDomainCatalog.Normalize(host);
        if (name == GatewayDomainProbe.Host && port == 443) return;
        string node;
        try { node = GatewayNode(mode, host, port, proxies, rules); }
        catch (GatewayRouteException ex)
        {
            throw new GatewayRouteException(ex.Message.Replace("已暂停转发", "已拒绝该连接"), RouteFault.Host);
        }
        if ((name == ExitHost || ClaudeDomainCatalog.IsOwn(name)) && node != claude)
            throw new GatewayRouteException($"Clash 规则让该域名走了与 {GatewayDomainProbe.Host} 不同的节点，已拒绝该连接", RouteFault.OtherNode);
    }

    /// <summary>The proxy node this host takes, or an exception when that cannot be proven.</summary>
    private static string GatewayNode(string mode, string host, int port, JsonElement proxies, JsonElement? rules)
    {
        var policy = mode switch
        {
            "global" => "GLOBAL",
            "rule" when rules is { } table => GatewayRule(host, port, table.GetProperty("rules")),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(policy))
            throw new GatewayRouteException("无法确定 Clash 规则的首个匹配项，请使用全局代理或置顶域名代理规则，已暂停转发");
        var (status, reason, node) = ClaudeRouting.GatewayPolicy(policy, proxies);
        if (status == CheckStatus.Fail)
            throw new GatewayRouteException("Clash 当前策略或回退节点可直连 (DIRECT)，已暂停转发");
        if (reason == ClaudeRouting.Balanced)
            throw new GatewayRouteException("Clash 的负载均衡组会轮流使用多个节点，无法核验出口，请改选单个节点，已暂停转发");
        if (status != CheckStatus.Ok)
            throw new GatewayRouteException("无法确认 Clash 策略使用代理节点，已暂停转发");
        // A reloaded subscription can put another server behind the same name. Clash gives every loaded node a new ID.
        return proxies.GetProperty(node).TryGetProperty("id", out var id) ? $"{node}\n{id}" : node;
    }

    private static string? GatewayRule(string host, int port, JsonElement rules)
    {
        // Do not guess how process, geolocation, rule sets or DNS-dependent
        // predicates will be evaluated by the remote rule engine.
        var name = ClaudeDomainCatalog.Normalize(host);
        if (name.Length == 0 || IPAddress.TryParse(host, out _)) return null;
        foreach (var rule in ClaudeRouting.EnumerateRules(rules))
        {
            var type = rule.Type.Replace("-", "").ToLowerInvariant();
            if (type == "match") return rule.Proxy;
            if (ClaudeRouting.PortRule(rule, port) is { } hit)
            {
                if (hit) return rule.Proxy;
                continue;
            }
            if (type is not ("domain" or "domainsuffix")) return null;
            var payload = ClaudeDomainCatalog.Normalize(rule.Payload);
            if (payload.Length == 0) return null;
            if (type == "domain" ? name == payload : ClaudeDomainCatalog.BelongsTo(name, payload)) return rule.Proxy;
        }
        return null;
    }
}
