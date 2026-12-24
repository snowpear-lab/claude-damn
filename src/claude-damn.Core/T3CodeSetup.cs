using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeDamn.Core;

/// <summary>Prepares the Claude providers of T3 Code. Runs after the user confirmed it. <see cref="T3CodeSignIn"/> handles the account.</summary>
public static class T3CodeSetup
{
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void Configure(bool disableTelemetry, bool dedicated) =>
        Configure(T3CodeLauncher.SettingsPath, disableTelemetry, dedicated);

    // T3 Code watches this file and reads it again before its own writes, so it may be running.
    internal static void Configure(string path, bool disableTelemetry, bool dedicated)
    {
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        string updated;
        try { updated = Apply(original ?? "{}", disableTelemetry, dedicated); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { throw new InvalidOperationException("T3 Code 的设置文件无法解析，未作修改。请先在 T3 Code 中检查设置。", ex); }
        if (T3CodeLauncher.ProvidersWithoutGateway(updated, disableTelemetry, dedicated) is { Count: > 0 } left)
            throw new InvalidOperationException($"无法自动配置 {string.Join("、", left)}，未作修改。请确认 T3 Code 中至少启用了一个 Claude 提供方。");

        var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        var staged = Path.Combine(folder, $"settings.claude-damn-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(staged, updated);
            if (original == null) File.Move(staged, path);
            else
            {
                if (File.ReadAllText(path) != original)
                    throw new InvalidOperationException("T3 Code 刚刚更新了设置，未作修改，请重试。");
                File.Replace(staged, path, Path.Combine(folder, $"settings.claude-damn-backup-{DateTime.Now:yyyyMMdd-HHmmss}.json"));
            }
        }
        finally { File.Delete(staged); }
    }

    private static string Apply(string settings, bool disableTelemetry, bool dedicated)
    {
        var root = (JsonNode.Parse(settings) ?? new JsonObject()).AsObject();
        if (root["providerInstances"] is null) root["providerInstances"] = new JsonObject();
        var instances = root["providerInstances"]!.AsObject();
        // T3 Code offers this provider even when the file does not list it.
        if (!instances.ContainsKey("claudeAgent")) instances["claudeAgent"] = new JsonObject { ["driver"] = "claudeAgent" };
        var variables = ClaudeCliLauncher.Variables(disableTelemetry);
        foreach (var (id, item) in instances)
        {
            if (item is not JsonObject provider || provider["driver"]?.GetValue<string>() != "claudeAgent" ||
                provider["enabled"]?.GetValue<bool>() == false) continue;
            if (dedicated)
            {
                if (provider["config"] is null) provider["config"] = new JsonObject();
                provider["config"]!["binaryPath"] = T3CodeLauncher.DedicatedExecutable;
                provider["config"]!["homePath"] = Path.Combine(T3CodeLauncher.ProfileRoot, id);
                provider["usageAccess"] = "denied";
            }
            var environment = new JsonArray();
            foreach (var entry in provider["environment"]?.AsArray() ?? [])
            {
                var name = entry!["name"]!.GetValue<string>().Trim();
                if (!variables.Any(v => v.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
                    !(dedicated && T3CodeLauncher.OverridesAccount(name))) environment.Add(entry.DeepClone());
            }
            foreach (var (name, value) in variables)
                environment.Add(new JsonObject { ["name"] = name, ["value"] = value, ["sensitive"] = false });
            provider["environment"] = environment;
        }
        return root.ToJsonString(Format).Replace("\r\n", "\n") + "\n";
    }

    /// <summary>Runs the packaged script. It checks the Anthropic signature before it puts the copy in place.</summary>
    public static async Task PrepareCopyAsync()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "prepare-t3-code.ps1");
        if (!File.Exists(script)) throw new InvalidOperationException("安装目录缺少 prepare-t3-code.ps1，请重新安装当前版本。");
        var source = T3Versions.CurrentSource() is { } found ? $" -Source '{found.Replace("'", "''")}'" : "";
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                     "[Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
                     $"try {{ & '{script.Replace("'", "''")}'{source} }} catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 PowerShell。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var error = await process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0 || !T3CodeLauncher.HasDedicatedCopy())
                throw new InvalidOperationException($"未能准备 T3 Code 专用 Claude。{error.Trim()}");
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new InvalidOperationException("准备 T3 Code 专用 Claude 超时，请重试。");
        }
    }
}
