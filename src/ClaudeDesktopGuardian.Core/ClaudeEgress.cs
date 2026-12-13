using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ClaudeDesktopGuardian.Core;

public sealed record ClaudeFlow(string Id, string Host, string Protocol, string SourceIp, int ProcessId,
    string LocalAddress = "", int LocalPort = 0, string RemoteAddress = "", int RemotePort = 0);

public sealed record ClaudeEgressEvidence(IReadOnlyList<ClaudeRouteRow> Routes, DateTimeOffset ObservedAt,
    IReadOnlyList<ClaudeFlow> Flows, string? FixedIp = null, string? Adapter = null, bool Enforced = false,
    string Error = "")
{
    internal string? VerificationKey { get; init; }
}

internal static class ClaudeEgress
{
    internal const string PipeName = "ClaudeDesktopGuardian.Egress.v1";
    public static readonly TimeSpan Validity = TimeSpan.FromSeconds(30);
    internal static bool IsPublicTarget(string? text)
    {
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != text) return false;
        var octets = address.GetAddressBytes();
        return octets[0] is not (0 or 10 or 127 or >= 224) && octets is not
            ([100, >= 64 and <= 127, ..] or [169, 254, ..] or [172, >= 16 and <= 31, ..] or
             [192, 168, ..] or [192, 0, 0, not (9 or 10)] or [192, 0, 2, ..] or [192, 88, 99, ..] or
             [198, 18 or 19, ..] or [198, 51, 100, ..] or [203, 0, 113, ..]);
    }

    private static bool ImportKey(ECDsa verifier, string publicKey)
    {
        var key = Convert.FromBase64String(publicKey);
        verifier.ImportSubjectPublicKeyInfo(key, out var consumed);
        return consumed == key.Length &&
            verifier.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
    }

    internal static IReadOnlyList<string> ConfigurationIssues(GuardianConfig config)
    {
        var issues = new List<string>();
        if (!IsPublicTarget(config.ExpectedExitIp)) issues.Add("请填写有效的公网 IPv4，不能使用局域网、示例或保留地址");
        if (!config.WfpStrictEnabled || config.WfpAllowLoopback) issues.Add("请开启 WFP 并关闭回环放行");
        if (string.IsNullOrWhiteSpace(config.RoutingGatewayPublicKey)) issues.Add("尚未配置网关公钥");
        else
        {
            var valid = false;
            try
            {
                using var verifier = ECDsa.Create();
                valid = ImportKey(verifier, config.RoutingGatewayPublicKey);
            }
            catch (Exception error) when (error is FormatException or CryptographicException or ArgumentException) { }
            if (!valid) issues.Add("网关公钥必须是 Base64 编码的 ECDSA P-256 公钥（SPKI）");
        }
        if (config.ClaudeDomains?.Any(item => ClaudeDomainCatalog.ParseConfigured(item) is null) == true)
            issues.Add("自定义域名无效，请检查域名清单");
        return issues;
    }

    internal sealed record GatewayReply(string Nonce, string Adapter, DateTimeOffset ObservedAt,
        bool AllDestinations, bool NoBypass, bool DnsProtected, bool Ipv6Blocked, string FixedIp, ClaudeFlow[] Flows);

    internal static async Task<ClaudeEgressEvidence> CaptureAsync(GuardianConfig config, string adapter,
        IReadOnlyList<ProcessInfo> processes, IGuardianClock clock, CancellationToken cancellationToken,
        string pipeName = PipeName)
    {
        var managed = config.ProxyClientMode is ProxyClientModes.WireGuard or ProxyClientModes.Other or ProxyClientModes.SingBox;
        var routes = managed
            ? ClaudeRouting.TunnelRoutes(config)
            : await ClashInspector.InspectRoutingAsync(config, cancellationToken);
        return await QueryGatewayAsync(config, adapter, processes, clock, cancellationToken, pipeName, routes);
    }

    internal static async Task<ClaudeEgressEvidence> QueryGatewayAsync(GuardianConfig config, string adapter,
        IReadOnlyList<ProcessInfo> processes, IGuardianClock clock, CancellationToken cancellationToken,
        string pipeName, IReadOnlyList<ClaudeRouteRow> routes)
    {
        var pending = new ClaudeEgressEvidence(routes, clock.UtcNow, Array.Empty<ClaudeFlow>());
        var issues = ConfigurationIssues(config);
        if (issues.Count > 0) return pending with { Error = string.Join("。", issues) };
        if (string.IsNullOrEmpty(adapter)) return pending with { Error = "未识别到目标网卡，无法核对网关" };
        if (routes.Any(row => row.Status == CheckStatus.Fail)) return pending with { Error = "分流冲突，未请求网关" };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(1000, timeout.Token);
            var request = JsonSerializer.Serialize(new { Nonce = nonce, Adapter = adapter, Pids = processes.Select(item => item.ProcessId) });
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), timeout.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var buffer = new char[131072];
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (count == 0) break;
                length += count;
                if (buffer[length - 1] == '\n') break;
            }
            var result = Verify(pending, new string(buffer, 0, length), nonce, adapter, config.RoutingGatewayPublicKey!, clock.UtcNow);
            if (result.Flows.Any(flow => !processes.Any(process => process.ProcessId == flow.ProcessId)))
                return pending with { Error = "网关连接无法关联到受保护进程" };
            return result;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException or
            UnauthorizedAccessException or JsonException or FormatException or CryptographicException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return pending with { Error = "网关未响应或出口证明无效" };
        }
    }

    internal static ClaudeEgressEvidence Verify(ClaudeEgressEvidence pending, string response, string nonce,
        string adapter, string publicKey, DateTimeOffset now)
    {
        var invalid = pending with { Error = "网关签名、时效或网卡绑定无效" };
        var parts = response.Trim().Split('.');
        if (parts.Length != 2) return invalid;
        var bytes = Convert.FromBase64String(parts[0]);
        using var verifier = ECDsa.Create();
        if (!ImportKey(verifier, publicKey)) return invalid;
        if (!verifier.VerifyData(bytes, Convert.FromBase64String(parts[1]), HashAlgorithmName.SHA256)) return invalid;
        var reply = JsonSerializer.Deserialize<GatewayReply>(bytes);
        if (reply is null || reply.Nonce != nonce || reply.Adapter != adapter || !Fresh(reply.ObservedAt, now) ||
            reply.Flows is null || reply.Flows.Any(flow => flow is null || string.IsNullOrWhiteSpace(flow.Id) ||
                flow.ProcessId <= 0 || flow.Protocol is not ("TCP" or "UDP") || !IPAddress.TryParse(flow.SourceIp, out _)) ||
            reply.Flows.DistinctBy(flow => flow.Id).Count() != reply.Flows.Length) return invalid;
        var enforced = reply.AllDestinations && reply.NoBypass && reply.DnsProtected && reply.Ipv6Blocked;
        var routes = pending.Routes.Select(row => enforced && row.Rule == "tunnel"
            ? row with { Status = CheckStatus.Ok, Reason = "整条隧道已声明固定出口" } : row).ToArray();
        return new(routes, reply.ObservedAt, reply.Flows, reply.FixedIp, adapter, enforced,
            enforced ? "" : "网关缺少全目的地、禁止旁路、DNS 或 IPv6 约束") { VerificationKey = publicKey };
    }

    internal static bool Fresh(DateTimeOffset observed, DateTimeOffset now) =>
        observed <= now && now - observed < Validity;

    internal static NetworkSnapshot CompareRoutes(NetworkSnapshot network, IReadOnlyList<ClaudeRouteRow> latest)
    {
        if (network.ClaudeEgress is not { } previous || previous.Routes.SequenceEqual(latest)) return network;
        return network with
        {
            ContextChanged = true,
            ClaudeEgress = previous with
            {
                Routes = latest, Enforced = false, FixedIp = null, Flows = [],
                Error = "检查期间代理规则或节点变化，旧证明已失效"
            }
        };
    }

    internal static CheckResult Evaluate(GuardianConfig config, NetworkSnapshot network, DateTimeOffset now)
    {
        var evidence = network.ClaudeEgress;
        CheckResult Result(CheckStatus status, string detail) =>
            new(GuardianCheckIds.ClaudeRouting, "Claude 分流与指定出口", status, true, detail, new Dictionary<string, string>());
        var conflict = evidence?.Routes.FirstOrDefault(row => row.Status == CheckStatus.Fail);
        if (conflict is not null) return Result(CheckStatus.Fail, $"分流冲突，{conflict.Reason}");
        if (config.ClaudeDomains?.Any(item => ClaudeDomainCatalog.ParseConfigured(item) is null) == true)
            return Result(CheckStatus.Unknown, "自定义域名格式无效，无法确认覆盖范围");
        if (!IsPublicTarget(config.ExpectedExitIp) || !IPAddress.TryParse(config.ExpectedExitIp, out var target))
            return Result(CheckStatus.Unknown, "请指定目标公网 IPv4 地址");
        if (evidence is null) return Result(CheckStatus.Unknown, "缺少分流证据");
        if (evidence.Flows.Any(flow => !IPAddress.TryParse(flow.SourceIp, out var actual) || !target.Equals(actual)) ||
            (IPAddress.TryParse(evidence.FixedIp, out var fixedIp) && !target.Equals(fixedIp)))
            return Result(CheckStatus.Fail, "网关策略或已观测连接的公网源地址偏离目标");
        if (!config.WfpStrictEnabled || config.WfpAllowLoopback || network.WfpPolicyState != "active")
            return Result(CheckStatus.Unknown, "需要启用 WFP 严格模式并关闭回环放行");
        if (!evidence.Enforced || fixedIp is null || !Fresh(evidence.ObservedAt, now) ||
            string.IsNullOrEmpty(network.AdapterGuid) || evidence.Adapter != network.AdapterGuid)
            return Result(CheckStatus.Unknown, string.IsNullOrEmpty(evidence.Error) ? "出口证明缺失、过期或网卡不符" : evidence.Error);
        if (string.IsNullOrEmpty(evidence.VerificationKey) || evidence.VerificationKey != config.RoutingGatewayPublicKey)
            return Result(CheckStatus.Unknown, "网关公钥已变化或缺失，请重新获取出口证明");
        if (network.Observations?.GetValueOrDefault(GuardianCheckIds.ActiveConnections)?.Succeeded != true ||
            network.TcpEndpoints is null)
            return Result(CheckStatus.Unknown, "未取得本机连接表，无法关联出口记录");
        var verified = evidence.Flows.Where(flow => flow.Protocol == "TCP")
            .Select(flow => new TransportEndpoint(flow.ProcessId, flow.Protocol, flow.LocalAddress, flow.LocalPort,
                flow.RemoteAddress, flow.RemotePort)).ToHashSet();
        if (network.TcpEndpoints.Any(endpoint => !verified.Contains(endpoint)))
            return Result(CheckStatus.Unknown, "存在未关联到网关记录的 Claude TCP 连接");
        if (evidence.Routes.Any(row => row.Status != CheckStatus.Ok) ||
            ClaudeDomainCatalog.Targets(config).Any(host => host.Length == 0 || !evidence.Routes.Any(row => row.Domain == host)))
            return Result(CheckStatus.Unknown, "部分域名被拒绝或规则覆盖无法确认");
        return Result(CheckStatus.Ok, $"已核验固定出口约束，覆盖 {evidence.Routes.Count} 项，已核验连接 {evidence.Flows.Count} 条");
    }
}
