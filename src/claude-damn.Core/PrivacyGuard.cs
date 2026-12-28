using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeDamn.Core;

/// <summary>The hooks themselves are the configuration. No extra enabled flag can go stale.</summary>
public static class PrivacyGuard
{
    public const string Help = "privacy-guard status | monitor | ask | block | off";
    public const string Restart = "请重新启动 Claude Code 会话并在 /hooks 中核对。配置状态不能证明客户端已加载。";
    private const string Invalid = "配置未通过核验。请检查 Claude Code 设置、目录权限和安装目录中的 CLI。";
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };
    private sealed record Change(string Path, string? Before, string After);

    public static (bool Ok, string Text) Configure(string mode) =>
        Configure(mode, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"),
            T3CodeLauncher.ProfileRoot, ClaudeSsh.Program);

    internal static (bool Ok, string Text) Configure(string mode, string home, string profiles, string cli)
    {
        bool enable = PrivacyHook.Modes.Contains(mode);
        if (!enable && mode is not ("off" or "status")) return (false, Help);
        var written = new Stack<Change>();
        try
        {
            if (enable && (!File.Exists(cli) || cli.Contains('$'))) return (false, Invalid);
            var changes = new List<Change>();
            var lines = new List<string>();
            bool ok = true;
            void Inspect(string folder, string label)
            {
                if (!Exists(folder)) return;
                string path = Path.Combine(folder, "settings.json");
                string? before = Exists(path) ? File.ReadAllText(path) : null;
                var root = before == null ? new JsonObject() : JsonNode.Parse(before)!.AsObject();
                var disabled = root["disableAllHooks"]?.GetValue<bool>() == true ||
                    root["allowManagedHooksOnly"]?.GetValue<bool>() == true;
                var hooks = root["hooks"]?.AsObject() ?? new JsonObject();
                var installed = Installed(hooks, cli);
                if (mode == "status")
                {
                    bool valid = installed == "off" || installed != null && !disabled && File.Exists(cli);
                    ok &= valid;
                    lines.Add($"{label} · {(valid ? Name(installed!) : "待核验")}");
                    return;
                }
                if (enable && disabled) throw new InvalidOperationException();
                if (installed != mode)
                {
                    Set(hooks, cli, mode);
                    if (hooks.Count == 0) root.Remove("hooks");
                    else if (hooks.Parent == null) root["hooks"] = hooks;
                    if (Installed(hooks, cli) != mode) throw new InvalidOperationException();
                    changes.Add(new(path, before, root.ToJsonString(Format) + Environment.NewLine));
                }
                lines.Add($"{label} · {Name(mode)}");
            }

            Inspect(home, "默认目录");
            if (Exists(profiles))
            {
                int index = 0;
                foreach (var folder in Directory.EnumerateDirectories(profiles).Order(StringComparer.OrdinalIgnoreCase))
                    Inspect(folder, $"T3 #{++index}");
            }
            if (lines.Count == 0) return (mode == "off", "未找到默认或 T3 专用的 Claude Code 配置目录。");
            foreach (var change in changes)
            {
                Replace(change.Path, change.Before, change.After);
                written.Push(change);
                if (File.ReadAllText(change.Path) != change.After) throw new IOException();
            }
            lines.Add(Restart);
            return (ok, string.Join(Environment.NewLine, lines));
        }
        catch (Exception)
        {
            bool conflict = false;
            foreach (var change in written)
            {
                try { Replace(change.Path, change.After, change.Before); }
                catch (Exception) { conflict = true; }
            }
            return (false, conflict ? "部分配置可能已更改。请逐个核对 Claude Code 的 hooks 设置。" : Invalid);
        }
    }

    private static string Name(string mode) => mode switch
    {
        "monitor" => "仅提醒", "ask" => "逐次确认", "block" => "直接拦截", _ => "已关闭"
    };

    private static JsonObject Action(string cli, string stage, string mode) => new()
    {
        ["type"] = "command", ["command"] = cli, ["args"] = new JsonArray(PrivacyHook.Command, mode, stage),
        ["timeout"] = 8, ["onFailure"] = stage == "PreToolUse" && mode != "monitor" ? "block" : "continue"
    };

    private static bool Ours(JsonNode? action) =>
        action?["args"] is JsonArray { Count: > 0 } args && args[0]?.ToString() == PrivacyHook.Command &&
        Path.GetFileName(action["command"]?.ToString())?.Equals("claude-damn.Cli.exe", StringComparison.OrdinalIgnoreCase) == true;

    private static void Set(JsonObject hooks, string cli, string mode)
    {
        foreach (var stage in PrivacyHook.Events)
        {
            var groups = hooks[stage]?.AsArray() ?? new JsonArray();
            foreach (var group in groups.ToArray())
            {
                if (group?["hooks"] is not JsonArray commands) throw new InvalidOperationException();
                foreach (var action in commands.Where(Ours).ToArray())
                {
                    if (!PrivacyHook.Modes.Any(m => JsonNode.DeepEquals(action, Action(cli, stage, m))))
                        throw new InvalidOperationException();
                    commands.Remove(action);
                    if (commands.Count == 0) groups.Remove(group);
                }
            }
            if (mode != "off") groups.Add(new JsonObject { ["hooks"] = new JsonArray(Action(cli, stage, mode)) });
            if (groups.Count == 0) hooks.Remove(stage);
            else if (groups.Parent == null) hooks[stage] = groups;
        }
    }

    private static string? Installed(JsonObject hooks, string cli)
    {
        var found = new List<string>();
        foreach (var stage in PrivacyHook.Events)
        {
            if (!hooks.ContainsKey(stage)) continue;
            if (hooks[stage] is not JsonArray groups) throw new InvalidOperationException();
            int count = 0;
            foreach (var group in groups)
            {
                if (group?["hooks"] is not JsonArray commands) throw new InvalidOperationException();
                foreach (var action in commands.Where(Ours))
                {
                    if (++count > 1 || group.AsObject().Count != 1) return null;
                    var mode = PrivacyHook.Modes.FirstOrDefault(m => JsonNode.DeepEquals(action, Action(cli, stage, m)));
                    if (mode == null) return null;
                    found.Add(mode);
                }
            }
        }
        if (found.Count == 0) return "off";
        return found.Count == PrivacyHook.Events.Length && found.Distinct().Count() == 1 ? found[0] : null;
    }

    // Check parents first. Never replace settings through a junction or use a redirected network home.
    private static bool Exists(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path[1] != ':' || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new IOException();
        try
        {
            if (Path.GetDirectoryName(path) is { } parent && !Exists(parent)) return false;
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException();
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void Replace(string path, string? before, string? after)
    {
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (after != null) File.WriteAllText(staged, after);
            if ((Exists(path) ? File.ReadAllText(path) : null) != before) throw new IOException();
            if (after == null) File.Delete(path);
            else if (before == null) File.Move(staged, path);
            else File.Replace(staged, path, null);
        }
        finally { File.Delete(staged); }
    }
}
