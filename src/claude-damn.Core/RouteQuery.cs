using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Which line one site takes now: the rule and node in Clash, and whether the independent gateway accepts it.</summary>
public static class RouteQuery
{
    /// <summary>The host of a domain or web address, or null.</summary>
    internal static string? HostOf(string input)
    {
        var text = input.Trim();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) text = text[(scheme + 3)..];
        var end = text.IndexOfAny(['/', '?', '#', ':']);
        return ClaudeDomainCatalog.Normalize(end < 0 ? text : text[..end]) is { Length: > 0 } host ? host : null;
    }

    /// <summary>Reads only. Nothing is sent to the site.</summary>
    /// <param name="guard">The check the gateway itself applies to every connection.</param>
    public static async Task<(bool Success, string Text)> RunAsync(string input, ClaudeDamnConfig config, GatewayFlow? flow,
        Func<GatewayFlow, GatewayRouteCheck?> guard, CancellationToken token)
    {
        if (HostOf(input) is not { } host) return (false, "[失败] 请输入域名或网址，例如 claude.ai");
        var client = ProxyClientModes.Normalize(config.ProxyClientMode);
        var clash = client == ProxyClientModes.Auto || ProxyClientModes.IsClash(client);
        var route = clash ? await ClashInspector.ReadRouteAsync(config, host, token) : null;
        GatewayRouteException? refusal = null;
        if (config.IndependentGatewayEnabled && flow is { Health.Ready: true } && guard(flow) is { } check)
        {
            try { await check(host, token); }
            catch (GatewayRouteException ex) { refusal = ex; }
        }
        return Report(host, config, clash ? null : ProxyClientModes.DisplayName(client), route, flow, refusal);
    }

    /// <param name="otherClient">Name of a client without the Clash control interface, or null.</param>
    /// <param name="refusal">Why the gateway would not carry the site, or null.</param>
    internal static (bool Success, string Text) Report(string host, ClaudeDamnConfig config, string? otherClient, ClashRoute? route,
        GatewayFlow? flow, GatewayRouteException? refusal)
    {
        var text = new StringBuilder($"# 线路查询 {host} {DateTime.Now:yyyy-MM-dd HH:mm:ss}").AppendLine();
        var success = route?.Status == CheckStatus.Ok || otherClient != null;
        if (otherClient != null)
            text.AppendLine($"[信息] 当前代理客户端是 {otherClient}，只有 Clash Verge 和 FlClash 能查询规则和节点");
        else if (route == null)
            text.AppendLine("[失败] 没有读到 Clash 的运行状态。请确认 Clash Verge 或 FlClash 正在运行，并且没有关闭外部控制");
        else
        {
            text.AppendLine("[信息] Clash 模式：" + route.Mode switch
            {
                "global" => "全局，所有网站用同一条线路",
                "rule" => "规则",
                "direct" => "直连，所有网站都不走代理",
                _ => "未识别"
            });
            if (route.Rule.Length > 0) text.AppendLine($"[{(route.Path.Count == 0 ? "未验证" : "信息")}] 命中规则：{route.Rule}");
            if (route.Path.Count > 0)
            {
                var (label, meaning) = route.Status switch
                {
                    CheckStatus.Ok => ("通过", "走代理节点"),
                    CheckStatus.Warn => ("警告", "Clash 会拒绝连接"),
                    CheckStatus.Fail when route.IsDirect => ("失败", "直连，网站会看到真实 IP"),
                    CheckStatus.Fail => ("警告", "代理组里有直连选项，切换后可能暴露真实 IP"),
                    _ => ("未验证", $"无法确认走的是代理节点（{route.Reason}）")
                };
                text.AppendLine($"[{label}] 线路：{string.Join(" → ", route.Path)}{(route.NodeType.Length > 0 ? $"（{route.NodeType}）" : "")}，{meaning}");
            }
            foreach (var live in route.Live) text.AppendLine($"[信息] 现有连接：{live}");
            if (route.Path.Count == 0 && route.Live.Count == 0)
                text.AppendLine("[提示] 先打开这个网站，再查询一次，可以从现有连接看到实际线路");
        }

        if (config.IndependentGatewayEnabled)
        {
            var target = LiveRouteAudit.ClassifyTarget(host);
            var denied = target is TelemetryTarget.DesktopIngest or TelemetryTarget.DeviceBridge ? config.BlockDesktopTelemetry
                : target is TelemetryTarget.Datadog or TelemetryTarget.Segment or TelemetryTarget.Statsig && config.BlockGatewayAnalytics;
            success &= flow?.Health?.Ready == true && (denied || refusal == null);
            text.AppendLine(flow == null ? "[警告] 独立网关：没有运行，请回首页点击「重启独立网关」"
                : flow.Health is { Ready: false } health ? $"[警告] 独立网关：当前未转发。{health.Detail}"
                : flow.Health == null ? "[未验证] 独立网关：未读到转发状态。"
                : denied && target == TelemetryTarget.DeviceBridge ? "[信息] 独立网关：会拦截，Claude 会向它登记本机电脑名，当前设置不让 Claude 连接"
                : denied ? "[信息] 独立网关：会拦截，这是遥测域名，当前设置不让 Claude 连接"
                : refusal is { Fault: RouteFault.OtherNode or RouteFault.Host } ? $"[失败] 独立网关：会拒绝，其他连接不受影响。{refusal.Message.Replace("，已拒绝该连接", "")}"
                // Claude's own route is in doubt, so any connection pauses the whole gateway until it has been checked again.
                : refusal != null ? $"[失败] 独立网关：会拒绝。Claude 访问它时，网关会暂停全部转发并重新核验。{refusal.Message.Replace("，已暂停转发", "")}"
                : "[通过] 独立网关：会转发");
        }
        return (success, text.ToString().TrimEnd());
    }
}

/// <summary>
/// What Clash does with one host. <c>Path</c> leads from the first policy group to the node, and is empty when only
/// Clash itself can tell which rule applies. Node names are shown on screen, never logged.
/// </summary>
internal sealed record ClashRoute(string Mode, string Rule, IReadOnlyList<string> Path, string NodeType, CheckStatus Status,
    string Reason, IReadOnlyList<string> Live)
{
    public bool IsDirect => NodeType.Equals("Direct", StringComparison.OrdinalIgnoreCase) ||
        Path.LastOrDefault()?.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) == true;

    /// <param name="rules">The answer of /rules in rule mode, otherwise null.</param>
    /// <param name="connections">The answer of /connections.</param>
    internal static ClashRoute Of(string host, string mode, JsonElement? rules, JsonElement proxies, JsonElement connections)
    {
        var (rule, policy) = mode switch
        {
            "global" => ("", "GLOBAL"),
            "direct" => ("", "DIRECT"),
            "rule" when rules is { } table => Match(host, table.GetProperty("rules")),
            _ => ("", null)
        };
        var live = Connections(host, connections).GroupBy(item => item).OrderByDescending(group => group.Count())
            .Select(group => $"{group.Count()} 条，{group.Key}").Take(3).ToArray();
        if (string.IsNullOrWhiteSpace(policy)) return new(mode, rule, [], "", CheckStatus.Unknown, "", live);
        var path = new List<string>();
        var type = "";
        for (var name = policy; name.Length > 0 && path.Count < 24 && !path.Contains(name);)
        {
            path.Add(name);
            if (!proxies.TryGetProperty(name, out var node)) { type = ""; break; }
            type = Text(node, "type");
            name = Text(node, "now");
        }
        var (status, reason, _) = ClaudeRouting.GatewayPolicy(policy, proxies);
        return new(mode, rule, path, type, status, reason, live);
    }

    private static (string Rule, string? Policy) Match(string host, JsonElement rules)
    {
        var number = 0;
        foreach (var rule in ClaudeRouting.EnumerateRules(rules))
        {
            var payload = ClaudeDomainCatalog.Normalize(rule.Payload) is { Length: > 0 } name ? name : rule.Payload.Trim().ToLowerInvariant();
            var text = $"第 {++number} 条 {rule.Type}{(rule.Payload.Length > 0 ? "," + rule.Payload : "")}";
            // The query is about the website, so about port 443.
            bool? hit = ClaudeRouting.PortRule(rule, 443) ?? rule.Type.Replace("-", "").ToLowerInvariant() switch
            {
                "match" => true,
                "domain" => host == payload,
                "domainsuffix" => ClaudeDomainCatalog.BelongsTo(host, payload),
                "domainkeyword" => payload.Length > 0 && host.Contains(payload, StringComparison.Ordinal),
                _ => null
            };
            // An address, a process or a rule set decides. Guessing past it could name the wrong line.
            if (hit == null) return ($"无法确定，要由 Clash 判断{text}", null);
            if (hit == true) return (text, rule.Proxy);
        }
        return ("没有匹配的规则", null);
    }

    /// <summary>The line of every open connection to the host.</summary>
    private static IEnumerable<string> Connections(string host, JsonElement answer)
    {
        if (!answer.TryGetProperty("connections", out var list) || list.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetProperty("metadata", out var about) || ClaudeDomainCatalog.Normalize(Text(about, "host")) != host &&
                ClaudeDomainCatalog.Normalize(Text(about, "sniffHost")) != host ||
                !item.TryGetProperty("chains", out var chains) || chains.ValueKind != JsonValueKind.Array) continue;
            // The node comes first in this list.
            var path = string.Join(" → ", chains.EnumerateArray().Select(name => name.ToString()).Reverse());
            var payload = Text(item, "rulePayload");
            yield return Text(item, "rule") is { Length: > 0 } rule ? $"{path}（{rule}{(payload.Length > 0 ? "," + payload : "")}）" : path;
        }
    }

    private static string Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

public sealed partial class ClashInspector
{
    /// <summary>Null when Clash cannot be read.</summary>
    internal static async Task<ClashRoute?> ReadRouteAsync(ClaudeDamnConfig config, string host, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var endpoint = await ResolveEndpointAsync(config, IsFlClashActive(ProxyClientModes.Normalize(config.ProxyClientMode)), deadline.Token);
            return endpoint == null || !endpoint.IsNamedPipe &&
                (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback)
                ? null : await ReadRouteAsync(endpoint, host, deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException or
            KeyNotFoundException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static async Task<ClashRoute> ReadRouteAsync(ClashEndpoint endpoint, string host, CancellationToken token)
    {
        async Task<JsonDocument> Read(string path)
        {
            var response = await SendApiGetAsync(endpoint, path, TimeSpan.FromSeconds(3), token);
            if (response.StatusCode != 200) throw new HttpRequestException();
            return JsonDocument.Parse(response.Body);
        }
        using var settings = await Read("/configs");
        var mode = settings.RootElement.GetProperty("mode").GetString()?.Trim().ToLowerInvariant() ?? "";
        using var rules = mode == "rule" ? await Read("/rules") : null;
        using var groups = await Read("/proxies");
        using var connections = await Read("/connections");
        return ClashRoute.Of(host, mode, rules?.RootElement, groups.RootElement.GetProperty("proxies"), connections.RootElement);
    }
}
