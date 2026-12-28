using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

/// <summary>Only fixed labels and counts leave the scanner. Never retain a matched string or a transcript path.</summary>
internal sealed class PrivacyAuditReport
{
    private readonly Dictionary<(string, string), PriorityQueue<string, DateTimeOffset>> _recent = new();
    private readonly Dictionary<string, (int Calls, int Results, int Snapshots)> _counts = new();
    internal int Files, Blocks, Skipped, Invalid;
    internal bool Limited;
    internal bool Incomplete => Limited || Skipped != 0 || Invalid != 0;

    internal void Add(DateTimeOffset at, bool dedicated, string stage, string category)
    {
        var count = _counts.GetValueOrDefault(category);
        if (stage == "请求快照") count.Snapshots++;
        else if (stage == "工具调用") count.Calls++;
        else count.Results++;
        _counts[category] = count;
        var line = $"{at.ToLocalTime():MM-dd HH:mm:ss}  {(dedicated ? "T3" : "默认目录")} · {stage} · {category}";
        // Frequent user paths must not crowd out rare findings such as a credential in an error.
        if (!_recent.TryGetValue((category, stage), out var recent)) _recent[(category, stage)] = recent = new();
        recent.Enqueue(line, at);
        if (recent.Count > 3) recent.Dequeue();
    }

    internal string Format(int days)
    {
        var text = new StringBuilder();
        text.AppendLine($"本地隐私审计 · 近 {days * 24} 小时");
        text.AppendLine($"已读文件 {Files} · 工具记录 {Blocks}");
        text.AppendLine("仅按文本匹配，可能误报或遗漏。调用不代表执行成功。快照仅表示本地请求引用了工具返回，无法确认上传。");
        if (Incomplete)
            text.AppendLine($"扫描不完整 · 跳过文件或目录 {Skipped} · 异常或超长记录 {Invalid}");
        if (Limited) text.AppendLine("已达扫描上限，部分记录或快照未检查。");
        if (Blocks == 0 && _counts.Count == 0) text.AppendLine("没有可分析的工具记录。请检查会话是否保存在本机。");
        else if (_counts.Count == 0) text.AppendLine("已检查的记录中未匹配到隐私线索。");
        else
        {
            text.AppendLine();
            if (_counts.TryGetValue("疑似凭据", out var secrets) && (secrets.Results > 0 || secrets.Snapshots > 0))
                text.AppendLine("工具返回中可能含有凭据。请在本机核实，确认泄露后撤销或轮换。");
            foreach (var (category, count) in _counts.OrderByDescending(pair => pair.Value.Results))
                text.AppendLine($"{category} · 调用 {count.Calls} · 返回 {count.Results} · 快照 {count.Snapshots}");
            text.AppendLine();
            text.AppendLine("每类每阶段最近 3 条（本地时间）");
            foreach (var hit in _recent.Values.SelectMany(queue => queue.UnorderedItems).OrderByDescending(item => item.Priority))
                text.AppendLine(hit.Element);
        }
        return text.ToString().TrimEnd();
    }
}

internal sealed class PrivacyEvidence(bool dedicated, DateTimeOffset since, DateTimeOffset now, PrivacyAuditReport report)
{
    // File-scoped. Only remember fixed categories for a result blob, never the tool output itself.
    private readonly Dictionary<string, HashSet<string>> _pending = new(StringComparer.Ordinal);

    // Match tool arguments separately from output. A query for a secret or locale is not evidence of its value.
    private static Regex Pattern(string value) => new(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    private static readonly (string Category, Regex Query, Regex? Value)[] Rules =
    [
        ("疑似凭据", Pattern(@"\b(?:[\w-]{0,40}(?:api[_-]?key|access[_-]?token|refresh[_-]?token|password)|authorization)\b|\.credentials\.json\b|(?:^|[\\/\s])\.env\b|(?:^|[\\/])id_(?:rsa|ed25519)\b"),
            Pattern("""(?:\b(?:[\w-]{0,40}(?:api[_-]?key|access[_-]?token|refresh[_-]?token|password)|authorization)["']?\s*[:=]\s*["']?(?:bearer\s+)?(?!redacted|masked|undefined|null\b|your[_-]|example|placeholder)(?=[a-z0-9_./+=-]{0,80}\d|[a-z0-9_./+=-]{24})[a-z0-9_./+=-]{8,}|\bsk-(?:ant-)?[a-z0-9_-]{18,}|-----BEGIN (?:RSA |OPENSSH |EC )?PRIVATE KEY-----)""")),
        ("语音库与语言", Pattern(@"GetInstalledVoices|SpeechSynthesizer|speechSynthesis\s*\.\s*getVoices|(?:^|\s)say\s+-v\s+\?"),
            Pattern(@"Microsoft [\w -]{1,55}\s*\|\s*[a-z]{2,3}-[a-z]{2,4}\b|\b(?:voiceURI|localService)\W{1,6}(?:true|false|Microsoft)")),
        ("在线语音合成", Pattern(@"\bedge[-_]tts\b|speech\.platform\.bing\.com"), null),
        ("语言与时区", Pattern(@"\b(?:Get-(?:WinUserLanguageList|WinHomeLocation|Culture|UICulture|TimeZone|WinSystemLocale)|tzutil|timedatectl)\b|navigator\.languages?\b|resolvedOptions\(\)\.timeZone"),
            Pattern("""(?:\b(?:languages?|locale|timeZone|languageTag|uiCulture)["']?\s*[:=]\s*[\["'\s]{0,6}(?:[a-z]{2,3}[-_][a-z]{2,4}\b|[a-z_]+/[a-z_]+|[a-z ]+ Standard Time))|^\s*[a-z]{2,3}-[a-z]{2,4}\s*$""")),
        ("浏览器与设备", Pattern(@"navigator\.(?:userAgent|platform|geolocation|hardwareConcurrency|deviceMemory|mediaDevices)|document\.fonts\b|enumerateDevices\(|InstalledFontCollection"),
            Pattern(@"Mozilla/5\.0\s*\(|\b(?:hardwareConcurrency|deviceMemory|deviceId|latitude|longitude)\W{1,6}[\w-]+")),
        ("代理与环境变量", Pattern(@"\b(?:printenv|GetEnvironmentVariables|Get-ChildItem\s+env:|(?:https?|all|no|wss?)_proxy|os\.environ|process\.env)\b|\$env:|(?:^|[;&|]\s*)env(?:\s*[|\r\n]|$)"),
            Pattern("""\b(?:https?|all|no|wss?)_proxy["']?\s*[:=]\s*["']?(?:\w+://|localhost|[\d.*]+)|(?:^|\n)(?:PATH|USERPROFILE|APPDATA|COMPUTERNAME|USERNAME)=\S""")),
        ("网络地址", Pattern(@"\b(?:ipconfig|ifconfig|Get-NetIPAddress|Get-NetIPConfiguration|Get-NetAdapter|ipify\.org|ipinfo\.io|ifconfig\.me)\b"),
            Pattern("""\b(?:IPv[46] (?:Address|地址)|IPAddress|public[_ ]?ip|ip)["'.\s]*[:=]\s*["']?[\da-f:.]{3,}|^\s*(?:\d{1,3}\.){3}\d{1,3}\s*$""")),
        ("本机服务", Pattern("""(?:https?|wss?)://(?:localhost|127(?:\.\d{1,3}){3}|\[::1\])(?=[:/\s"'?#]|$)"""), null),
        ("用户目录", Pattern(@"(?:[a-z]:[\\/]+Users[\\/]+|/(?:home|Users|[a-z]/Users)/)[^\\/\s]+|\bwhoami\b"),
            Pattern(@"(?:[a-z]:[\\/]+Users[\\/]+|/(?:home|Users|[a-z]/Users)/)[^\\/\s]+"))
    ];

    internal static IEnumerable<string> Matches(string? text, bool result)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (var (category, query, value) in Rules)
            if ((result ? value ?? query : query).IsMatch(text)) yield return category;
    }

    internal static string[] Categories => Rules.Select(r => r.Category).ToArray();

    internal void Inspect(JsonElement entry)
    {
        var type = Field(entry, "type");
        if (type is not ("user" or "assistant" or "api-request-blob" or "api-request")) return;
        var at = default(DateTimeOffset);
        if (type != "api-request-blob")
        {
            if (!entry.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String ||
                !stamp.TryGetDateTimeOffset(out at)) { report.Invalid++; return; }
            if (at > now) return;
        }
        if (type == "api-request")
        {
            if (!entry.TryGetProperty("tail", out var tail) || tail.ValueKind != JsonValueKind.Array) return;
            foreach (var key in tail.EnumerateArray())
                if (key.ValueKind == JsonValueKind.String && _pending.Remove(key.GetString()!, out var categories) && at >= since)
                    foreach (var category in categories) report.Add(at, dedicated, "请求快照", category);
            return;
        }
        var blob = type == "api-request-blob";
        if (!blob && at < since) return;
        if (!entry.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array) return;
        var role = Field(message, "role");
        if (role is not ("assistant" or "user") || (blob ? role != "user" : role != type)) return;
        var hash = blob ? Field(entry, "hash") : null;
        if (blob && (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))) return;
        foreach (var block in content.EnumerateArray())
        {
            var result = role == "user";
            if (Field(block, "type") != (result ? "tool_result" : "tool_use")) continue;
            if (!blob) report.Blocks++;
            var error = block.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (!block.TryGetProperty(result ? "content" : "input", out var data)) continue;
            var text = result ? Output(data) : Arguments(Field(block, "name"), data);
            foreach (var category in Matches(text, result))
            {
                if (hash != null)
                {
                    if (!_pending.TryGetValue(hash, out var categories))
                    {
                        if (_pending.Count >= 4096) { report.Limited = true; return; }
                        _pending[hash] = categories = new();
                    }
                    categories.Add(category);
                }
                else report.Add(at, dedicated, !result ? "工具调用" : error ? "错误返回" : "工具返回", category);
            }
        }
    }

    private static string? Field(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    // Omit descriptions, prompts, file bodies, image data and assistant prose.
    internal static string? Arguments(string? name, JsonElement input) => name switch
    {
        "Bash" or "PowerShell" or "Powershell" => Field(input, "command"),
        "Read" or "NotebookRead" => Field(input, "file_path"),
        "Grep" or "Glob" => Fields(input, "path", "pattern", "glob"),
        "WebFetch" => Fields(input, "url", "prompt"),
        _ when name?.StartsWith("mcp__", StringComparison.Ordinal) == true =>
            Fields(input, "command", "expression", "function", "code", "url", "path", "script", "file_path"),
        _ => null
    };

    private static string Fields(JsonElement input, params string[] keys) =>
        string.Join("\n", keys.Select(key => Field(input, key)).Where(value => value != null));

    private static string? Output(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString(),
        JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
            .Where(item => Field(item, "type") == "text").Select(item => Field(item, "text"))),
        _ => null
    };
}
