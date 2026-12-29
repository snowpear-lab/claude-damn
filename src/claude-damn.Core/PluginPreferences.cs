using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeDamn.Core;

/// <summary>Configured switches only. Never load a plugin, its entry point or its settings into the UI.</summary>
public sealed class PluginPreferences
{
    public sealed record Entry(string Id, bool Desktop, bool Enabled, string Version, bool Locked)
    {
        public string Source => Desktop ? "LiteLoaderCC" : "Claude Code";
        public string Status => Enabled ? "已启用" : "已停用";
        internal string Location { get; init; } = "";
    }

    public sealed record Result(IReadOnlyList<Entry> Entries, string Notice, bool HasReadIssues);
    private readonly string _codeSettings;
    private readonly string _loader;
    private readonly Func<string?> _override;
    private readonly Func<bool> _running;

    public PluginPreferences() : this(ClaudeCodeTelemetry.SettingsFolder(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiteLoaderCC"),
        () => Environment.GetEnvironmentVariable("CLAUDE_PLUGIN_HOME"),
        () => new WindowsProcessInspector().FindClaudeProcessTree().Count > 0) { }

    internal PluginPreferences(string code, string loader, Func<string?> home, Func<bool> running)
    {
        _codeSettings = Path.Combine(code, "settings.json");
        _loader = loader;
        _override = home;
        _running = running;
    }

    private static bool Unreadable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;

    // A path from a loader preference may point outside the default folder. Never follow junctions.
    private static bool LocalExists(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//"))
            throw new InvalidDataException();
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        if (new DriveInfo(current).DriveType == DriveType.Network) throw new InvalidDataException();
        try
        {
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            }
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private const int Limit = 1024 * 1024;
    private static byte[]? Read(string path)
    {
        if (!LocalExists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length > Limit) throw new InvalidDataException();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static JsonObject Parse(byte[]? bytes)
    {
        if (bytes == null) return new();
        var json = bytes.AsSpan();
        if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        return JsonNode.Parse(json) as JsonObject ?? throw new JsonException();
    }

    private string PluginHome()
    {
        if (_override() is { Length: > 0 } home) return home;
        var custom = Parse(Read(Path.Combine(_loader, "settings.json")))["pluginHome"]?.GetValue<string>();
        return string.IsNullOrEmpty(custom) ? Path.Combine(_loader, "plugins") : custom;
    }

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    private static JsonArray Disabled(JsonObject root)
    {
        if (!root.TryGetPropertyValue("disabled", out var value)) return new();
        if (value is not JsonArray list || list.Any(item => item is not JsonValue v || !v.TryGetValue<string>(out _)))
            throw new JsonException();
        return list;
    }

    public Result Check()
    {
        var entries = new List<Entry>();
        var notes = new List<string>();
        try
        {
            var root = Parse(Read(_codeSettings));
            if (root.TryGetPropertyValue("enabledPlugins", out var plugins))
            {
                if (plugins is not JsonObject map) throw new JsonException();
                var skipped = false;
                foreach (var (name, node) in map)
                {
                    if (name.Split('@') is [var id, var market] && Identifier(id) && Identifier(market)
                        && node is JsonValue value && value.TryGetValue<bool>(out var enabled))
                        entries.Add(new(name, false, enabled, "", false) { Location = _codeSettings });
                    else skipped = true;
                }
                if (skipped) notes.Add("已跳过格式不支持的 Claude Code 插件设置。");
            }
        }
        catch (Exception ex) when (Unreadable(ex)) { notes.Add("无法读取 Claude Code 插件设置。"); }

        try
        {
            var home = PluginHome();
            if (LocalExists(home))
            {
                var disabled = Disabled(Parse(Read(Path.Combine(home, "plugin-host.json"))))
                    .Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                var found = new Dictionary<string, Entry>(StringComparer.Ordinal);
                var skipped = false;
                foreach (var dir in Directory.EnumerateDirectories(home))
                {
                    try
                    {
                        var bytes = Read(Path.Combine(dir, "plugin.json"));
                        if (bytes == null) continue;
                        var manifest = Parse(bytes);
                        var id = manifest["id"]?.GetValue<string>() ?? "";
                        if (!Identifier(id)) { skipped = true; continue; }
                        if (found.TryGetValue(id, out var duplicate))
                        {
                            found[id] = duplicate with { Locked = true, Version = "" };
                            skipped = true;
                            continue;
                        }
                        var version = manifest["version"] is JsonValue v && v.TryGetValue<string>(out var s)
                            && s.Length <= 40 && Identifier(s) ? s : "";
                        found.Add(id, new(id, true, !disabled.Contains(id), version, id == "liteloader-home") { Location = dir });
                    }
                    catch (Exception ex) when (Unreadable(ex)) { skipped = true; }
                }
                if (found.ContainsKey("liteloader-home")) found.Remove("login-notice");
                if (skipped) notes.Add("部分插件目录无法读取或标识重复。重复项只读。");
                entries.AddRange(found.Values);
            }
        }
        catch (Exception ex) when (Unreadable(ex)) { notes.Add("无法读取 LiteLoaderCC 插件目录或状态文件。"); }

        // Missing optional plugins and normal usage notes are not startup warnings.
        var hasReadIssues = notes.Count > 0;
        if (entries.Count == 0)
            notes.Add("未找到可显示的插件。这里只列出 Claude Code 用户配置中的插件和已有的 LiteLoaderCC 插件。");
        else
        {
            notes.Add("显示配置状态，未检查实际加载情况。项目或组织设置可能覆盖用户选择。");
            if (entries.Any(e => e.Desktop)) notes.Add("修改 LiteLoaderCC 开关前请完全退出 Claude Desktop。");
        }
        return new(entries.OrderBy(e => e.Desktop).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray(),
            string.Join(Environment.NewLine, notes), hasReadIssues);
    }

    public string Toggle(Entry entry)
    {
        const string changed = "插件列表或设置已变化，请核对后重试。";
        try
        {
            if (entry.Locked || !Check().Entries.Contains(entry)) return changed;
            if (entry.Desktop && _running()) return "请完全退出 Claude Desktop 后再修改插件开关。";
            var path = entry.Desktop ? Path.Combine(Path.GetDirectoryName(entry.Location)!, "plugin-host.json") : _codeSettings;
            var original = Read(path);
            var root = Parse(original);
            if (entry.Desktop)
            {
                var list = Disabled(root);
                var matches = list.Where(item => item!.GetValue<string>() == entry.Id).ToArray();
                if (entry.Enabled != (matches.Length == 0)) return changed;
                if (entry.Enabled) list.Add(entry.Id);
                else foreach (var item in matches) list.Remove(item);
                if (list.Parent == null) root["disabled"] = list;
            }
            else
            {
                if (root["enabledPlugins"] is not JsonObject map || map[entry.Id]?.GetValue<bool>() != entry.Enabled)
                    return changed;
                map[entry.Id] = !entry.Enabled;
            }

            var next = root.ToJsonString(new JsonSerializerOptions(JsonSerializerOptions.Default) { WriteIndented = true });
            if (original != null && Encoding.UTF8.GetString(original).Contains("\r\n"))
                next = next.ReplaceLineEndings("\r\n");
            var encoding = new UTF8Encoding(original != null && original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            if (encoding.GetByteCount(next) + encoding.Preamble.Length > Limit) throw new InvalidDataException();
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, next, encoding);
                if (original == null) File.Move(temp, path);
                else
                {
                    if (Read(path) is not { } latest || !original.AsSpan().SequenceEqual(latest)) return changed;
                    File.Replace(temp, path, null);
                }
            }
            finally { File.Delete(temp); }
            return entry.Desktop ? "插件开关已保存，下次启动 Claude Desktop 时生效。" : "插件开关已保存，请重启 Claude Code 会话。";
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return "无法更新插件开关，请检查配置格式、目录和写入权限。";
        }
    }
}
