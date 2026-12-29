using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeDamn.Core;

/// <summary>
/// Turns off usage statistics and error reports in the user settings of Claude Code. Every new session reads them,
/// also the ones Claude Desktop starts itself. Only variables added here are removed again.
/// </summary>
public static class ClaudeCodeTelemetry
{
    // Claude Code treats any value that is not empty as on, also "0".
    internal static readonly string[] Names = ["DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING"];
    public const string RecordName = "claude-code-telemetry.json";

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>The settings folder of Claude Code for this user.</summary>
    public static string SettingsFolder()
    {
        var folder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return string.IsNullOrWhiteSpace(folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude") : folder;
    }

    public static void Sync(bool disable) => Sync(disable, Path.GetFullPath(Path.Combine(SettingsFolder(), "settings.json")),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallationIdentity.Id, RecordName));

    internal static void Sync(bool disable, string settings, string record)
    {
        if (disable) Add(settings, record);
        else Withdraw(record);
    }

    private static void Add(string settings, string record)
    {
        // Without the folder Claude Code has never run here. The next start of claude-damn looks again.
        if (!Directory.Exists(Path.GetDirectoryName(settings))) return;
        var added = ReadRecord(record);
        Edit(settings, env =>
        {
            var missing = Names.Where(name => env[name] is null || env[name]!.ToJsonString() == "\"\"").ToArray();
            if (missing.Length == 0) return false;
            foreach (var name in missing) env[name] = "1";
            // Recorded first: a variable that is recorded but missing does no harm, the reverse could never be undone.
            added[settings] = added.GetValueOrDefault(settings, []).Union(missing).ToArray();
            SaveRecord(record, added);
            return true;
        });
    }

    /// <summary>Removes what the record lists, then the record. The uninstaller calls this too.</summary>
    public static void Withdraw(string record) => Withdraw(record, Names);

    internal static void Withdraw(string record, string[] allowed)
    {
        if (!File.Exists(record)) return;
        foreach (var (settings, names) in ReadRecord(record))
        {
            if (!Path.GetFileName(settings).Equals("settings.json", StringComparison.OrdinalIgnoreCase) || !File.Exists(settings)) continue;
            Edit(settings, env =>
            {
                var ours = allowed.Intersect(names).Where(name => env[name]?.ToJsonString() == "\"1\"").ToArray();
                foreach (var name in ours) env.Remove(name);
                return ours.Length > 0;
            });
        }
        File.Delete(record);
    }

    internal static Dictionary<string, string[]> ReadRecord(string record)
    {
        try
        {
            if (!File.Exists(record)) return new(StringComparer.OrdinalIgnoreCase);
            var added = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(record));
            if (added == null || added.Values.Any(names => names == null)) throw new JsonException();
            return new(added, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidOperationException("无法读取 Claude Code 隐私设置的撤回记录。", ex);
        }
    }

    internal static void SaveRecord(string record, Dictionary<string, string[]> values)
    {
        if (values.Count == 0) { File.Delete(record); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(record)!);
        var temp = record + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(values));
            File.Move(temp, record, true);
        }
        finally { File.Delete(temp); }
    }

    // Claude Code writes this file as well, so it is replaced only if it still holds what was read.
    internal static void Edit(string settings, Func<JsonObject, bool> change)
    {
        // The file may be a link into a folder of shared settings. Replacing the link would cut it off.
        var path = File.Exists(settings) ? File.ResolveLinkTarget(settings, true)?.FullName ?? settings : settings;
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        string updated;
        try
        {
            var root = (JsonNode.Parse(string.IsNullOrWhiteSpace(original) ? "{}" : original) ?? new JsonObject()).AsObject();
            var env = root["env"]?.AsObject() ?? new JsonObject();
            if (!change(env)) return;
            if (env.Count == 0) root.Remove("env");
            else if (env.Parent is null) root["env"] = env;
            updated = root.ToJsonString(Format).Replace("\r\n", "\n");
            if (original?.EndsWith('\n') != false) updated += "\n";
            if (original?.Contains("\r\n") == true) updated = updated.Replace("\n", "\r\n");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { throw new InvalidOperationException($"Claude Code 的设置文件无法解析，未修改其中的遥测开关。请检查 {settings}", ex); }

        var staged = Path.Combine(Path.GetDirectoryName(path)!, $"settings.claude-damn-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(staged, updated);
            if (original is null) File.Move(staged, path);
            else if (File.ReadAllText(path) != original)
                throw new InvalidOperationException("Claude Code 刚刚更新了设置，未修改其中的遥测开关，请重试。");
            else File.Replace(staged, path, null);
        }
        finally { File.Delete(staged); }
    }
}
