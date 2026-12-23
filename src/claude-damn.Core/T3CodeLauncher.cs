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
            .Select(item => new T3Account(item.Name,
                Text(item.Value, "displayName") is { Length: > 0 } name ? name : item.Name)).ToArray();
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
        bool dedicated = false)
    {
        using var doc = JsonDocument.Parse(settings);
        var missing = new List<string>();
        var builtInListed = false;
        var enabledProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("providerInstances", out var instances) && instances.ValueKind == JsonValueKind.Object)
            foreach (var item in instances.EnumerateObject())
            {
                builtInListed |= item.Name == "claudeAgent";
                if (item.Name != "claudeAgent" && Text(item.Value, "driver") != "claudeAgent") continue;
                if (item.Value.ValueKind == JsonValueKind.Object)
                {
                    if (item.Value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
                        continue;
                    if ((!dedicated || enabledProfiles.Add(item.Name) && UsesDedicatedAccount(item)) &&
                        UsesGateway(item.Value, disableTelemetry)) continue;
                }
                missing.Add(Text(item.Value, "displayName") is { Length: > 0 } name ? name : item.Name);
            }
        // T3 Code offers its built-in Claude provider even when the file does not list it.
        if (!builtInListed || dedicated && enabledProfiles.Count == 0 && missing.Count == 0) missing.Insert(0, "Claude");
        return missing;
    }

    private static bool UsesDedicatedAccount(JsonProperty item)
    {
        var provider = item.Value;
        if (Text(provider, "driver") != "claudeAgent" || Text(provider, "usageAccess") != "denied" ||
            !provider.TryGetProperty("config", out var config) ||
            !Text(config, "binaryPath").Equals(DedicatedExecutable, StringComparison.OrdinalIgnoreCase) ||
            item.Name.Length == 0 || !item.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            !Text(config, "homePath").Equals(Path.Combine(ProfileRoot, item.Name), StringComparison.OrdinalIgnoreCase) ||
            !provider.TryGetProperty("environment", out var environment) || environment.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var folder in new[] { ProfileRoot, Path.Combine(ProfileRoot, item.Name) })
            if (Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return false;
        return !environment.EnumerateArray().Any(entry => OverridesAccount(Text(entry, "name").Trim()));
    }

    // T3 can supply authentication or routing overrides independently of the selected home.
    internal static bool OverridesAccount(string variable) =>
        variable.ToUpperInvariant() is "ALL_PROXY" or "CLAUDE_CONFIG_DIR" or
            "CLAUDE_SECURESTORAGE_CONFIG_DIR" or "CLAUDE_CODE_OAUTH_TOKEN" or "ANTHROPIC_BASE_URL" or
            "ANTHROPIC_API_KEY" or "ANTHROPIC_AUTH_TOKEN" or "CLAUDE_CODE_USE_BEDROCK" or
            "CLAUDE_CODE_USE_VERTEX" or "CLAUDE_CODE_USE_FOUNDRY";

    // A value marked as sensitive is stored elsewhere and reads as empty here, so it counts as not set.
    private static bool UsesGateway(JsonElement provider, bool disableTelemetry)
    {
        if (!provider.TryGetProperty("environment", out var variables) || variables.ValueKind != JsonValueKind.Array)
            return false;
        var entries = variables.EnumerateArray().ToArray();
        foreach (var (key, expected) in ClaudeCliLauncher.Variables(disableTelemetry))
        {
            var found = entries.Where(v => Text(v, "name").Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length != 1 || found[0].TryGetProperty("secret", out _) ||
                found[0].TryGetProperty("valueRedacted", out var redacted) && redacted.ValueKind == JsonValueKind.True)
                return false;
            var value = Text(found[0], "value").Trim();
            if (key == "NO_PROXY")
            {
                var exclusions = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (!new HashSet<string>(expected.Split(','), StringComparer.OrdinalIgnoreCase).SetEquals(exclusions)) return false;
            }
            else if (key.StartsWith("DISABLE_", StringComparison.Ordinal))
            {
                if (value != expected) return false;
            }
            else if (!value.TrimEnd('/').Equals(expected, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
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
