using System.Net;
using System.Text.Json;

namespace ClaudeDamn.Core;

// Only aggregate counts cross the controller boundary. Never retain hosts, paths or proxy names.
public sealed record LiveRouteAudit(int Total, int Proxied, int Direct, int Rejected,
    int Sentry, int DesktopIngestCount, int Analytics, bool RejectVerified, string Issue = "",
    bool UnsafeRoute = false, bool Required = false, bool Collected = true)
{
    internal const string DesktopIngest = "o1158394.ingest.us.sentry.io";
    public int Unknown => Total - Proxied - Direct - Rejected;
    public bool MustBlock => Direct > 0 || UnsafeRoute || Required && (!Collected || Issue.Length > 0 || Unknown > 0);
    public CheckStatus Status => MustBlock ? CheckStatus.Fail : !Collected ? CheckStatus.Unknown :
        Unknown > 0 || Issue.Length > 0 ? CheckStatus.Warn : CheckStatus.Ok;
    public string Summary =>
        (Total == 0 ? "无可核验的非回环 TCP 连接" : $"代理 {Proxied} · DIRECT {Direct} · 拒绝 {Rejected} · 未核实 {Unknown}（TCP）") +
        $"；Sentry {Sentry}（桌面上报域名 {DesktopIngestCount}，含可能的崩溃上报）· 分析服务 {Analytics}" +
        (RejectVerified ? "；桌面上报 REJECT 已加载" : "") +
        (Issue.Length > 0 ? "；" + Issue : "");

    internal static bool RejectLoaded(IReadOnlyList<ClashRuleEntry> rules) =>
        rules.FirstOrDefault() is { } rule &&
        rule.Type.Equals("Domain", StringComparison.OrdinalIgnoreCase) &&
        rule.Payload.Equals(DesktopIngest, StringComparison.OrdinalIgnoreCase) &&
        rule.Proxy.Equals("REJECT", StringComparison.OrdinalIgnoreCase);

    private static string Address(string? raw) => IPAddress.TryParse(raw, out var ip)
        ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : "";

    internal static TransportEndpoint[] External(IEnumerable<TransportEndpoint> endpoints) =>
        endpoints.Where(e => !IPAddress.TryParse(e.RemoteAddress, out var ip) || !IPAddress.IsLoopback(ip)).ToArray();

    internal static LiveRouteAudit Analyze(ClaudeDamnConfig config, TransportEndpoint[] tcp, string mode,
        JsonElement connections, JsonElement proxies, IReadOnlyList<ClashRuleEntry> rules)
    {
        var reject = mode == "rule" && RejectLoaded(rules);
        var unsafeRoute = mode == "direct";
        var issue = unsafeRoute ? "控制器处于直连模式" : "";
        if (!unsafeRoute && mode is "rule" or "global")
        {
            // Inspect the selected node (including automatic fallback groups) before launching Claude.
            var rows = ClaudeRouting.Inspect(config with { ClashProxyGroup = "GLOBAL" }, mode, rules, proxies);
            if (rows.Any(r => r.Status == CheckStatus.Fail))
            {
                unsafeRoute = true;
                issue = "Claude 目标命中直连或可回退到直连";
            }
            else if (rows.Any(r => r.Status == CheckStatus.Unknown))
                issue = "部分域名的预选线路未核实";
        }
        else if (!unsafeRoute) issue = "未识别控制器模式";

        var proxied = 0;
        var direct = 0;
        var rejected = 0;
        var sentry = 0;
        var desktop = 0;
        var analytics = 0;
        var sockets = tcp.ToLookup(e => (Address(e.LocalAddress), e.LocalPort, e.RemotePort));
        var matches = new Dictionary<TransportEndpoint, List<JsonElement>>();
        foreach (var entry in connections.EnumerateArray())
        {
            if (!entry.TryGetProperty("metadata", out var m) || m.ValueKind != JsonValueKind.Object) continue;
            string Field(string name) => m.TryGetProperty(name, out var value) ? value.ToString() : "";
            if (!Field("network").Equals("tcp", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(Field("sourcePort"), out var src) || !int.TryParse(Field("destinationPort"), out var dst)) continue;
            var local = Address(Field("sourceIP"));
            if (local.Length == 0) continue;
            var remote = Address(Field("destinationIP"));
            // Fake-IP mode can omit the destination IP. A source port alone is never sufficient.
            var candidates = sockets[(local, src, dst)].Where(e => remote.Length > 0
                ? Address(e.RemoteAddress) == remote
                : Field("destinationIP").Length == 0 && Field("dnsMode") == "fake-ip" && Field("host").Length > 0).Take(2).ToArray();
            if (candidates.Length != 1) continue;
            if (!matches.TryGetValue(candidates[0], out var list)) matches[candidates[0]] = list = [];
            list.Add(entry);
        }
        foreach (var list in matches.Values)
        {
            if (list.Count != 1) continue;
            var entry = list[0];
            var metadata = entry.GetProperty("metadata");
            var host = metadata.TryGetProperty("host", out var h) ? ClaudeDomainCatalog.Normalize(h.GetString()) : "";
            if (host == DesktopIngest) desktop++;
            if (ClaudeDomainCatalog.BelongsTo(host, "sentry.io")) sentry++;
            if (ClaudeDomainCatalog.BelongsTo(host, "datadoghq.com") || ClaudeDomainCatalog.BelongsTo(host, "segment.io") ||
                ClaudeDomainCatalog.BelongsTo(host, "statsig.com")) analytics++;
            if (!entry.TryGetProperty("chains", out var chains) || chains.ValueKind != JsonValueKind.Array ||
                chains.GetArrayLength() == 0) continue;
            var names = chains.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
            var states = names.Select(name => ClaudeRouting.PolicyStatus(name, proxies)).ToArray();
            if (states.Contains(CheckStatus.Fail)) direct++;
            else if (states.Contains(CheckStatus.Warn)) rejected++;
            else if (states.All(s => s == CheckStatus.Ok)) proxied++;
        }
        if (config.BlockDesktopTelemetry && (!reject || desktop > 0))
        {
            unsafeRoute = true;
            issue = !reject ? "未验证首条桌面遥测 REJECT，请修复 Clash 置顶规则" : "仍有桌面遥测连接，请退出 Claude 后复检";
        }
        return new(tcp.Length, proxied, direct, rejected, sentry, desktop, analytics, reject, issue,
            unsafeRoute, config.ClaudeRoutingEnabled);
    }
}

public sealed partial class ClashInspector
{
    internal static async Task<LiveRouteAudit?> AuditLiveAsync(ClaudeDamnConfig config,
        IEnumerable<TransportEndpoint> endpoints, CancellationToken cancellationToken, string client)
    {
        var mode = ProxyClientModes.Normalize(config.ProxyClientMode);
        var fl = mode == ProxyClientModes.FlClash || mode == ProxyClientModes.Auto && client == "FlClash";
        var supported = mode is ProxyClientModes.ClashVerge or ProxyClientModes.FlClash ||
            mode == ProxyClientModes.Auto && (fl || client == "Clash Verge");
        var tcp = LiveRouteAudit.External(endpoints);
        LiveRouteAudit Unavailable(string reason) => new(tcp.Length, 0, 0, 0, 0, 0, 0, false, reason,
            Required: config.BlockDesktopTelemetry || config.ClaudeRoutingEnabled || config.WfpStrictEnabled, Collected: false);
        if (!supported) return config.BlockDesktopTelemetry ? Unavailable("遥测阻断需要 Mihomo 规则模式") : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var endpoint = await ResolveEndpointAsync(config, fl, deadline.Token);
            if (endpoint is null || !endpoint.IsNamedPipe &&
                (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback))
                return Unavailable("未找到本机控制器");
            async Task<JsonDocument> Read(string path)
            {
                var response = await SendApiGetAsync(endpoint, path, TimeSpan.FromSeconds(2), deadline.Token);
                if (response.StatusCode != 200) throw new HttpRequestException();
                return JsonDocument.Parse(response.Body);
            }
            using var settings = await Read("/configs");
            var activeMode = settings.RootElement.GetProperty("mode").GetString()?.ToLowerInvariant() ?? "";
            if (activeMode == "direct") return Unavailable("控制器处于直连模式") with { UnsafeRoute = true };
            if (activeMode is not ("rule" or "global")) return Unavailable("控制器模式未知");
            using var current = await Read("/connections");
            using var groups = await Read("/proxies");
            using var rules = activeMode == "rule" ? await Read("/rules") : null;
            return LiveRouteAudit.Analyze(config, tcp, activeMode, current.RootElement.GetProperty("connections"),
                groups.RootElement.GetProperty("proxies"), rules is null ? [] : ClaudeRouting.ReadRules(rules.RootElement.GetProperty("rules")));
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException or
            KeyNotFoundException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Unavailable("本机控制器不可用或数据不完整");
        }
    }
}
