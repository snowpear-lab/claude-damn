using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed class ClaudeDamnConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _path;

    public ClaudeDamnConfigStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id,
            "config.json");
    }

    public string ConfigPath => _path;
    private string PreviousPath => _path + ".previous";

    public ClaudeDamnConfig LoadPrevious()
    {
        if (!File.Exists(PreviousPath)) throw new InvalidOperationException("暂无上次保存的配置");
        var previous = JsonSerializer.Deserialize<ClaudeDamnConfig>(File.ReadAllText(PreviousPath, Encoding.UTF8), JsonOptions)
            ?? throw new InvalidOperationException("上次配置无法读取");
        return WithoutApiKey(SanitizeAndValidate(previous, true));
    }

    private static ClaudeDamnConfig WithoutApiKey(ClaudeDamnConfig config) =>
        config.IpReputation is { } reputation ? config with { IpReputation = reputation with { Key = "" } } : config;

    private void SavePrevious(string temp, ClaudeDamnConfig next)
    {
        if (!TryReadRawContent(out var raw) || string.IsNullOrWhiteSpace(raw)) return;
        ClaudeDamnConfig previous;
        try
        {
            var parsed = JsonSerializer.Deserialize<ClaudeDamnConfig>(raw, JsonOptions);
            if (parsed is null) return;
            previous = SanitizeAndValidate(parsed, true);
        }
        catch (Exception error) when (error is ArgumentException or JsonException) { return; }
        var snapshot = JsonSerializer.Serialize(WithoutApiKey(previous), JsonOptions);
        if (snapshot == JsonSerializer.Serialize(WithoutApiKey(next), JsonOptions)) return;
        File.WriteAllText(temp, snapshot, new UTF8Encoding(false));
        File.Move(temp, PreviousPath, true);
    }

    public ClaudeDamnConfig Load() => Load(out _);

    public ClaudeDamnConfig Load(out string fingerprint)
    {
        if (!TryReadRawContent(out var raw) || !TryParseConfig(raw, out var loaded))
        {
            fingerprint = InvalidFingerprint;
            return ClaudeDamnConfig.CreateDefault();
        }

        fingerprint = raw;
        return loaded;
    }

    internal const string InvalidFingerprint = "\0";

    public string CaptureFingerprint() =>
        TryReadRawContent(out var raw) && TryParseConfig(raw, out _) ? raw : InvalidFingerprint;

    public bool IsCurrent(string? fingerprint) =>
        fingerprint is not null and not InvalidFingerprint && TryReadRawContent(out var raw) &&
        string.Equals(fingerprint, raw, StringComparison.Ordinal);

    public bool TryReloadIfChanged(ref string? lastFingerprint, out ClaudeDamnConfig config)
    {
        config = default!;
        if (!TryReadRawContent(out var raw))
        {
            return false;
        }

        if (string.Equals(raw, lastFingerprint, StringComparison.Ordinal) || !TryParseConfig(raw, out config))
        {
            return false;
        }

        lastFingerprint = raw;
        return true;
    }

    private bool TryReadRawContent(out string raw)
    {
        try
        {
            // The relay also reads policy on new connections. Allow the settings
            // writer to atomically replace the file while a reader has it open.
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var input = new StreamReader(stream, Encoding.UTF8);
            if (input.BaseStream.Length > 4 * 65536 + 4)
            {
                raw = string.Empty;
                return false;
            }
            raw = input.ReadToEnd();
            return raw.Length is > 0 and <= 65536;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            raw = string.Empty;
            return true;
        }
        catch
        {
            raw = string.Empty;
            return false;
        }
    }

    private static bool TryParseConfig(string raw, out ClaudeDamnConfig config)
    {
        config = default!;
        try
        {
            if (raw.Length == 0)
            {
                config = ClaudeDamnConfig.CreateDefault();
                return true;
            }
            var loaded = JsonSerializer.Deserialize<ClaudeDamnConfig>(raw, JsonOptions);
            if (loaded is null) return false;
            config = SanitizeAndValidate(loaded, throwOnError: false);
            return true;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            return false;
        }
    }

    public ClaudeDamnConfig Save(ClaudeDamnConfig config, bool preserveExistingApiKeyIfEmpty = false)
    {
        var validated = SanitizeAndValidate(config, throwOnError: true);

        if (preserveExistingApiKeyIfEmpty && validated.IpReputation is not null &&
            string.IsNullOrEmpty(validated.IpReputation.Key))
        {
            var existing = Load();
            if (existing.IpReputation is not null &&
                string.Equals(existing.IpReputation.Url, validated.IpReputation.Url, StringComparison.Ordinal))
            {
                validated = validated with
                {
                    IpReputation = validated.IpReputation with { Key = existing.IpReputation.Key }
                };
            }
        }

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var serialized = JsonSerializer.Serialize(validated, JsonOptions);
        if (serialized.Length > 65536) throw new ArgumentException("配置超过 65536 个字符，请缩减自定义域名等设置");
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SavePrevious(temp, validated);
            File.WriteAllText(temp, serialized, new UTF8Encoding(false));
            File.Move(temp, _path, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }

        return validated;
    }

    public static ClaudeDamnConfig SanitizeAndValidate(ClaudeDamnConfig input, bool throwOnError)
    {
        if (input.GatewayT3Only && input.GatewayCliEnabled)
        {
            if (throwOnError) throw new ArgumentException("请选择全部独立 CLI 或仅 T3 Code。");
            input = input.WithCliScope(GatewayCliScope.T3Only);
        }
        if (input.IndependentGatewayEnabled && (input.ManagedGatewayEnabled || input.ClaudeRoutingEnabled) && throwOnError)
            throw new ArgumentException("独立网关不能与系统 TUN 或指定出口证明同时启用。");
        if (input.ManagedGatewayEnabled || input.IndependentGatewayEnabled)
        {
            if (throwOnError && (!input.WfpStrictEnabled || input.WfpAllowLoopback))
                throw new ArgumentException("网关要求启用 WFP 出站锁并关闭通用回环放行，请先停用网关再更改。");
            input = input with { WfpStrictEnabled = true, WfpAllowLoopback = false };
        }
        var proxyMode = ProxyClientModes.Normalize(input.ProxyClientMode);
        if (throwOnError && !string.IsNullOrWhiteSpace(input.ProxyClientMode) &&
            !ProxyClientModes.IsValid(input.ProxyClientMode))
        {
            throw new ArgumentException($"不支持的代理客户端模式：{input.ProxyClientMode}");
        }

        var expectedCountry = string.IsNullOrWhiteSpace(input.ExpectedExitCountry)
            ? null
            : input.ExpectedExitCountry.Trim().ToUpperInvariant();
        if (expectedCountry is not null && !Regex.IsMatch(expectedCountry, "^[A-Z]{2}$"))
        {
            if (throwOnError)
            {
                throw new ArgumentException("期望出口国家必须是两位 ISO 国家代码（例如 US、JP、SG）");
            }

            expectedCountry = null;
        }

        var expectedIp = string.IsNullOrWhiteSpace(input.ExpectedExitIp)
            ? null
            : input.ExpectedExitIp.Trim();
        if (expectedIp is not null && !IPAddress.TryParse(expectedIp, out _))
        {
            if (throwOnError)
            {
                throw new ArgumentException("期望出口 IP 格式无效");
            }

            expectedIp = null;
        }

        var allowlist = new List<string>();
        foreach (var entry in input.ExitIpAllowlist ?? [])
        {
            var ip = entry?.Trim() ?? "";
            if (!ClaudeEgress.IsPublicTarget(ip))
            {
                if (throwOnError) throw new ArgumentException($"出口 IP 白名单只能填写完整的公网 IPv4 地址，请检查“{ip}”");
                continue;
            }
            if (!allowlist.Contains(ip)) allowlist.Add(ip);
        }
        if (throwOnError && input.ExitIpAllowlistEnabled)
        {
            if (allowlist.Count == 0) throw new ArgumentException("开启出口 IP 白名单前，请至少填写一个公网 IPv4 地址");
            if (expectedIp != null && !allowlist.Contains(expectedIp))
                throw new ArgumentException("期望出口 IP 必须在白名单内。允许多个出口时请清空期望出口 IP");
        }

        var configuredDomains = new List<string>();
        foreach (var value in input.ClaudeDomains ?? Array.Empty<string>())
        {
            var parsed = ClaudeDomainCatalog.ParseConfigured(value);
            if (parsed is null)
            {
                if (throwOnError) throw new ArgumentException("Claude 域名格式无效，请填写精确主机或 *.example.com");
                configuredDomains.Add(value ?? "");
                continue;
            }

            if (!configuredDomains.Contains(parsed.Pattern, StringComparer.Ordinal))
                configuredDomains.Add(parsed.Pattern);
        }

        if (throwOnError && input.ClaudeRoutingEnabled)
        {
            var issues = ClaudeEgress.ConfigurationIssues(input with { ExpectedExitIp = expectedIp });
            if (issues.Count > 0) throw new ArgumentException(string.Join("。", issues));
        }

        var expectedLocale = string.IsNullOrWhiteSpace(input.ExpectedLocale)
            ? null
            : input.ExpectedLocale.Trim();
        if (expectedLocale is not null && !Regex.IsMatch(expectedLocale, "^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$"))
        {
            if (throwOnError)
            {
                throw new ArgumentException("期望地区 Locale 格式无效（例如 en-US、ja-JP）");
            }

            expectedLocale = null;
        }

        var clashFolder = string.IsNullOrWhiteSpace(input.ClashFolder) ? null : input.ClashFolder.Trim().Trim('"');
        if (clashFolder != null && (!Path.IsPathFullyQualified(clashFolder) || clashFolder.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            if (throwOnError) throw new ArgumentException("Clash 配置文件夹必须是本机完整路径，例如 D:\\Clash\\data");
            clashFolder = null;
        }

        var flClash = string.IsNullOrWhiteSpace(input.FlClashController)
            ? null
            : input.FlClashController.Trim();
        if (flClash is not null && !flClash.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var endpoint = ClashEndpointValidator.NormalizeLoopbackEndpoint(flClash);
            if (endpoint is null)
            {
                if (throwOnError)
                {
                    throw new ArgumentException("FlClash 控制端口只接受本机地址，例如 9090 或 127.0.0.1:9090");
                }

                flClash = null;
            }
            else
            {
                flClash = endpoint;
            }
        }
        else
        {
            flClash = null;
        }

        var proxyGroup = string.IsNullOrWhiteSpace(input.ClashProxyGroup)
            ? "GLOBAL"
            : input.ClashProxyGroup.Trim();
        if (proxyGroup.IndexOfAny(new[] { ',', '\r', '\n' }) >= 0)
        {
            if (throwOnError)
            {
                throw new ArgumentException("Clash 代理组名不能包含逗号或换行");
            }

            proxyGroup = "GLOBAL";
        }

        var webrtcPolicy = WebRtcPolicies.Normalize(input.WebRtcPolicy);
        if (throwOnError && !string.IsNullOrWhiteSpace(input.WebRtcPolicy) &&
            !WebRtcPolicies.IsValid(input.WebRtcPolicy))
        {
            throw new ArgumentException($"不支持的 WebRTC 策略：{input.WebRtcPolicy}（仅支持 proxy 或 reject）");
        }

        var lightSeconds = Math.Clamp(input.LightIntervalSeconds, 2, 60);
        var fullMinutes = Math.Clamp(input.FullIntervalMinutes, 1, 180);

        var disabled = (input.DisabledOptionalChecks ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Where(ClaudeDamnCheckIds.IsOptional)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        IpReputationConfig? ipRep = null;
        if (input.IpReputation is not null && !string.IsNullOrWhiteSpace(input.IpReputation.Url))
        {
            var url = input.IpReputation.Url.Trim();
            var probeUrl = Regex.Replace(url, @"\{\{?ip\}?\}", "198.51.100.1", RegexOptions.IgnoreCase);
            var validUrl = Uri.TryCreate(probeUrl, UriKind.Absolute, out var parsed) &&
                           string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                           !Regex.IsMatch(url, @"[\s\x00-\x1f\x7f]");
            if (!validUrl)
            {
                if (throwOnError)
                {
                    throw new ArgumentException("IP 信誉数据源 URL 必须是合法的 https:// 地址");
                }
            }
            else
            {
                var key = input.IpReputation.Key ?? string.Empty;
                if (Regex.IsMatch(key, @"[\r\n\x00-\x1f\x7f]"))
                {
                    if (throwOnError)
                    {
                        throw new ArgumentException("IP 信誉 API Key 不能包含控制字符或换行");
                    }

                    key = string.Empty;
                }

                var threshold = input.IpReputation.Threshold;
                if (double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold < 0 || threshold > 100)
                {
                    if (throwOnError)
                    {
                        throw new ArgumentException("IP 信誉风险分阈值必须在 0-100 之间");
                    }

                    threshold = 25;
                }

                var cacheDays = input.IpReputation.CacheDays;
                if (cacheDays < 1 || cacheDays > 90)
                {
                    if (throwOnError)
                    {
                        throw new ArgumentException("IP 信誉缓存天数必须在 1-90 之间");
                    }

                    cacheDays = 7;
                }

                var hours = input.IpReputation.CacheHours;
                if (hours is < 1 or > 2160)
                {
                    if (throwOnError) throw new ArgumentException("IP 信誉缓存时长必须在 1–2160 小时之间");
                    hours = null;
                }
                ipRep = new IpReputationConfig(url, key, threshold, cacheDays, hours, input.IpReputation.CrossValidate, input.IpReputation.QueryIsc);
            }
        }

        return input with
        {
            ProxyClientMode = proxyMode,
            VpnAdapterPattern = string.IsNullOrWhiteSpace(input.VpnAdapterPattern) ? null : input.VpnAdapterPattern.Trim(),
            ExpectedExitCountry = expectedCountry,
            ExpectedExitIp = expectedIp,
            ExitIpAllowlist = allowlist.Count > 0 ? allowlist : null,
            ExitIpAllowlistStarted = input.ExitIpAllowlistStarted || input.ExitIpAllowlistEnabled,
            ClaudeDomains = configuredDomains.Count == 0 ? null : configuredDomains,
            ExpectedLocale = expectedLocale,
            FlClashController = flClash,
            GatewayToolPaths = GatewayTools.Normalize(input.GatewayToolPaths),
            ClashFolder = clashFolder,
            ClashProxyGroup = proxyGroup,
            LightIntervalSeconds = lightSeconds,
            FullIntervalMinutes = fullMinutes,
            DisabledOptionalChecks = disabled,
            IpReputation = ipRep,
            WebRtcPolicy = webrtcPolicy
        };
    }
}

public static class ClashEndpointValidator
{
    public static string? NormalizeLoopbackEndpoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var addr = raw.Trim();
        if (addr.StartsWith("unix://", StringComparison.OrdinalIgnoreCase) ||
            addr.StartsWith('/') ||
            addr.StartsWith('\\') ||
            addr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (Regex.IsMatch(addr, @"^\d{1,5}$"))
        {
            addr = "127.0.0.1:" + addr;
        }

        addr = Regex.Replace(addr, @"^0\.0\.0\.0:", "127.0.0.1:");
        addr = Regex.Replace(addr, @"^\[::\]:", "127.0.0.1:");
        addr = Regex.Replace(addr, @"^:", "127.0.0.1:");
        if (!addr.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            addr = "http://" + addr;
        }

        if (!Uri.TryCreate(addr, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var host = uri.Host.Trim('[', ']').ToLowerInvariant();
        if (host is not ("127.0.0.1" or "localhost" or "::1"))
        {
            return null;
        }

        if (uri.Port < 1 || uri.Port > 65535)
        {
            return null;
        }

        return $"127.0.0.1:{uri.Port}";
    }
}

public sealed class IpHistoryStore
{
    private const long WindowSeconds = 172800; // 48 hours
    private readonly string _directory;
    private readonly string _historyPath;

    public IpHistoryStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id);
        // Legacy iphistory.log and lastip.txt also included idle checks.
        _historyPath = Path.Combine(_directory, "claude-usage-ips.log");
    }

    public (string PreviousIp, int UniqueCount48h) RecordAndInspect(string currentIp, DateTimeOffset nowUtc)
    {
        var now = nowUtc.ToUnixTimeSeconds();
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        var previous = string.Empty;
        if (File.Exists(_historyPath))
        {
            foreach (var line in File.ReadLines(_historyPath, Encoding.ASCII))
            {
                // Older versions added a third column.
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length is not (2 or 3) || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var stamp)
                    || stamp < now - WindowSeconds || stamp > now || !IPAddress.TryParse(parts[0], out _)) continue;
                seen[parts[0]] = stamp;
                previous = parts[0];
            }
        }
        if (!IPAddress.TryParse(currentIp, out _)) return (previous, seen.Count);

        // Each line is IP and last sighting. The last line is the previous exit.
        Directory.CreateDirectory(_directory);
        seen.Remove(currentIp);
        var lines = seen.Select(pair => $"{pair.Key} {pair.Value}").Append($"{currentIp} {now}");
        WriteAtomically(_historyPath, string.Join('\n', lines) + "\n", Encoding.ASCII);
        return (previous, seen.Count + 1);
    }

    private static void WriteAtomically(string path, string content, Encoding encoding)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, content, encoding);
            File.Move(tmp, path, true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }
}

public sealed class ClaudeDamnLogger
{
    private const long MaxLogBytes = 524288; // 512 KiB
    private const string HttpsCode = @"(?:[1-5][0-9]{2}|missing|timeout|cooldown|route|dns|tls|proxy|connect|transport|invalid)";
    private const string HttpsBlocker = @"(?:proxy-client|vpn-adapter|default-route|wfp-policy|firewall-readiness|tcp-only-policy|live-routes|ipv6|claude-routing|egress-ip)";
    private static readonly Regex SafeHttpsCode = new(@"\A" + HttpsCode + @"\z");
    private static readonly Regex SafeHttpsBlocker = new(@"\A" + HttpsBlocker + @"\z");
    private const string TcpSource = @"[A-Za-z0-9._-]{1,40}>(?:local|remote|unknown):[0-9]{1,5}(?:\([A-Za-z0-9._-]{1,40}\))?";
    private const string TcpSources = TcpSource + "(?:," + TcpSource + "){0,5}";
    private static readonly Regex SafeTcpSources = new(@"\A" + TcpSources + @"\z");
    private static readonly Regex SafeLinePattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z action=[a-z0-9-]+ status=[a-z0-9-]+ duration_ms=\d+" +
        @"(?: (?!https-)[a-z0-9-]+=(?:ok|warn|fail|unknown|skip)| https-state=(?:blocked|cached|stale|not-collected|truncated)" +
        @"| (?:proxied|direct|unverified|sentry|desktop-ingest|analytics|tcp-unexpected|tcp-established|tcp-local|tcp-nonlocal|tcp-pairs)=[0-9]{1,7}" +
        @"| gateway-telemetry-blocked=[0-9]{1,19}| wfp-source=[A-Za-z0-9._-]{1,40}>(?:tcp|udp|other):[0-9]{1,5}" +
        @"| tcp-source=" + TcpSources +
        @"| steps=[a-z0-9-]{1,40}:[0-9]{1,9}(?:,[a-z0-9-]{1,40}:[0-9]{1,9}){0,31}" +
        @"| https-blocked-by=" + HttpsBlocker + @"| https-(?:api|platform|web|claude|anthropic|custom-[1-9][0-9]?)=" + HttpsCode + @")*\z",
        RegexOptions.Compiled);

    private readonly string _logPath;
    private readonly object _gate = new();

    public ClaudeDamnLogger(string? logPath = null)
    {
        _logPath = logPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id,
            "logs",
            "claude-damn.log");
    }

    public string LogPath => _logPath;

    private Guid _auditInstance;
    private long _auditSequence;
    private bool? _listening;

    // A full check and the next light check can both contain the same helper events.
    public void LogGatewayAudit(GatewayAuditSnapshot? audit, bool enabled)
    {
        if (audit == null || audit.Instance == Guid.Empty || audit.Events == null) return;
        lock (_gate)
        {
            if (_auditInstance != audit.Instance)
            {
                _auditInstance = audit.Instance;
                _auditSequence = 0;
                _listening = null;
            }
            if (enabled && _listening != audit.Listening)
                LogAction("wfp-listener", audit.Listening ? "active" : "unavailable", 0);
            _listening = enabled ? audit.Listening : null;
            foreach (var item in audit.Events)
            {
                if (item == null || item.Sequence <= _auditSequence) continue;
                if (enabled && item.Sequence > _auditSequence + 1) LogAction("gateway-audit", "gap", 0);
                _auditSequence = item.Sequence;
                if (!enabled) continue;
                var at = item.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                if (item.Kind == GatewayAuditKind.WfpDenied)
                {
                    var program = string.Concat((item.Program ?? "").Take(40)
                        .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_'));
                    var protocol = item.Protocol switch { 6 => "tcp", 17 => "udp", _ => "other" };
                    var action = item.Shared ? "tool-wfp-drop" : item.Cli ? "cli-wfp-drop" : "wfp-drop";
                    var stage = item.Reauthorized ? "reauth-denied" : item.Protocol == 6 ? "denied-before-connect" : "send-denied";
                    Append($"{at} action={action} status={stage} duration_ms=0 wfp-source={(program.Length == 0 ? "unknown" : program)}>{protocol}:{item.Port}");
                }
                else if (item.Kind is GatewayAuditKind.ExitAccepted or GatewayAuditKind.ExitRejected)
                {
                    var state = item.Kind == GatewayAuditKind.ExitAccepted ? "accepted" : "rejected";
                    Append($"{at} action=gateway-exit status={state} duration_ms=0 exit-changed={(item.Changed ? "warn" : "skip")}");
                }
            }
        }
    }

    public void LogRouteAudit(LiveRouteAudit audit, bool enabled)
    {
        if (!enabled) return;
        // Counts only. Do not write controller metadata or the per-request destination.
        LogAction("live-audit", audit.Status.ToString().ToLowerInvariant(), 0, audit: audit);
    }

    public void LogAction(
        string action,
        string status,
        long durationMs,
        IReadOnlyList<CheckResult>? checks = null,
        bool enabled = true,
        LiveRouteAudit? audit = null,
        string steps = "")
    {
        if (!enabled)
        {
            return;
        }

        var safeAction = SanitizeToken(action, "unknown");
        var safeStatus = SanitizeToken(status, "unknown");
        var safeDuration = Math.Max(0, durationMs);
        var builder = new StringBuilder();
        builder.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        builder.Append(" action=").Append(safeAction);
        builder.Append(" status=").Append(safeStatus);
        builder.Append(" duration_ms=").Append(safeDuration);

        if (checks is not null)
        {
            foreach (var check in checks)
            {
                var safeId = SanitizeToken(check.Id, string.Empty);
                if (!string.IsNullOrEmpty(safeId))
                {
                    builder.Append(' ').Append(safeId).Append('=').Append(check.Status.ToString().ToLowerInvariant());
                    if (check.Id == ClaudeDamnCheckIds.ClaudeDomains && check.Status != CheckStatus.Skip)
                        AppendHttpsSummary(builder, check);
                    if (ClaudeDamnCheckIds.BaseId(check.Id) == ClaudeDamnCheckIds.ActiveConnections && check.Evidence.GetValueOrDefault("stale") != "true")
                    {
                        // Counts, program names and target ports. Never persist addresses, PIDs or paths here.
                        void Count(string key, string label)
                        {
                            if (int.TryParse(check.Evidence.GetValueOrDefault(key), out var count) && count is >= 0 and <= 9999999)
                                builder.Append(' ').Append(label).Append('=').Append(count);
                        }
                        Count("unexpected_count", "tcp-unexpected");
                        Count("loopback_count", "tcp-local");
                        Count("nonloopback_count", "tcp-nonlocal");
                        Count("internal_pairs", "tcp-pairs");
                        if (check.Evidence.GetValueOrDefault("connection_state") == "established")
                            Count("unexpected_count", "tcp-established");
                        if (check.Evidence.GetValueOrDefault("unexpected_sources") is { } sources && SafeTcpSources.IsMatch(sources))
                            builder.Append(" tcp-source=").Append(sources);
                    }
                }
            }
        }

        if (audit is not null)
        {
            if (audit.GatewayBlocked is { } blocked) builder.Append(" gateway-telemetry-blocked=").Append(blocked);
            // Independent mode samples telemetry, not controller routes. No observation is not a zero count.
            if (audit.ControllerMode == "gateway" || !audit.Collected)
                builder.Append(" proxied=unknown direct=unknown unverified=unknown");
            else
                builder.Append(" proxied=").Append(audit.Proxied).Append(" direct=").Append(audit.Direct)
                    .Append(" unverified=").Append(audit.Unknown);
            builder.Append(" sentry=").Append(audit.Sentry)
                .Append(" desktop-ingest=").Append(audit.DesktopIngestCount).Append(" analytics=").Append(audit.Analytics)
                .Append(" telemetry-enabled=").Append(audit.TelemetryEnabled ? "ok" : "skip")
                .Append(" global-dns=").Append(audit.ControllerMode != "global" || !audit.TelemetryEnabled ? "skip" :
                    audit.MatchesTelemetrySetting(true) ? "ok" : "unknown")
                .Append(" desktop-reject=").Append(audit.RejectVerified ? "ok" :
                    audit.Collected && !audit.TelemetryEnabled ? "skip" : "unknown");
        }
        if (steps.Length > 0) builder.Append(" steps=").Append(steps);
        Append(builder.ToString());
    }

    private void Append(string line)
    {
        if (!SafeLinePattern.IsMatch(line))
        {
            return;
        }

        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var entryBytes = Encoding.UTF8.GetByteCount(line + "\n");
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length + entryBytes > MaxLogBytes)
                {
                    File.Move(_logPath, _logPath + ".1", true);
                }

                File.AppendAllText(_logPath, line + "\n", new UTF8Encoding(false));
            }
            catch
            {
            }
        }
    }

    private static void AppendHttpsSummary(StringBuilder builder, CheckResult check)
    {
        if (check.Evidence.GetValueOrDefault("stale") == "true")
        {
            builder.Append(" https-state=stale");
            return;
        }
        if (check.Evidence.TryGetValue("blocked_by", out var blockers))
        {
            builder.Append(" https-state=blocked");
            foreach (var blocker in blockers.Split(','))
                if (SafeHttpsBlocker.IsMatch(blocker)) builder.Append(" https-blocked-by=").Append(blocker);
            return;
        }
        if (check.HttpsResults is not { Count: > 0 } results)
        {
            builder.Append(" https-state=not-collected");
            return;
        }
        if (check.IsCached) builder.Append(" https-state=cached");
        var custom = 0;
        foreach (var result in results)
        {
            var label = result.Domain switch
            {
                "api.anthropic.com" => "api",
                "platform.claude.com" => "platform",
                "claude.ai" => "web",
                "claude.com" => "claude",
                "anthropic.com" => "anthropic",
                _ => $"custom-{++custom}"
            };
            if (custom > 99)
            {
                builder.Append(" https-state=truncated");
                break;
            }
            builder.Append(" https-").Append(label).Append('=').Append(SafeHttpsCode.IsMatch(result.Code) ? result.Code : "invalid");
        }
    }

    public IReadOnlyList<string> ReadSanitizedTail(int maxLines = 2000)
    {
        if (!File.Exists(_logPath))
        {
            return Array.Empty<string>();
        }

        try
        {
            return File.ReadAllLines(_logPath, Encoding.UTF8)
                .Where(line => SafeLinePattern.IsMatch(line))
                .TakeLast(maxLines)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>The lines that recorded a block, from the rotated file as well.</summary>
    public IReadOnlyList<string> ReadBlocks()
    {
        var lines = new List<string>();
        foreach (var path in new[] { _logPath + ".1", _logPath })
        {
            try
            {
                // Never in the way of the app, which may be writing to the same file.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                    if (line.Contains("trip-block ", StringComparison.Ordinal) && SafeLinePattern.IsMatch(line)) lines.Add(line);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Those blocks are listed without a cause.
            }
        }
        return lines;
    }

    private static string SanitizeToken(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var cleaned = Regex.Replace(value.Trim().ToLowerInvariant(), @"[^a-z0-9-]", "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }
}

public static class DiagnosticsExporter
{
    public static void ExportZip(
        string destinationZipPath,
        ClaudeDamnConfig config,
        ClaudeDamnState state,
        ClaudeDamnReport? report,
        ClaudeDamnLogger logger)
    {
        if (string.IsNullOrWhiteSpace(destinationZipPath))
        {
            throw new ArgumentException("请指定诊断包导出路径", nameof(destinationZipPath));
        }

        var stageDir = Path.Combine(Path.GetTempPath(), "cdg-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageDir);
        try
        {
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };

            var envPayload = new
            {
                schema_version = 2,
                app = "claude-damn",
                app_version = typeof(DiagnosticsExporter).Assembly.GetName().Version?.ToString(3),
                // Different from the app when the assistant was not restarted after an update.
                helper_version = Regex.Match(report?.Network.HelperDetail ?? "", @"版本 (\d+\.\d+\.\d+)") is { Success: true } helper
                    ? helper.Groups[1].Value : null,
                platform = "Windows",
                os_version = Environment.OSVersion.VersionString,
                dotnet_version = Environment.Version.ToString(),
                generated_at = DateTimeOffset.UtcNow.ToString("o")
            };
            File.WriteAllText(
                Path.Combine(stageDir, "environment.json"),
                JsonSerializer.Serialize(envPayload, jsonOptions),
                new UTF8Encoding(false));

            var checkStatuses = report?.AllChecks.ToDictionary(
                check => check.Id,
                check => check.Status.ToString().ToLowerInvariant(),
                StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, string>();
            var recentPayload = new
            {
                observed_at = report?.ObservedAt.ToString("o"),
                blocked = state.Blocked,
                cli_blocked = state.CliBlocked,
                cli_block_unconfirmed = state.CliBlockUnconfirmed,
                timezone_override_active = state.TimezoneOverrideActive,
                wfp_policy_state = report?.Network.WfpPolicyState ?? "unknown",
                routing_rule_count = report?.Network.ClaudeEgress?.Routes.Count,
                routing_flow_count = report?.Network.ClaudeEgress?.Flows.Count,
                proxy_client_mode = config.ProxyClientMode,
                checks = checkStatuses
            };
            File.WriteAllText(
                Path.Combine(stageDir, "recent-status.json"),
                JsonSerializer.Serialize(recentPayload, jsonOptions),
                new UTF8Encoding(false));

            // Redact API key & expected IP from exported config
            var redactedConfig = new
            {
                proxy_client_mode = config.ProxyClientMode,
                expected_exit_country = config.ExpectedExitCountry,
                expected_exit_ip_configured = !string.IsNullOrWhiteSpace(config.ExpectedExitIp),
                exit_ip_allowlist_enabled = config.ExitIpAllowlistEnabled,
                independent_gateway_enabled = config.IndependentGatewayEnabled,
                gateway_timezone_sync_enabled = config.GatewayTimezoneSyncEnabled,
                gateway_cli_enabled = config.GatewayCliEnabled,
                gateway_t3_only = config.GatewayT3Only,
                gateway_browser_enabled = config.GatewayBrowserEnabled,
                gateway_ssh_enabled = config.GatewaySshEnabled,
                gateway_tool_count = config.GatewayToolPaths?.Count ?? 0,
                claude_routing_enabled = config.ClaudeRoutingEnabled,
                routing_key_configured = !string.IsNullOrWhiteSpace(config.RoutingGatewayPublicKey),
                expected_locale = config.ExpectedLocale,
                wfp_strict_enabled = config.WfpStrictEnabled,
                wfp_allow_loopback = config.WfpAllowLoopback,
                tcp_only_enabled = config.TcpOnlyEnabled,
                block_desktop_telemetry = config.BlockDesktopTelemetry,
                block_gateway_analytics = config.BlockGatewayAnalytics,
                disable_cli_telemetry = config.DisableCliTelemetry,
                webrtc_policy = WebRtcPolicies.Normalize(config.WebRtcPolicy),
                allow_optional_failures = config.AllowOptionalFailures,
                logging_enabled = config.LoggingEnabled,
                disabled_optional_checks = config.DisabledOptionalChecks ?? Array.Empty<string>(),
                ip_reputation = config.IpReputation is null
                    ? null
                    : new
                    {
                        url_host = ExtractSafeHost(config.IpReputation.Url),
                        key_configured = !string.IsNullOrEmpty(config.IpReputation.Key),
                        threshold = config.IpReputation.Threshold,
                        cache_hours = config.IpReputation.EffectiveCacheHours,
                        cross_validate = config.IpReputation.UseBuiltInSources,
                        query_isc = config.IpReputation.QueryIsc
                    }
            };
            File.WriteAllText(
                Path.Combine(stageDir, "config-redacted.json"),
                JsonSerializer.Serialize(redactedConfig, jsonOptions),
                new UTF8Encoding(false));

            var logs = logger.ReadSanitizedTail(2000);
            var events = config.LoggingEnabled ? new NetworkHistory(logger).Recent(30) : [];
            File.WriteAllLines(Path.Combine(stageDir, "network-events.log"), events.Select(item =>
                $"{item.Time.UtcDateTime:O} {item.Kind}"), new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(stageDir, "claude-damn.log"),
                string.Join("\n", logs) + "\n",
                new UTF8Encoding(false));

            if (File.Exists(destinationZipPath))
            {
                File.Delete(destinationZipPath);
            }

            ZipFile.CreateFromDirectory(stageDir, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private static string ExtractSafeHost(string? templateUrl)
    {
        if (string.IsNullOrWhiteSpace(templateUrl))
        {
            return string.Empty;
        }

        var normalized = Regex.Replace(templateUrl.Trim(), @"\{\{?ip\}?\}", "198.51.100.1", RegexOptions.IgnoreCase);
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns
            ? uri.Host : string.Empty;
    }
}
