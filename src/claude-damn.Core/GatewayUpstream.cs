using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed class GatewayHandshakeException() : IOException("上游未接受免认证 SOCKS5 握手");

public record GatewayUpstream(string Server, int Port, bool ForwardIpv6 = false)
{
    /// <summary>
    /// A local proxy other than Clash. Its rules cannot be read, so only the exit is verified. An assistant that
    /// predates this ignores it, finds no Clash and forwards nothing.
    /// </summary>
    public bool ExitOnly { get; init; }

    /// <summary>Why the exit alone cannot be verified with these settings, or null.</summary>
    public string? ExitIssue(ClaudeDamnConfig config) =>
        ExitOnly && string.IsNullOrWhiteSpace(config.ExpectedExitIp) && string.IsNullOrWhiteSpace(config.ExpectedExitCountry) &&
        !config.ExitIpAllowlistEnabled ? "使用其他本机代理时，请先在「设置」中填写预期出口 IP 或预期国家。" : null;

    public static string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "claude-damn", "Gateway", "gateway.json");

    public void Validate()
    {
        if (!IPAddress.TryParse(Server, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != Server || Port is < 1 or > 65535 ||
            ip.GetAddressBytes() is not ([10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] or [127, 0, 0, 1]))
            throw new ArgumentException("网关上游必须是可信内网 IPv4 或 127.0.0.1 和有效的 SOCKS5 端口");
    }

    public void ValidateIndependent()
    {
        Validate();
        if (Server == "127.0.0.1" && ClaudeDamnConfig.IsGatewayPort(Port))
            throw new ArgumentException($"{Port} 是独立网关入口，不能作为上游。");
        if (ExitOnly && Server != "127.0.0.1") throw new ArgumentException("只核验出口的上游必须是 127.0.0.1。");
    }

    // WebProxy can bypass loopback destinations. Every request from this client must
    // go to the selected SOCKS5 endpoint, including requests to a custom provider.
    private sealed class FixedProxy(Uri address) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => address;
        public bool IsBypassed(Uri host) => false;
    }

    private sealed class RouteHandler(HttpMessageHandler inner, GatewayRouteCheck check) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await check(request.RequestUri!.IdnHost, token).ConfigureAwait(false);
            return await base.SendAsync(request, token).ConfigureAwait(false);
        }
    }

    public HttpClient CreateProbeClient(GatewayRouteCheck? check = null)
    {
        ValidateIndependent();
        check ??= ClashInspector.GatewayGuard(this);
        var handler = new SocketsHttpHandler
        {
            Proxy = new FixedProxy(new Uri($"socks5://{Server}:{Port}")),
            UseProxy = true, AllowAutoRedirect = false, UseCookies = false
        };
        return new HttpClient(check == null ? handler : new RouteHandler(handler, check))
            { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 16384 };
    }

    public async Task CheckUpstreamAsync(CancellationToken token)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await ConnectAsync(client, token).ConfigureAwait(false);
    }

    public async Task ConnectAsync(TcpClient client, CancellationToken token)
    {
        Validate();
        await client.ConnectAsync(IPAddress.Parse(Server), Port, token).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token).ConfigureAwait(false);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reply is not [5, 0]) throw new GatewayHandshakeException();
    }
}

public sealed partial class ClashInspector
{
    // Only inspect explicitly advertised proxy ports. Never guess a port or use the HTTP controller as a proxy.
    public static async Task<GatewayUpstream?> DetectGatewayAsync(ClaudeDamnConfig config, CancellationToken token)
    {
        var mode = ProxyClientModes.Normalize(config.ProxyClientMode);
        var fl = IsFlClashActive(mode);
        var folder = FindClashVergeDir();
        var paths = fl ? new[] { FindFlClashConfigPath() }
            : [Path.Combine(folder, "clash-verge.yaml"), Path.Combine(folder, "config.yaml")];
        var ports = new List<int>();
        string[] keys = ["mixed-port", "socks-port"];
        using var api = CancellationTokenSource.CreateLinkedTokenSource(token);
        api.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var endpoint = await ResolveEndpointAsync(config, fl, api.Token);
            if (endpoint != null && (endpoint.IsNamedPipe ||
                Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback))
            {
                var response = await SendApiGetAsync(endpoint, "/configs", TimeSpan.FromSeconds(1), api.Token);
                if (response.StatusCode == 200)
                {
                    using var doc = JsonDocument.Parse(response.Body);
                    foreach (var key in keys)
                        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var value)
                            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var port)) ports.Add(port);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or OperationCanceledException
            or UnauthorizedAccessException or TimeoutException or SocketException) { }
        token.ThrowIfCancellationRequested();
        if (ports.Count == 0)
            foreach (var path in paths)
                if (path != null)
                    foreach (var key in keys)
                        if (int.TryParse(ReadYamlScalar(path, key), out var port)) ports.Add(port);
        return await FirstSocksAsync(ports, token);
    }

    internal static async Task<GatewayUpstream?> FirstSocksAsync(IEnumerable<int> ports, CancellationToken token)
    {
        foreach (var port in ports.Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (port is < 1 or > 65535 || ClaudeDamnConfig.IsGatewayPort(port)) continue;
            var candidate = new GatewayUpstream("127.0.0.1", port);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await candidate.CheckUpstreamAsync(timeout.Token);
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }
}
