using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClaudeDesktopGuardian.Core;

public sealed partial class ClashInspector
{
    internal static async Task<string[]?> AuditHostsAsync(GuardianConfig config, CancellationToken token)
    {
        var mode = ProxyClientModes.Normalize(config.ProxyClientMode);
        if (mode is not (ProxyClientModes.Auto or ProxyClientModes.ClashVerge or ProxyClientModes.FlClash)) return null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var endpoint = await ResolveEndpointAsync(config, IsFlClashActive(mode), deadline.Token);
            if (endpoint is null || (!endpoint.IsNamedPipe &&
                (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback))) return null;
            var response = await SendApiGetAsync(endpoint, "/connections", TimeSpan.FromSeconds(3), deadline.Token);
            if (response.StatusCode != 200) return null;
            using var doc = JsonDocument.Parse(response.Body);
            return doc.RootElement.GetProperty("connections").EnumerateArray()
                .Select(c => c.GetProperty("metadata").GetProperty("host").GetString() ?? "").ToArray();
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }
}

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

    internal static string[] AuditTargets(GuardianConfig config, IEnumerable<string> observed)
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
        if (ips.Length != 1 || !lines.Contains("h=" + host, StringComparer.OrdinalIgnoreCase) ||
            !IPAddress.TryParse(ips[0][3..], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !ShouldRequireTunRoute(ip) || IPAddress.IsLoopback(ip)) return null;
        var b = ip.GetAddressBytes();
        if (b[0] == 198 && b[1] is 18 or 19 || b[0] == 100 && b[1] is >= 64 and <= 127) return null;
        return ip.ToString();
    }

    private static async Task<string?> ProbeExitAsync(HttpClient client, string host, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await client.GetAsync($"https://{host}/cdn-cgi/trace", deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            return TraceIp(host, await response.Content.ReadAsStringAsync(deadline.Token));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}

public sealed record DomainExitEvidence(string Baseline, bool ControllerAvailable,
    IReadOnlyDictionary<string, string> Addresses);
