using System.Net;
using System.Net.Sockets;

namespace ClaudeDamn.Core;

public sealed partial class WindowsEnvironmentProbe
{
    private static readonly string[] AdditionalDomains =
    [
        "www.claude.ai", "api.claude.ai", "www.anthropic.com", "console.anthropic.com",
        "docs.anthropic.com", "privacy.anthropic.com", "code.claude.com", "support.claude.com",
        "preview.claude.ai", "preview.claude.com", "pivot.claude.ai", "fonts.frame.claudeusercontent.com",
        "microsoft365.mcp.claude.com", "sandbox.claudemcpcontent.com", "slack.mcp.claude.com",
        "status.anthropic.com", "support.anthropic.com", "claude.dev", "o1158394.ingest.us.sentry.io"
    ];

    internal static string[] AuditTargets(ClaudeDamnConfig config, IEnumerable<string> observed)
    {
        var rules = ClaudeDomainCatalog.Rules(config, preview: true);
        return ClaudeDomainCatalog.Targets(config).Concat(AdditionalDomains)
            .Concat(observed.Select(ClaudeDomainCatalog.Normalize)
                .Where(host => rules.Any(rule => rule.Matches(host)) || ClaudeDomainCatalog.BelongsTo(host, "claude.dev")))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    internal static string? TraceIp(string host, string body)
    {
        var lines = body.Split('\n', StringSplitOptions.TrimEntries);
        var ips = lines.Where(line => line.StartsWith("ip=", StringComparison.Ordinal)).ToArray();
        if (ips.Length != 1 || lines.Count(line => line.StartsWith("h=", StringComparison.Ordinal)) != 1 ||
            !lines.Contains("h=" + host, StringComparer.OrdinalIgnoreCase) ||
            !IPAddress.TryParse(ips[0][3..], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !ShouldRequireTunRoute(ip) || IPAddress.IsLoopback(ip)) return null;
        var b = ip.GetAddressBytes();
        if (b[0] == 198 && b[1] is 18 or 19 || b[0] == 100 && b[1] is >= 64 and <= 127) return null;
        return ip.ToString();
    }

    internal static async Task<(string? Ip, string Reason)> ProbeExitAsync(
        HttpClient client, string host, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await client.GetAsync($"https://{host}/cdn-cgi/trace",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var code = (int)response.StatusCode;
            if (code != 200) return (null, code switch
            {
                404 or 405 or 410 or 501 => $"无可用回显接口（HTTP {code}）",
                401 or 403 => $"回显请求被拒绝（HTTP {code}）",
                429 => "回显请求被限流",
                _ => $"回显接口 HTTP {code}"
            });
            const int limit = 8192;
            if (response.Content.Headers.ContentLength > limit) return (null, "回显响应过大");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, deadline.Token);
            if (count > limit) return (null, "回显响应过大");
            var ip = TraceIp(host, System.Text.Encoding.UTF8.GetString(buffer, 0, count));
            return ip is null ? (null, "无有效 IPv4 回显") : (ip, "");
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return (null, ClaudeHttpsResult.FailureCode(ex) switch
            {
                "timeout" => "回显超时",
                "tls" => "回显 TLS 握手失败",
                "dns" => "回显域名解析失败",
                "route" => "回显路由校验失败",
                _ => "回显请求失败"
            });
        }
    }
}

public sealed record DomainExitEvidence(string Baseline, bool ControllerAvailable,
    IReadOnlyDictionary<string, string> Addresses,
    IReadOnlyDictionary<string, string>? MissingReasons = null);
