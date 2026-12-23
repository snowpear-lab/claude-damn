using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed partial class IpReputationService
{
    public const int DefaultMaxCacheBytes = 262144;
    private readonly HttpClient _httpClient;
    private readonly string _cachePath;
    private readonly int _maxCacheBytes;

    public IpReputationService(
        HttpClient httpClient,
        string? cachePath = null,
        int maxCacheBytes = DefaultMaxCacheBytes)
    {
        _httpClient = httpClient;
        _cachePath = cachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id,
            "ip-reputation.json");
        _maxCacheBytes = Math.Max(256, maxCacheBytes);
    }

    internal IpReputationService WithClient(HttpClient client) => new(client, _cachePath, _maxCacheBytes);

    private static string CacheKey(string exitIp, IpReputationConfig config) =>
        config.UseBuiltInSources ? $"multi-v2|{config.QueryDrop}|{config.QueryIsc}|{exitIp}" : $"{config.Url}|{exitIp}";

    public Task<(IpReputationRecord? Record, string Error)> LookupAsync(
        string exitIp,
        IpReputationConfig config,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        LookupAsync(exitIp, config, nowUtc, cancellationToken, deferCacheWrite: false);

    internal void StoreVerified(string exitIp, IpReputationConfig config, IpReputationRecord record)
    {
        var cache = ReadCache();
        var key = CacheKey(exitIp, config);
        if (cache.TryGetValue(key, out var previous) && previous?.CheckedAt >= record.CheckedAt) return;
        cache[key] = record;
        WriteCache(cache);
    }

    internal async Task<(IpReputationRecord? Record, string Error)> LookupAsync(
        string exitIp, IpReputationConfig config, DateTimeOffset nowUtc, CancellationToken cancellationToken,
        bool deferCacheWrite, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(exitIp))
        {
            return (null, "未取得出口 IP，无法查询信誉");
        }

        if (string.IsNullOrWhiteSpace(config.Url) ||
            !config.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "未配置合法的 HTTPS 信誉数据源");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var cacheKey = CacheKey(exitIp, config);
        var cache = ReadCache();
        cache.TryGetValue(cacheKey, out var cached);
        if (!forceRefresh && cached is not null)
        {
            if (IsFresh(cached, config, nowUtc))
            {
                return (cached, string.Empty);
            }
        }

        var (fetched, failure) = config.UseBuiltInSources
            ? await CrossCheckAsync(exitIp, config, nowUtc, cancellationToken)
            : await FetchFromProviderAsync(exitIp, config.Url, config.Key, nowUtc, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (fetched is null)
        {
            return (null, (forceRefresh ? "实时查询失败，" : cached is null ? "信誉查询失败，" : "信誉缓存已过期，刷新失败，") + failure);
        }

        if (!deferCacheWrite)
        {
            cache[cacheKey] = fetched;
            WriteCache(cache);
        }
        return (fetched, string.Empty);
    }

    internal static bool IsFresh(IpReputationRecord record, IpReputationConfig config, DateTimeOffset now)
    {
        if (!HasReading(record) || record.Score is < 0 or > 100 || record.BlacklistCount is < 0) return false;
        var ttl = TimeSpan.FromHours(Math.Clamp(config.EffectiveCacheHours, 1, 2160));
        if (record.Drop?.Published is { } published && now - published > TimeSpan.FromDays(3)) return false;
        if (record.Sources is { Count: < 3 } || record.Drop?.Error != null || record.Isc?.Error != null)
            ttl = TimeSpan.FromMinutes(15);
        return now >= record.CheckedAt && now - record.CheckedAt < ttl;
    }

    private static bool HasReading(IpReputationRecord record) =>
        record.Score != null || record.IsProxy != null || record.IsVpn != null || record.IsTor != null ||
        record.IsHosting != null || record.BlacklistCount != null || record.Sources is { Count: > 0 } || record.Isc?.Count != null;

    private const string ProxyCheck = "https://proxycheck.io/v3/{ip}";
    private const string IpLocate = "https://iplocate.io/api/lookup/{ip}";

    private async Task<(IpReputationRecord? Record, string Error)> CrossCheckAsync(
        string ip, IpReputationConfig config, DateTimeOffset now, CancellationToken token)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var address)) return (null, "出口 IP 格式无效");
        var dropTask = config.QueryDrop ? CheckDropAsync(address, now, token) : null;
        var iscTask = config.QueryIsc ? ReadIscAsync(ip, now, token) : null;
        var lookups = Task.WhenAll(
            FetchFromProviderAsync(ip, config.Url, config.Key, now, token),
            FetchFromProviderAsync(ip, ProxyCheck, "", now, token),
            FetchFromProviderAsync(ip, IpLocate, "", now, token));
        await Task.WhenAll(lookups, dropTask ?? Task.CompletedTask, iscTask ?? Task.CompletedTask);
        var drop = dropTask == null ? null : await dropTask;
        var isc = iscTask == null ? null : await iscTask;
        var replies = await lookups;
        var names = new[] { "IPQuery", "ProxyCheck", "IPLocate" };
        var records = replies.Select(reply => reply.Record).ToArray();
        var sources = new List<IpSourceReading>();
        var errors = new Dictionary<string, string>();
        for (var i = 0; i < records.Length; i++)
        {
            if (records[i] is { } r)
                sources.Add(r.Sources?.SingleOrDefault() ?? new(names[i], r.Score, r.IsProxy, r.IsVpn, r.IsTor, r.IsHosting));
            else errors[names[i]] = replies[i].Error;
        }
        if (sources.Count == 0 && drop?.Listed == null && isc?.Count == null)
            return (null, string.Join(" · ", replies.Select((reply, i) => $"{names[i]} {reply.Error}")));

        // Keep the primary reading. A missing field can be filled only by unambiguous secondary data.
        bool? Flag(Func<IpSourceReading, bool?> field)
        {
            if (sources.FirstOrDefault()?.Name == "IPQuery" && field(sources[0]) is { } primary) return primary;
            var values = sources.Select(field).OfType<bool>().Distinct().ToArray();
            return values.Length == 1 ? values[0] : null;
        }
        return (new(now, records[0]?.Score ?? records[1]?.Score, records[0]?.Level,
            Flag(s => s.Proxy), Flag(s => s.Vpn), Flag(s => s.Tor), Flag(s => s.Hosting),
            drop?.Listed is { } listed ? listed ? 1 : 0 : null, sources)
            { Drop = drop, Isc = isc, SourceErrors = errors }, "");
    }

    public static string? BuildRequestUrl(string templateUrl, string exitIp)
    {
        if (string.IsNullOrWhiteSpace(templateUrl) || string.IsNullOrWhiteSpace(exitIp))
        {
            return null;
        }

        var trimmed = templateUrl.Trim();
        if (!Uri.TryCreate(trimmed.Replace("{ip}", "198.51.100.1", StringComparison.OrdinalIgnoreCase), UriKind.Absolute, out var originalUri) ||
            !string.Equals(originalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var escapedIp = Uri.EscapeDataString(exitIp.Trim());
        string fullUrl;
        if (trimmed.Contains("{ip}", StringComparison.OrdinalIgnoreCase))
        {
            fullUrl = Regex.Replace(trimmed, @"\{\{?ip\}?\}", escapedIp, RegexOptions.IgnoreCase);
        }
        else
        {
            var separator = trimmed.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            fullUrl = $"{trimmed}{separator}ip={escapedIp}";
        }

        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var finalUri) ||
            !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(finalUri.Host, originalUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return fullUrl;
    }

    private async Task<(IpReputationRecord? Record, string Error)> FetchFromProviderAsync(
        string exitIp,
        string template,
        string key,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            var fullUrl = BuildRequestUrl(template, exitIp);
            if (string.IsNullOrEmpty(fullUrl))
            {
                return (null, "接口地址无效");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, fullUrl);
            request.Headers.UserAgent.ParseAdd("claude-damn/2.0");
            if (!string.IsNullOrWhiteSpace(key))
            {
                request.Headers.TryAddWithoutValidation("X-API-Key", key);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(template is ProxyCheck or IpLocate ? 5 : 12));
            using var response = await _httpClient.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return (null, (int)response.StatusCode switch
                {
                    429 => "请求过于频繁（429）",
                    401 or 403 => $"访问被拒绝（{(int)response.StatusCode}）",
                    var code => $"HTTP {code}"
                });
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(body))
            {
                return (null, "响应为空");
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "响应格式无效");
            }

            var root = doc.RootElement;
            if (root.TryGetProperty("ip", out var address) &&
                (address.ValueKind != JsonValueKind.String || address.GetString() != exitIp))
                return (null, "响应 IP 与出口不符");
            if ((root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False) ||
                (root.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String &&
                 state.GetString()?.ToLowerInvariant() is "error" or "failed" or "fail" or "denied"))
                return (null, "接口拒绝查询");
            var record = template is IpReputationConfig.DefaultFreeUrl or ProxyCheck or IpLocate
                ? ParseBuiltIn(root, template, exitIp, nowUtc)
                : NormalizePayload(root, nowUtc);
            return record != null && HasReading(record) ? (record, "") : (null, "未返回有效信誉字段");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "请求超时");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Do not include provider bodies, URLs, API keys or raw exception messages.
            return (null, ex is JsonException or InvalidOperationException ? "响应格式无效" : "连接失败");
        }
    }

    private static IpReputationRecord? ParseBuiltIn(JsonElement root, string template, string ip, DateTimeOffset now)
    {
        JsonElement fields;
        if (template == ProxyCheck)
        {
            if (!root.TryGetProperty("status", out var status) || status.GetString() is not ("ok" or "warning") ||
                !root.TryGetProperty(ip, out var entry) || !entry.TryGetProperty("detections", out fields)) return null;
        }
        else if (!root.TryGetProperty("ip", out var address) || address.GetString() != ip ||
                 !root.TryGetProperty(template == IpLocate ? "privacy" : "risk", out fields)) return null;
        if (fields.ValueKind != JsonValueKind.Object) return null;

        bool? Flag(string name) => fields.TryGetProperty(template == ProxyCheck ? name : "is_" + name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
        double? score = template != IpLocate && fields.TryGetProperty(template == ProxyCheck ? "risk" : "risk_score", out var risk)
            && risk.ValueKind == JsonValueKind.Number && risk.TryGetDouble(out var n) && n is >= 0 and <= 100 ? n : null;
        var result = new IpReputationRecord(now, score, IsProxy: Flag("proxy"), IsVpn: Flag("vpn"), IsTor: Flag("tor"),
            IsHosting: Flag(template == IpReputationConfig.DefaultFreeUrl ? "datacenter" : "hosting"));
        if (template is ProxyCheck or IpLocate)
        {
            var owner = template == ProxyCheck ? root.GetProperty(ip) : root;
            owner.TryGetProperty(template == ProxyCheck ? "network" : "asn", out var network);
            string? Label(string key)
            {
                if (network.ValueKind != JsonValueKind.Object || !network.TryGetProperty(key, out var v) ||
                    v.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) return null;
                var text = v.ToString().Trim();
                return Regex.IsMatch(text, @"\A[a-zA-Z0-9 _/-]{1,40}\z") ? text : null;
            }
            result = result with { Sources = [new(template == ProxyCheck ? "ProxyCheck" : "IPLocate", score,
                result.IsProxy, result.IsVpn, result.IsTor, result.IsHosting, Label("asn"), Label("type"),
                Flag(template == ProxyCheck ? "compromised" : "abuser"))] };
        }
        return result is { Score: null, IsProxy: null, IsVpn: null, IsTor: null, IsHosting: null } &&
            result.Sources?.FirstOrDefault()?.Abuse == null ? null : result;
    }

    public static IpReputationRecord NormalizePayload(JsonElement root, DateTimeOffset nowUtc)
    {
        var flat = new List<(string Name, JsonElement Value)>();
        FlattenObject(root, flat, maxDepth: 3);

        var score = FindNumber(flat, "fraud_score", "risk_score", "score", "threat_score", "ip_risk_score");
        var level = FindText(flat, "risk_level", "level", "verdict", "ai_verdict");
        var isProxy = FindBool(flat, "is_proxy", "proxy", "is_residential_proxy", "residential_proxy", "residential_proxy_access");
        var isVpn = FindBool(flat, "is_vpn", "vpn", "is_anonymous_vpn", "anonymous_vpn", "privacy");
        var isTor = FindBool(flat, "is_tor", "tor", "is_tor_exit", "tor_exit");
        var isHosting = FindBool(flat, "is_datacenter", "datacenter", "is_hosting", "hosting", "is_cloud", "cloud", "is_server", "server");
        var blacklist = FindNumber(flat, "blacklist", "blacklists", "blacklist_count", "dnsbl");

        return new IpReputationRecord(nowUtc, score is >= 0 and <= 100 ? score : null,
            level, isProxy, isVpn, isTor, isHosting, blacklist is >= 0 ? blacklist : null);
    }

    private static void FlattenObject(JsonElement element, List<(string Name, JsonElement Value)> output, int maxDepth)
    {
        if (element.ValueKind != JsonValueKind.Object || maxDepth <= 0)
        {
            return;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                FlattenObject(prop.Value, output, maxDepth - 1);
            }
            else
            {
                output.Add((prop.Name.Replace("_", "").Replace("-", ""), prop.Value));
            }
        }
    }

    // Accept snake_case and camelCase, but never match arbitrary suffixes such
    // as "indicator" for "tor" or "abuse_confidence_score" for "score".
    private static IEnumerable<JsonElement> Values(IReadOnlyList<(string Name, JsonElement Value)> props, string[] names)
    {
        foreach (var target in names)
        {
            var normalized = target.Replace("_", "");
            foreach (var (name, value) in props)
                if (string.Equals(name, normalized, StringComparison.OrdinalIgnoreCase)) yield return value;
        }
    }

    private static double? FindNumber(IReadOnlyList<(string Name, JsonElement Value)> props, params string[] names)
    {
        foreach (var value in Values(props, names))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number))
                return number;
            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed)) return parsed;
        }
        return null;
    }

    private static string? FindText(IReadOnlyList<(string Name, JsonElement Value)> props, params string[] names)
    {
        foreach (var value in Values(props, names))
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            var text = Regex.Replace(value.GetString() ?? "", @"[\x00-\x1f\x7f]", " ").Trim();
            if (text.Length != 0) return text.Length <= 40 ? text : text[..40];
        }
        return null;
    }

    private static bool? FindBool(IReadOnlyList<(string Name, JsonElement Value)> props, params string[] names)
    {
        foreach (var value in Values(props, names))
        {
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var flag) && flag is 0 or 1)
                return flag == 1;
            if (value.ValueKind != JsonValueKind.String) continue;
            var normalized = value.GetString()?.Trim().ToLowerInvariant();
            if (normalized is "true" or "yes" or "1") return true;
            if (normalized is "false" or "no" or "0") return false;
        }
        return null;
    }

    private Dictionary<string, IpReputationRecord> ReadCache()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return new Dictionary<string, IpReputationRecord>(StringComparer.Ordinal);
            }

            var raw = File.ReadAllText(_cachePath, Encoding.UTF8);
            if (raw.Length > _maxCacheBytes)
            {
                return new Dictionary<string, IpReputationRecord>(StringComparer.Ordinal);
            }

            return JsonSerializer.Deserialize<Dictionary<string, IpReputationRecord>>(raw)
                   ?? new Dictionary<string, IpReputationRecord>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, IpReputationRecord>(StringComparer.Ordinal);
        }
    }

    private void WriteCache(Dictionary<string, IpReputationRecord> cache)
    {
        try
        {
            // LRU eviction by CheckedAt when cache exceeds byte budget so updates never stall permanently
            var json = JsonSerializer.Serialize(cache);
            while (Encoding.UTF8.GetByteCount(json) > _maxCacheBytes && cache.Count > 1)
            {
                var oldestKey = cache
                    .OrderBy(kv => kv.Value.CheckedAt)
                    .Select(kv => kv.Key)
                    .First();
                cache.Remove(oldestKey);
                json = JsonSerializer.Serialize(cache);
            }

            if (Encoding.UTF8.GetByteCount(json) > _maxCacheBytes)
            {
                return;
            }

            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _cachePath, true);
        }
        catch
        {
        }
    }
}
