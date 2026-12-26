using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudeDamn.Core;

/// <summary>T3 Code, the desktop app that runs the standalone Claude CLI. <see cref="T3CodeSetup"/> writes its settings.</summary>
public static class T3CodeLauncher
{
    public const string NotFound = "未找到 T3 Code，请先安装并运行一次。";
    public const string MissingCopy = "未找到 T3 Code 专用 Claude。请在首页启动 T3 Code 自动准备，或运行 prepare-t3-code.ps1。";
    public const string DedicatedNotice = "仅保护 T3 Code 专用的 Claude 程序。终端原有 CLI 和本机中转保持原设置。在 claude-damn 中点击「启动 T3 Code」，会自动为 Claude 提供方写入专用程序、独立配置目录和代理变量，并关闭用量访问。账号未登录时会打开 Claude 官方登录。";

    // The privileged helper never takes an executable path from provider settings.
    private static readonly string DedicatedRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallationIdentity.Id, "T3Code");
    public static string DedicatedExecutable => Path.Combine(DedicatedRoot, "bin", "claude.exe");
    public static string ProfileRoot => Path.Combine(DedicatedRoot, "profiles");
    public static bool HasDedicatedCopy() =>
        File.Exists(DedicatedExecutable) && !File.GetAttributes(DedicatedExecutable).HasFlag(FileAttributes.ReparsePoint) &&
        !File.GetAttributes(Path.GetDirectoryName(DedicatedExecutable)!).HasFlag(FileAttributes.ReparsePoint) &&
        !File.GetAttributes(DedicatedRoot).HasFlag(FileAttributes.ReparsePoint);

    public static string? FindExecutable()
    {
        using var command = Registry.CurrentUser.OpenSubKey(@"Software\Classes\t3code\shell\open\command");
        if (ExecutableOf(command?.GetValue(null) as string) is { } registered && File.Exists(registered)) return registered;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "t3code");
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "T3 Code*.exe")
            .FirstOrDefault(path => IsHostName(Path.GetFileName(path))) : null;
    }

    internal static bool IsHostName(string name) =>
        name.Equals("T3 Code.exe", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("T3 Code (", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(").exe", StringComparison.OrdinalIgnoreCase);

    // The registered command is "<path>" "%1". The process check recognizes the sessions by this
    // file name, so nothing else is started from here.
    internal static string? ExecutableOf(string? command)
    {
        var parts = command?.Trim().Split('"');
        if (parts is not ["", var path, ..]) return null;
        var name = Path.GetFileName(path);
        return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
            IsHostName(name) ? path : null;
    }

    /// <summary>Claude providers in T3 Code whose own environment variables do not point at the gateway.</summary>
    public static IReadOnlyList<string> ProvidersWithoutGateway(bool disableTelemetry = false) =>
        CheckProviders(disableTelemetry, false);

    /// <summary>Enabled Claude providers that already use the dedicated program and a profile of their own.</summary>
    public static IReadOnlyList<T3Account> DedicatedAccounts()
    {
        try { return DedicatedAccounts(File.ReadAllText(SettingsPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return []; }
    }

    internal static IReadOnlyList<T3Account> DedicatedAccounts(string settings)
    {
        using var doc = JsonDocument.Parse(settings);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("providerInstances", out var instances) ||
            instances.ValueKind != JsonValueKind.Object) return [];
        return instances.EnumerateObject()
            .Where(item => UsesDedicatedAccount(item) &&
                !(item.Value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False))
            .Select(item => new T3Account(item.Name, NameOf(item))).ToArray();
    }

    internal static string SettingsPath
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("T3CODE_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
            return Path.Combine(home, "userdata", "settings.json");
        }
    }

    public static IReadOnlyList<string> CheckProviders(bool disableTelemetry, bool dedicated)
    {
        try { return ProvidersWithoutGateway(File.ReadAllText(SettingsPath), disableTelemetry, dedicated); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return ["Claude"]; }
    }

    internal static IReadOnlyList<string> ProvidersWithoutGateway(string settings, bool disableTelemetry = false,
        bool dedicated = false) =>
        InspectProviders(settings, disableTelemetry, dedicated).Where(item => !item.Ready).Select(item => item.Name).ToArray();

    /// <summary>Every enabled Claude provider with all it needs, met or not.</summary>
    internal static IReadOnlyList<T3Provider> InspectProviders(string settings, bool disableTelemetry, bool dedicated)
    {
        using var doc = JsonDocument.Parse(settings);
        var providers = new List<T3Provider>();
        var builtInListed = false;
        var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("providerInstances", out var instances) && instances.ValueKind == JsonValueKind.Object)
            foreach (var item in instances.EnumerateObject())
            {
                builtInListed |= item.Name == "claudeAgent";
                if (item.Name != "claudeAgent" && Text(item.Value, "driver") != "claudeAgent") continue;
                if (item.Value.ValueKind == JsonValueKind.Object &&
                    item.Value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False) continue;
                var needs = dedicated ? AccountNeeds(item, shared: !profiles.Add(item.Name)) : [];
                providers.Add(new(item.Name, NameOf(item), [.. needs, new("环境变量", VariableProblem(item.Value, disableTelemetry))]));
            }
        // T3 Code offers its built-in Claude provider even when the file does not list it.
        if (!builtInListed || dedicated && providers.Count == 0)
            providers.Insert(0, new("claudeAgent", "Claude", [new("提供方", builtInListed ? "没有启用" : "T3 Code 的设置中还没有这一项")]));
        return providers;
    }

    private static string NameOf(JsonProperty item) => Text(item.Value, "displayName") is { Length: > 0 } name ? name : item.Name;

    private static bool UsesDedicatedAccount(JsonProperty item) =>
        VariablesOf(item.Value) != null && AccountNeeds(item, shared: false).All(need => need.Problem == null);

    /// <summary>What keeps the account of one provider apart from every other.</summary>
    private static IReadOnlyList<T3Requirement> AccountNeeds(JsonProperty item, bool shared)
    {
        var provider = item.Value;
        var config = provider.ValueKind == JsonValueKind.Object && provider.TryGetProperty("config", out var value) ? value : default;
        var overrides = (VariablesOf(provider) ?? []).Select(entry => Text(entry, "name").Trim()).Where(OverridesAccount).ToArray();
        string? Profile()
        {
            if (shared) return "与另一个提供方共用";
            if (item.Name.Length == 0 || !item.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return "提供方 ID 含有不支持的字符";
            var folder = Path.Combine(ProfileRoot, item.Name);
            if (!Text(config, "homePath").Equals(folder, StringComparison.OrdinalIgnoreCase)) return "没有指向这个提供方的独立目录";
            return new[] { ProfileRoot, folder }.Any(path =>
                Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) ? "目录不能是链接" : null;
        }
        return
        [
            .. Text(provider, "driver") == "claudeAgent" ? Array.Empty<T3Requirement>() : [new("提供方类型", "不是 Claude")],
            new("程序路径", Text(config, "binaryPath").Equals(DedicatedExecutable, StringComparison.OrdinalIgnoreCase) ? null : "没有指向专用程序"),
            new("配置目录", Profile()),
            new("用量访问", Text(provider, "usageAccess") switch { "denied" => null, "allowed" => "已开启，需要关闭", _ => "没有设置，需要关闭" }),
            new("账号变量", overrides.Length == 0 ? null : $"{string.Join("、", overrides)} 会改变账号或接口地址")
        ];
    }

    private static JsonElement[]? VariablesOf(JsonElement provider) =>
        provider.ValueKind == JsonValueKind.Object && provider.TryGetProperty("environment", out var variables) &&
        variables.ValueKind == JsonValueKind.Array ? variables.EnumerateArray().ToArray() : null;

    // T3 can supply authentication or routing overrides independently of the selected home.
    internal static bool OverridesAccount(string variable) =>
        variable.ToUpperInvariant() is "ALL_PROXY" or "CLAUDE_CONFIG_DIR" or
            "CLAUDE_SECURESTORAGE_CONFIG_DIR" or "CLAUDE_CODE_OAUTH_TOKEN" or "ANTHROPIC_BASE_URL" or
            "ANTHROPIC_API_KEY" or "ANTHROPIC_AUTH_TOKEN" or "CLAUDE_CODE_USE_BEDROCK" or
            "CLAUDE_CODE_USE_VERTEX" or "CLAUDE_CODE_USE_FOUNDRY";

    private static string? VariableProblem(JsonElement provider, bool disableTelemetry)
    {
        var entries = VariablesOf(provider) ?? [];
        List<string> missing = [], wrong = [];
        foreach (var (key, expected) in ClaudeCliLauncher.Variables(disableTelemetry))
        {
            var found = entries.Where(v => Text(v, "name").Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length == 0)
            {
                // Settings written before 1.0.37 lack these two. Every connection of Claude itself is covered without them.
                if (!ClaudeCliLauncher.WebSocketVariables.Any(v => v.Key == key)) missing.Add(key);
            }
            else if (found.Length > 1 || !Matches(found[0], key, expected)) wrong.Add(key);
        }
        if (missing.Count > 0 && wrong.Count > 0) return $"缺少 {string.Join("、", missing)}，{string.Join("、", wrong)} 的值不对";
        return missing.Count > 0 ? $"缺少 {string.Join("、", missing)}" : wrong.Count > 0 ? $"{string.Join("、", wrong)} 的值不对" : null;
    }

    // A value marked as sensitive is stored elsewhere and reads as empty here, so it cannot be confirmed.
    private static bool Matches(JsonElement entry, string key, string expected)
    {
        if (entry.TryGetProperty("secret", out _) ||
            entry.TryGetProperty("valueRedacted", out var redacted) && redacted.ValueKind == JsonValueKind.True) return false;
        var value = Text(entry, "value").Trim();
        if (key == "NO_PROXY")
            return new HashSet<string>(expected.Split(','), StringComparer.OrdinalIgnoreCase)
                .SetEquals(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return key.StartsWith("DISABLE_", StringComparison.Ordinal) ? value == expected
            : value.TrimEnd('/').Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    /// <summary>Starts T3 Code, or brings the running window to the front: it allows one instance only.</summary>
    public static void Start(string executable)
    {
        // The proxy is not set here. It would also reach the other providers, which the gateway refuses.
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!
        }) ?? throw new InvalidOperationException("未能启动 T3 Code。");
    }
}
