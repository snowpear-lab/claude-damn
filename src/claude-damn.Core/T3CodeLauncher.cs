using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudeDamn.Core;

/// <summary>T3 Code, the desktop app that runs the standalone Claude CLI. Its settings are read, never written.</summary>
public static class T3CodeLauncher
{
    public const string NotFound = "未找到 T3 Code，请先安装并运行一次。";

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
    public static IReadOnlyList<string> ProvidersWithoutGateway(bool disableTelemetry = false)
    {
        var home = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        try { return ProvidersWithoutGateway(File.ReadAllText(Path.Combine(home, "userdata", "settings.json")), disableTelemetry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return ["Claude"]; }
    }

    internal static IReadOnlyList<string> ProvidersWithoutGateway(string settings, bool disableTelemetry = false)
    {
        using var doc = JsonDocument.Parse(settings);
        var missing = new List<string>();
        var builtInListed = false;
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("providerInstances", out var instances) && instances.ValueKind == JsonValueKind.Object)
            foreach (var item in instances.EnumerateObject())
            {
                builtInListed |= item.Name == "claudeAgent";
                if (item.Value.ValueKind != JsonValueKind.Object ||
                    item.Name != "claudeAgent" && Text(item.Value, "driver") != "claudeAgent" ||
                    item.Value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False ||
                    UsesGateway(item.Value, disableTelemetry)) continue;
                missing.Add(Text(item.Value, "displayName") is { Length: > 0 } name ? name : item.Name);
            }
        // T3 Code offers its built-in Claude provider even when the file does not list it.
        if (!builtInListed) missing.Insert(0, "Claude");
        return missing;
    }

    // A value marked as sensitive is stored elsewhere and reads as empty here, so it counts as not set.
    private static bool UsesGateway(JsonElement provider, bool disableTelemetry)
    {
        if (!provider.TryGetProperty("environment", out var variables) || variables.ValueKind != JsonValueKind.Array)
            return false;
        var entries = variables.EnumerateArray().ToArray();
        foreach (var (key, expected) in ClaudeCliLauncher.Variables(disableTelemetry))
        {
            var found = entries.Where(v => Text(v, "name").Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length != 1) return false;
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
