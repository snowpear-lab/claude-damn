using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed partial class ClashInspector
{
    // A single RFC 6666 discard address also covers CONNECT requests that name the
    // destination directly. Never point a proxy at its own loopback interface.
    internal const string TelemetryDiscard = "100::c1a:de";
    private const string DnsStart = "// >>> claude-damn desktop DNS >>>";
    private const string DnsEnd = "// <<< claude-damn desktop DNS <<<";
    private const string DefaultMain = "// claude-damn generated DNS entrypoint\r\nfunction main(config, profileName) { return config; }";
    private static readonly string DnsWrapper = $$"""
        {{DnsStart}}
        const __cdgBeforeDns = main;
        main = function (config, profileName) {
          const cfg = __cdgBeforeDns(config, profileName);
          if (!cfg || typeof cfg !== "object") return cfg;
          const domain = "{{LiveRouteAudit.DesktopIngest}}";
          const reject = "DOMAIN," + domain + ",REJECT";
          const rules = Array.isArray(cfg.rules) ? cfg.rules : [];
          cfg.rules = [reject].concat(rules.filter(r => r !== reject));
          const dns = cfg.dns;
          if (!dns || dns.enable === false || dns["use-hosts"] === false) return cfg;
          const hosts = cfg.hosts || (cfg.hosts = {});
          const policy = dns["nameserver-policy"] || (dns["nameserver-policy"] = {});
          hosts[domain] = "{{TelemetryDiscard}}";
          const updated = { [domain]: "rcode://refused" };
          for (const key of Object.keys(policy)) {
            if (key.toLowerCase() !== domain) updated[key] = policy[key];
          }
          dns["nameserver-policy"] = updated;
          return cfg;
        };
        {{DnsEnd}}
        """.ReplaceLineEndings("\r\n");

    private static string StripDnsWrapper(string original)
    {
        if (!original.Contains(DnsStart) && !original.Contains(DnsEnd)) return original;
        foreach (var newline in new[] { "\r\n", "\n" })
        {
            var suffix = newline + DnsWrapper.ReplaceLineEndings(newline) + newline;
            if (original.EndsWith(suffix, StringComparison.Ordinal) &&
                original.IndexOf(DnsStart, StringComparison.Ordinal) == original.Length - suffix.Length + newline.Length)
                return original[..^suffix.Length];
        }
        throw new InvalidDataException("托管 DNS 脚本已被编辑，请核对备份后再操作");
    }

    internal static ClashRuleFixResult WriteGlobalTelemetry(string dir, bool enable)
    {
        var path = Path.Combine(dir, "profiles", "Script.js");
        var existed = File.Exists(path);
        if (!existed && !enable) return new(true, false, "没有托管的全局遥测配置");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var original = existed ? File.ReadAllText(path, Encoding.UTF8) : DefaultMain;
            var content = StripDnsWrapper(original);
            // A switch from rule to global must not leave an older managed REJECT
            // in the pinned array when the user subsequently turns protection off.
            if (!enable)
            {
                var start = content.IndexOf(ManagedStart, StringComparison.Ordinal);
                var end = content.IndexOf(ManagedEnd, StringComparison.Ordinal);
                if (start >= 0 && end > start)
                {
                    const string prefix = "const __cdgPinned = [";
                    var pinned = content[start..end].Replace(prefix + $"\"DOMAIN,{LiveRouteAudit.DesktopIngest},REJECT\",",
                        prefix, StringComparison.Ordinal);
                    content = content[..start] + pinned + content[end..];
                }
            }
            else
            {
                if (!Regex.IsMatch(content, @"function\s+main\s*\(") || content.Contains("__cdgBeforeDns"))
                    return new(false, false, "无法安全包装 Script.js，请检查 main 函数和自定义脚本");
                content += "\r\n" + DnsWrapper + "\r\n";
            }
            if (content == original) return new(true, false, "托管 DNS 脚本无需改动");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var backup = existed ? path + ".bak." + Guid.NewGuid().ToString("N") : null;
            var restoreMissing = !enable && content == DefaultMain && original.Contains(DnsStart);
            if (!restoreMissing) File.WriteAllText(temp, content, new UTF8Encoding(existed && HasUtf8Bom(path)));
            if (existed)
            {
                if (File.ReadAllText(path, Encoding.UTF8) != original)
                    return new(false, false, "Script.js 已变化，请重试");
                if (restoreMissing) File.Move(path, backup!);
                else File.Replace(temp, path, backup);
            }
            else File.Move(temp, path);
            return new(true, true, enable ? "已写入全局遥测 DNS 配置" : "已移除托管遥测配置", backup, existed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(false, false, "更新全局遥测配置失败：" + e.Message);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        static bool HasUtf8Bom(string file)
        {
            using var stream = File.OpenRead(file);
            return stream.ReadByte() == 0xef && stream.ReadByte() == 0xbb && stream.ReadByte() == 0xbf;
        }
    }

    internal static bool HasGlobalTelemetry(string dir)
    {
        var path = Path.Combine(dir, "profiles", "Script.js");
        try { return File.Exists(path) && File.ReadAllText(path, Encoding.UTF8).Contains(DnsStart); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task<ClashRuleFixResult> RepairGlobalTelemetryAsync(
        string dir, ClaudeDamnConfig config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var enable = config.BlockDesktopTelemetry;
        var write = WriteGlobalTelemetry(dir, enable);
        if (!write.Success || !write.Changed && !enable) return write;
        var restarted = write.Changed && TryRestartClashVerge();
        for (int i = 0; i < (restarted ? 8 : 1); ++i)
        {
            if (restarted) await Task.Delay(1500, token);
            var endpoint = await ResolveEndpointAsync(config, false, token);
            if (endpoint is null) continue;
            var (ok, _, rules) = await FetchRulesAsync(endpoint, token);
            if (!ok || LiveRouteAudit.RejectLoaded(rules) != enable) continue;
            if (enable && !await VerifyGlobalDnsAsync(endpoint, token)) continue;
            if (await DetectClashModeAsync(endpoint, false, token) != "global") break;
            return write with { Message = write.Message + (enable ? "，DNS 已核验" : "，内核已重载") };
        }
        return write with { Success = false, Message = write.Message + "，未确认生效。请检查 Clash Verge 的全局扩展脚本、DNS 与 use-hosts，重载配置后复检。" };
    }

    internal static bool Refused(JsonElement result, int type) =>
        result.TryGetProperty("Status", out var status) && status.GetInt32() == 5 &&
        result.TryGetProperty("Question", out var questions) && questions.GetArrayLength() == 1 &&
        questions[0].GetProperty("Qtype").GetInt32() == type &&
        string.Equals(questions[0].GetProperty("Name").GetString(), LiveRouteAudit.DesktopIngest + ".", StringComparison.OrdinalIgnoreCase) &&
        (!result.TryGetProperty("Answer", out var answers) || answers.GetArrayLength() == 0);

    internal static async Task<bool> VerifyGlobalDnsAsync(ClashEndpoint endpoint, CancellationToken token)
    {
        // /dns/query observes the resolver policy, not the hosts/Fake-IP layer.
        // Separately check the addresses delivered to Windows applications.
        async Task<bool> Query(string type, int number)
        {
            var response = await SendApiGetAsync(endpoint, $"/dns/query?name={LiveRouteAudit.DesktopIngest}&type={type}",
                TimeSpan.FromSeconds(2), token);
            if (response.StatusCode != 200) return false;
            using var result = JsonDocument.Parse(response.Body);
            return Refused(result.RootElement, number);
        }
        try
        {
            var replies = await Task.WhenAll(Query("A", 1), Query("AAAA", 28));
            if (!replies.All(ok => ok)) return false;
            return await Task.Run(() => CheckSystemDns(1) && CheckSystemDns(28), token)
                .WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    internal static async Task<NetworkSnapshot> VerifyGlobalConnectAsync(ClaudeDamnConfig config,
        NetworkSnapshot network, CancellationToken token)
    {
        if (!config.BlockDesktopTelemetry || network.ProxyPathSkipped || network.LocalPolicyPending ||
            network.LiveRoutes is not { GlobalDnsVerified: true, Collected: true, MustBlock: false } live)
            return network;

        var (configured, address) = WindowsEnvironmentProbe.DetectSystemProxy(new Uri($"https://{LiveRouteAudit.DesktopIngest}/"));
        if (!configured) return network;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var verified = false;
        try
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var proxy) && proxy.Scheme == "http" && proxy.IsLoopback &&
                await ResolveEndpointAsync(config, false, deadline.Token) is { } endpoint)
                verified = await CheckConnectRouteAsync(endpoint, proxy, deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or OperationCanceledException or TimeoutException)
        {
            token.ThrowIfCancellationRequested();
        }
        return network with { LiveRoutes = verified ? live with { ConnectVerified = true } :
            live with { ConnectVerified = false, UnsafeRoute = true, Issue = "未确认系统代理 CONNECT 指向丢弃地址，请检查本机代理端口并复检" } };
    }

    internal static async Task<bool> CheckConnectRouteAsync(ClashEndpoint endpoint, Uri proxy, CancellationToken token)
    {
        // A proxy may acknowledge CONNECT before dialing. Only the matching live
        // destination proves redirection. Never send a TLS handshake or an event.
        if (!proxy.IsLoopback || proxy.Scheme != "http") return false;
        var config = await SendApiGetAsync(endpoint, "/configs", TimeSpan.FromSeconds(1), token);
        if (config.StatusCode != 200) return false;
        using var settings = JsonDocument.Parse(config.Body);
        var root = settings.RootElement;
        bool Port(string name) => root.TryGetProperty(name, out var port) && port.GetInt32() == proxy.Port;
        if (root.GetProperty("mode").GetString() != "global" || !(Port("mixed-port") || Port("port"))) return false;
        var ip = proxy.Host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(proxy.DnsSafeHost);
        if (!IPAddress.IsLoopback(ip)) return false;
        using var client = new TcpClient(ip.AddressFamily);
        await client.ConnectAsync(ip, proxy.Port, token);
        var source = (IPEndPoint)client.Client.LocalEndPoint!;
        const string target = LiveRouteAudit.DesktopIngest + ":443";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n"), token);
        for (var attempt = 0; attempt < 4; ++attempt)
        {
            await Task.Delay(150, token);
            var response = await SendApiGetAsync(endpoint, "/connections", TimeSpan.FromSeconds(1), token);
            if (response.StatusCode != 200) return false;
            using var document = JsonDocument.Parse(response.Body);
            foreach (var entry in document.RootElement.GetProperty("connections").EnumerateArray())
            {
                if (!entry.TryGetProperty("metadata", out var m)) continue;
                string Field(string key) => m.TryGetProperty(key, out var value) ? value.ToString() : "";
                if (Field("network") != "tcp" || Field("sourcePort") != source.Port.ToString() ||
                    Field("sourceIP") != source.Address.ToString() || Field("inboundPort") != proxy.Port.ToString() ||
                    Field("destinationPort") != "443" || Field("host") != LiveRouteAudit.DesktopIngest) continue;
                return Field("dnsMode") == "hosts" && Field("destinationIP") == TelemetryDiscard;
            }
        }
        return false;
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int QueryDns(string name, ushort type, uint options, IntPtr servers, out IntPtr records, IntPtr reserved);

    [DllImport("dnsapi.dll")]
    private static extern void DnsRecordListFree(IntPtr records, int freeType);

    private static bool CheckSystemDns(ushort type)
    {
        // Query AAAA explicitly even if Windows has no usable IPv6 interface.
        const uint bypassCache = 0x8;
        var result = QueryDns(LiveRouteAudit.DesktopIngest + ".", type, bypassCache, IntPtr.Zero, out var head, IntPtr.Zero);
        try
        {
            if (type == 1) return result == 9501; // DNS_INFO_NO_RECORDS
            if (result != 0 || head == IntPtr.Zero) return false;
            var bytes = new byte[16];
            var found = false;
            for (var row = head; row != IntPtr.Zero; row = Marshal.ReadIntPtr(row))
            {
                var offset = 2 * IntPtr.Size; // DNS_RECORD after pNext and pName
                if (Marshal.ReadInt16(row, offset) != type || Marshal.ReadInt16(row, offset + 2) != bytes.Length)
                    return false;
                Marshal.Copy(row + offset + 16, bytes, 0, bytes.Length);
                if (new IPAddress(bytes).ToString() != TelemetryDiscard) return false;
                found = true;
            }
            return found;
        }
        finally { if (head != IntPtr.Zero) DnsRecordListFree(head, 1); }
    }
}
