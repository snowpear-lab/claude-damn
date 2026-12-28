using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Optional machine-wide image rules. Only the explicitly selected paths join the WFP set.</summary>
public static class GatewayTools
{
    public const string NotBound = "工具严格模式的 WFP 规则未通过核验，请检查路径和管理员助手版本。";
    public const string Warning = "独立网关会限制这些路径的所有实例，包括普通终端和其他用户启动的程序。它们不能直连或访问其他本机端口。只有 Claude 进程树中的工具可以使用网关。";
    public const string Invalid = "请填写本机 Python 或 SSH 可执行文件的完整路径，每行一个，最多 16 个。";

    public static IReadOnlyList<string>? Normalize(IReadOnlyList<string>? paths)
    {
        if (paths is not { Count: > 0 }) return null;
        if (paths.Count > 16) throw new ArgumentException(Invalid);
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || path.Length is < 5 or > 512 ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path[2..].Contains(':') || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                path.Contains('/') || path.Split('\\').Any(s => s.Length == 0 || s.EndsWith(' ') || s.EndsWith('.')) ||
                Path.GetFullPath(path) != path ||
                Path.GetFileName(path).ToLowerInvariant() is not ("python.exe" or "python3.exe" or "pythonw.exe" or "ssh.exe"))
                throw new ArgumentException(Invalid);
            result.Add(path);
        }
        return result.ToArray();
    }

    // Recheck before applying filters. No UNC/device paths, mapped network drives, junctions or symlinks.
    public static bool FilesValid(IReadOnlyList<string>? paths)
    {
        try
        {
            foreach (var path in Normalize(paths) ?? [])
            {
                if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return false;
                // Inspect each directory before following it to a child (a junction can point off-machine).
                var at = path[..3];
                foreach (var part in path[3..].Split('\\'))
                {
                    at = Path.Combine(at, part);
                    if (File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint)) return false;
                }
                if (!File.Exists(path)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    // Identify the exact read-back set without sending local file paths in health and diagnostic reports.
    public static string Binding(IReadOnlyList<string>? paths) => paths is not { Count: > 0 } ? "" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Normalize(paths)!).ToUpperInvariant())));

    public static bool Supported(JsonElement reply) =>
        reply.TryGetProperty("supportsGatewayTools", out var flag) && flag.ValueKind == JsonValueKind.True;

    public static bool Ready(GatewayHealth health, ClaudeDamnConfig config) =>
        health.ToolBinding == Binding(config.GatewayToolPaths);

    public static string[] Parse(string text) => text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries |
        StringSplitOptions.TrimEntries).Select(line => line.Trim('"')).ToArray();

    internal static async Task<int> CommandAsync(string[] args, ClaudeDamnCliContext ctx, ClaudeDamnConfig config,
        string fingerprint, CancellationToken token)
    {
        var status = args is [_] or [_, "status"];
        var off = args is [_, "off"];
        if (!status && !off && args is not [_, "set", _, ..])
            throw new ArgumentException("用法: gateway-tools status | set <完整路径>... [--confirm-shared] | off");
        if (!ctx.ConfigStore.IsCurrent(fingerprint)) throw new InvalidOperationException("配置不可读或已变更，请重试");
        var confirmed = args[^1] == "--confirm-shared";
        var paths = status ? config.GatewayToolPaths : off ? null : Normalize(args[2..(confirmed ? ^1 : ^0)]);
        if (!off && !status && paths == null) throw new ArgumentException(Invalid);
        if (paths != null)
        {
            ctx.Out.WriteLine(Warning);
            foreach (var path in paths) ctx.Out.WriteLine(path);
            if (!FilesValid(paths)) throw new ArgumentException("文件不存在，或路径含有链接、重解析点或网络驱动器。");
            if (!status && !confirmed)
            {
                ctx.Out.WriteLine("仅预览，未保存。确认限制这些共享程序后，在命令末尾加 --confirm-shared。");
                return 0;
            }
        }
        if (!status)
        {
            if (config.IndependentGatewayEnabled && (ctx.ProcessInspector.FindClaudeProcessTree().Count != 0 ||
                ctx.ProcessInspector.FindCliProcessTree().Count != 0))
                throw new InvalidOperationException("请先退出 Claude 和受保护的 CLI，再更改工具严格模式。");
            if (paths != null && config.IndependentGatewayEnabled && !Supported(await ctx.SendHelper("status", token)))
                throw new InvalidOperationException(NotBound);
            if (!ctx.ConfigStore.IsCurrent(fingerprint)) throw new InvalidOperationException("配置不可读或已变更，请重试");
            config = ctx.ConfigStore.Save(config with { GatewayToolPaths = paths }, preserveExistingApiKeyIfEmpty: true);
        }
        if (!config.IndependentGatewayEnabled)
        {
            ctx.Out.WriteLine(paths == null ? "工具严格模式已关闭。" : "已配置。独立网关未启用，尚未核验 WFP。");
            return 0;
        }
        var reply = await ctx.SendHelper("gateway-status", token);
        if (!reply.TryGetProperty("wfpState", out var wfp) || wfp.GetString() != "active" ||
            !reply.TryGetProperty("flow", out var flow) || flow.Deserialize<GatewayFlow>()?.Health is not { } health ||
            !Ready(health, config))
            throw new InvalidOperationException(NotBound + " 配置已保留，请稍后用 gateway-tools status 复查。");
        ctx.Out.WriteLine(paths == null ? "工具严格模式已关闭，WFP 已核验。" : "所列路径的 WFP 规则已核验。其他路径不在此保护范围内。");
        return 0;
    }
}
