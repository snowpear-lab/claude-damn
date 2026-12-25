using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public enum TelemetryTarget { Other, DesktopIngest, Sentry, Datadog, Segment, Statsig, DeviceBridge }

[Flags]
public enum ClientRoute { None = 0, Proxy = 1, Direct = 2, Rejected = 4, Unknown = 8 }

// Only keep in-scope, uniquely attributed HTTPS hosts in memory. Never log hosts or node names.
public sealed partial record LiveRouteAudit(int Total, int Proxied, int Direct, int Rejected,
    int Sentry, int DesktopIngestCount, int Analytics, bool RejectVerified, string Issue = "",
    bool UnsafeRoute = false, bool Required = false, bool Collected = true, bool TelemetryEnabled = false)
{
    internal const string DesktopIngest = "o1158394.ingest.us.sentry.io";
    // Desktop signs in here at every start with the computer name, so that phone and cloud sessions can use this PC.
    internal const string DeviceBridge = "bridge.claudeusercontent.com";
    public static TelemetryTarget ClassifyTarget(string name) => ClassifyHost(ClaudeDomainCatalog.Normalize(name));

    private static TelemetryTarget ClassifyHost(string host)
    {
        if (host == DesktopIngest) return TelemetryTarget.DesktopIngest;
        if (host == DeviceBridge) return TelemetryTarget.DeviceBridge;
        if (ClaudeDomainCatalog.BelongsTo(host, "sentry.io")) return TelemetryTarget.Sentry;
        if (ClaudeDomainCatalog.BelongsTo(host, "datadoghq.com") || DatadogIntake().IsMatch(host)) return TelemetryTarget.Datadog;
        // Claude's own address for Segment events. The rest of anthropic.com is needed to work.
        if (ClaudeDomainCatalog.BelongsTo(host, "segment.io") || host is "cdn.segment.com" or "a-api.anthropic.com") return TelemetryTarget.Segment;
        if (ClaudeDomainCatalog.BelongsTo(host, "statsig.com") || ClaudeDomainCatalog.BelongsTo(host, "statsigcdn.com")) return TelemetryTarget.Statsig;
        return TelemetryTarget.Other;
    }

    // Performance reports of web pages go to a domain of their own for each region, such as browser-intake-us5-datadoghq.com.
    [GeneratedRegex(@"\Abrowser-intake-([a-z0-9]+-)?(datadoghq\.(com|eu)|ddog-gov\.com)\z")]
    private static partial Regex DatadogIntake();

    public GatewayTelemetry? GatewaySample { get; init; }
    public AnalyticsCounts? Services { get; init; }
    public bool AnalyticsEnabled { get; init; }
    public long? GatewayBlocked => GatewaySample?.Blocked;
    public bool BlockingEnabled => TelemetryEnabled || AnalyticsEnabled;

    public static LiveRouteAudit ForGateway(ClaudeDamnConfig config, GatewayHealth? health, DateTimeOffset now)
    {
        var enabled = config.BlockDesktopTelemetry;
        var current = health is { Ready: true } && health.Session != Guid.Empty && health.IsFresh(now);
        var sample = current ? health!.Telemetry : null;
        var issue = !current ? "独立网关未就绪，请执行完整检查" :
            sample == null ? "助手未提供遥测记录，请更新并重启管理员助手" :
            config.BlockGatewayAnalytics && (sample.BlockAnalytics == null || sample.Services == null)
                ? "助手不支持分析服务阻断，请更新并重启管理员助手" :
            enabled && sample.DeviceActive == null ? "助手不支持设备连接阻断，请更新并重启管理员助手" :
            sample.Enabled != enabled || (sample.BlockAnalytics ?? false) != config.BlockGatewayAnalytics
                ? "助手的阻断开关与设置不一致，请复检" :
            !sample.Matches(config) ? "网关仍有上报连接或计数异常，请复检" : "";
        return new(0, 0, 0, 0, sample?.Sentry ?? 0, sample?.DesktopIngest ?? 0, sample?.Analytics ?? 0,
            enabled && issue.Length == 0, issue, UnsafeRoute: current && config.RequiresGatewayTelemetry && issue.Length > 0,
            Collected: sample != null, TelemetryEnabled: enabled)
        {
            ControllerMode = "gateway", GatewaySample = sample, Services = sample?.Services,
            AnalyticsEnabled = config.BlockGatewayAnalytics, RejectPresent = sample?.Enabled == true
        };
    }

    public string ControllerMode { get; init; } = "";
    public bool RejectPresent { get; init; } = RejectVerified;
    public bool GlobalDnsVerified { get; init; }
    public bool GlobalDnsScriptPresent { get; init; }
    public bool GlobalProxyConflict { get; init; }
    public bool? ConnectVerified { get; init; }
    public bool MatchesTelemetrySetting(bool enabled) =>
        Collected && TelemetryEnabled == enabled && (!enabled || DesktopIngestCount == 0) &&
        (ControllerMode switch
        {
            "gateway" => Issue.Length == 0 && RejectVerified == enabled,
            "rule" => enabled ? RejectVerified : !RejectPresent && !GlobalDnsScriptPresent,
            "global" => enabled ? GlobalDnsVerified && !GlobalProxyConflict && ConnectVerified != false : !GlobalDnsScriptPresent,
            _ => false
        });
    internal IReadOnlyDictionary<string, ClientRoute>? HttpsRoutes { get; init; }
    public string TelemetryState => (TelemetryEnabled, Collected, RejectVerified, DesktopIngestCount) switch
    {
        _ when ControllerMode == "gateway" => Issue.Length > 0 ? Issue :
            ((TelemetryEnabled, AnalyticsEnabled) switch
            {
                (true, true) => "独立网关已核验桌面上报和分析服务阻断",
                (true, false) => "独立网关已核验桌面上报阻断",
                (false, true) => "独立网关已核验分析服务阻断",
                _ => "独立网关仅审计"
            }) + $"，本次会话已拦截 {GatewayBlocked} 次",
        (false, _, _, _) when GlobalDnsScriptPresent => "已关闭，仍有托管 DNS 脚本。请在诊断工具中修复 Clash 置顶规则",
        (false, true, true, _) => "开关已关闭，仍有置顶 REJECT 规则",
        (false, true, _, _) when RejectPresent => "开关已关闭，规则列表中仍有该域名的 REJECT 规则",
        (false, true, _, _) when ControllerMode == "global" => "已关闭。全局模式下仅审计",
        (false, false, _, _) => "已关闭，审计不可用",
        (false, _, _, _) => "已关闭，仅审计",
        (true, false, _, _) => "已开启，未能核验规则和连接",
        (true, _, _, _) when GlobalProxyConflict => "全局代理中仍有未重定向的上报域名连接，请关闭旧连接后复检",
        (true, _, _, > 0) when ControllerMode == "global" => "全局模式仍有上报域名连接，请退出 Claude 后复检",
        (true, _, _, _) when ConnectVerified == false => "全局模式 DNS 已核验，系统代理 CONNECT 未核验",
        (true, _, _, _) when ConnectVerified == true => "已开启，全局模式 DNS 和系统代理 CONNECT 已核验",
        (true, _, _, _) when ControllerMode == "global" => GlobalDnsVerified
            ? "已开启，全局模式 DNS 已核验" : "全局模式 DNS 未核验，请检查 Clash Verge 扩展脚本和 DNS 后复检",
        (true, _, false, _) when RejectPresent => "未生效。请将该域名的 REJECT 规则移到首行后复检",
        (true, _, false, _) => "已开启，置顶规则未核验。请检查规则后复检",
        (true, _, _, > 0) => "规则已加载，仍有上报连接",
        _ => "已开启，置顶 REJECT 已核验"
    };
    public int Unknown => Total - Proxied - Direct - Rejected;
    public bool MustBlock => Direct > 0 || UnsafeRoute || Required && (!Collected || Issue.Length > 0 || Unknown > 0);
    public CheckStatus Status => MustBlock ? CheckStatus.Fail : !Collected ? CheckStatus.Unknown :
        Unknown > 0 || Issue.Length > 0 ? CheckStatus.Warn : CheckStatus.Ok;
    public string Summary => ControllerMode == "gateway"
        ? TelemetryState + (Collected ? $" · 当前 Sentry {Sentry}（桌面上报域名 {DesktopIngestCount}）· 分析服务 {Analytics}" : "")
        : (Total == 0 ? "无可核验的非回环 TCP 连接" : $"代理 {Proxied} · DIRECT {Direct} · 拒绝 {Rejected} · 未核实 {Unknown}（TCP）") +
        $" · 桌面遥测阻断{TelemetryState}" +
        (Collected ? $" · Sentry 连接 {Sentry}（桌面上报域名 {DesktopIngestCount}）· 分析服务 {Analytics}" : "") +
        (Issue.Length > 0 ? "；" + Issue : "");

    /// <summary>What the log compares. Claude retries the device bridge every 30 seconds, and a line for each would push older entries out.</summary>
    public string LogKey => (GatewaySample is { DeviceBlocked: > 0 } sample
        ? this with { GatewaySample = sample with { Blocked = sample.Blocked - sample.DeviceBlocked } } : this).Summary;

    private static bool IsDesktopReject(ClashRuleEntry rule) =>
        rule.Type.Equals("Domain", StringComparison.OrdinalIgnoreCase) &&
        rule.Payload.Equals(DesktopIngest, StringComparison.OrdinalIgnoreCase) &&
        rule.Proxy.Equals("REJECT", StringComparison.OrdinalIgnoreCase);

    internal static bool RejectLoaded(IReadOnlyList<ClashRuleEntry> rules) =>
        rules.Count > 0 && IsDesktopReject(rules[0]);

    private static string Address(string? raw) => IPAddress.TryParse(raw, out var ip)
        ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : "";

    internal static TransportEndpoint[] External(IEnumerable<TransportEndpoint> endpoints) =>
        endpoints.Where(e => !IPAddress.TryParse(e.RemoteAddress, out var ip) || !IPAddress.IsLoopback(ip)).ToArray();

    internal static LiveRouteAudit Analyze(ClaudeDamnConfig config, TransportEndpoint[] tcp, string mode,
        JsonElement connections, JsonElement proxies, IReadOnlyList<ClashRuleEntry> rules,
        bool globalDnsVerified = false, bool globalDnsScriptPresent = false)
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
        var proxyConflict = false;
        int datadog = 0, segment = 0, statsig = 0;
        var sockets = tcp.ToLookup(e => (Address(e.LocalAddress), e.LocalPort, e.RemotePort));
        var matches = new Dictionary<TransportEndpoint, List<JsonElement>>();
        foreach (var entry in connections.EnumerateArray())
        {
            if (!entry.TryGetProperty("metadata", out var m) || m.ValueKind != JsonValueKind.Object) continue;
            string Field(string name) => m.TryGetProperty(name, out var value) ? value.ToString() : "";
            // HTTP CONNECT can originate on loopback and never appear in the external
            // socket table. Track a conflicting route without attributing it to Claude.
            if (mode == "global" && config.BlockDesktopTelemetry &&
                (ClaudeDomainCatalog.Normalize(Field("host")) == DesktopIngest ||
                 ClaudeDomainCatalog.Normalize(Field("sniffHost")) == DesktopIngest) &&
                Address(Field("destinationIP")) != ClashInspector.TelemetryDiscard)
                proxyConflict = true;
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
        var scope = ClaudeDomainCatalog.Rules(config, preview: true);
        var routes = new Dictionary<string, ClientRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var (socket, list) in matches)
        {
            if (list.Count != 1) continue;
            var entry = list[0];
            var metadata = entry.GetProperty("metadata");
            var host = metadata.TryGetProperty("host", out var h) ? ClaudeDomainCatalog.Normalize(h.GetString()) : "";
            var category = ClassifyHost(host);
            if (category == TelemetryTarget.DesktopIngest && !(mode == "global" && Address(socket.RemoteAddress) == ClashInspector.TelemetryDiscard))
                desktop++;
            if (category is TelemetryTarget.Sentry or TelemetryTarget.DesktopIngest) sentry++;
            if (category == TelemetryTarget.Datadog) datadog++;
            if (category == TelemetryTarget.Segment) segment++;
            if (category == TelemetryTarget.Statsig) statsig++;
            var route = ClientRoute.Unknown;
            if (entry.TryGetProperty("chains", out var chains) && chains.ValueKind == JsonValueKind.Array &&
                chains.GetArrayLength() > 0)
            {
                var states = chains.EnumerateArray()
                    .Select(item => ClaudeRouting.PolicyStatus(item.GetString() ?? "", proxies)).ToArray();
                if (states.Contains(CheckStatus.Fail)) { direct++; route = ClientRoute.Direct; }
                else if (states.Contains(CheckStatus.Warn)) { rejected++; route = ClientRoute.Rejected; }
                else if (states.All(s => s == CheckStatus.Ok)) { proxied++; route = ClientRoute.Proxy; }
            }
            if (socket.RemotePort == 443 && host.Length > 0 &&
                (host == DesktopIngest || ClaudeDomainCatalog.BelongsTo(host, "claude.dev") ||
                 scope.Any(rule => rule.Matches(host))))
                routes[host] = routes.GetValueOrDefault(host) | route;
        }
        var dnsVerified = mode == "global" && globalDnsVerified;
        if (config.BlockDesktopTelemetry && (!(reject || dnsVerified) || desktop > 0 || proxyConflict))
        {
            unsafeRoute = true;
            issue = proxyConflict ? "检测到未重定向的代理连接，请关闭旧连接后复检" :
                desktop > 0 ? "仍有桌面遥测连接，请退出 Claude 后复检" :
                mode == "global" ? "未核验全局遥测 DNS，请修复 Clash 置顶规则并复检" :
                "未验证首条桌面遥测 REJECT，请修复 Clash 置顶规则";
        }
        return new(tcp.Length, proxied, direct, rejected, sentry, desktop, datadog + segment + statsig, reject, issue,
            unsafeRoute, config.ClaudeRoutingEnabled, TelemetryEnabled: config.BlockDesktopTelemetry)
            { Services = new(datadog, segment, statsig), HttpsRoutes = routes, ControllerMode = mode, RejectPresent = mode == "rule" && rules.Any(IsDesktopReject),
                GlobalDnsVerified = dnsVerified, GlobalDnsScriptPresent = globalDnsScriptPresent, GlobalProxyConflict = proxyConflict };
    }
}

public sealed record TelemetryChangePlan(bool CanSave, bool RepairVerge, string Message)
{
    public bool Global { get; init; }

    internal static TelemetryChangePlan Create(bool enable, string client, LiveRouteAudit? audit)
    {
        if (audit is { Collected: true, ControllerMode: "global" } && client == "Clash Verge")
            return new(true, true, "") { Global = true };
        if (audit is not { Collected: true, ControllerMode: "rule" })
        {
            var reason = audit?.ControllerMode == "global" ? "全局遥测阻断仅支持 Clash Verge。" : "未能核验 Mihomo 运行模式。";
            return enable
                ? new(false, false, reason + "请启动 Clash Verge，或使用 FlClash 规则模式。")
                : new(true, false, reason + "旧配置可能仍在，请检查 DNS 和拒绝规则。");
        }
        if (client == "Clash Verge") return new(true, true, "");
        if (enable && !audit.RejectVerified)
            return new(false, false, $"请先在 {client} 的规则首行添加 DOMAIN,{LiveRouteAudit.DesktopIngest},REJECT，再保存。");
        return new(true, false, !enable && audit.RejectPresent ? $"请在 {client} 中手动移除遥测拒绝规则。" : "");
    }
}

public sealed partial class ClashInspector
{
    public static async Task<TelemetryChangePlan> PlanTelemetryChangeAsync(ClaudeDamnConfig config, CancellationToken token)
    {
        if (config.IndependentGatewayEnabled) return new(true, false, "");
        var client = WindowsEnvironmentProbe.DetectProxyClient(config.ProxyClientMode);
        var audit = client.Alive ? await AuditLiveAsync(config, [], token, client.ClientName) : null;
        return TelemetryChangePlan.Create(config.BlockDesktopTelemetry, client.ClientName, audit);
    }

    internal static async Task<LiveRouteAudit?> AuditLiveAsync(ClaudeDamnConfig config,
        IEnumerable<TransportEndpoint> endpoints, CancellationToken cancellationToken, string client)
    {
        var mode = ProxyClientModes.Normalize(config.ProxyClientMode);
        var fl = mode == ProxyClientModes.FlClash || mode == ProxyClientModes.Auto && client == "FlClash";
        var supported = ProxyClientModes.IsClash(mode) ||
            mode == ProxyClientModes.Auto && (fl || client is "Clash Verge" or "Mihomo Party" or "Clash Nyanpasu");
        var tcp = LiveRouteAudit.External(endpoints);
        LiveRouteAudit Unavailable(string reason) => new(tcp.Length, 0, 0, 0, 0, 0, 0, false, reason,
            Required: config.BlockDesktopTelemetry || config.ClaudeRoutingEnabled || config.WfpStrictEnabled, Collected: false,
            TelemetryEnabled: config.BlockDesktopTelemetry);
        if (!supported) return config.BlockDesktopTelemetry ? Unavailable("请使用 Clash 类客户端的规则模式") : null;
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
            var managed = !fl && HasGlobalTelemetry(ClashSource.For(config).Folder);
            var dnsVerified = config.BlockDesktopTelemetry && activeMode == "global" && managed &&
                await VerifyGlobalDnsAsync(endpoint, deadline.Token);
            using var current = await Read("/connections");
            using var groups = await Read("/proxies");
            using var rules = activeMode == "rule" ? await Read("/rules") : null;
            return LiveRouteAudit.Analyze(config, tcp, activeMode, current.RootElement.GetProperty("connections"),
                groups.RootElement.GetProperty("proxies"), rules is null ? [] : ClaudeRouting.ReadRules(rules.RootElement.GetProperty("rules")),
                dnsVerified, managed);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException or
            KeyNotFoundException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Unavailable("本机控制器不可用或数据不完整");
        }
    }
}
