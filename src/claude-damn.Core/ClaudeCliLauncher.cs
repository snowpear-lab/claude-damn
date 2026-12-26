using System.Diagnostics;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Standalone Claude Code (npm or the native installer) behind the independent gateway.</summary>
public static class ClaudeCliLauncher
{
    public static string NotFound => "未找到独立安装的 Claude CLI。" + (UnknownNotice() is { Length: > 0 } notice ? notice
        : "支持官方脚本、npm、pnpm、Yarn、Bun、Volta、nvm、fnm、Scoop 和 WinGet 安装。");

    /// <summary>Names a CLI on the PATH that no protection covers. Empty when there is none.</summary>
    public static string UnknownNotice() => CliLocations.Unknown() is { } program
        ? $"终端运行的 {program} 不在可识别的位置，不受保护。请改用官方脚本或 npm 安装。" : "";

    // Some Python tools (aiohttp) look the proxy up by the scheme of the address. Without these, wss:// goes
    // direct although HTTPS_PROXY is set, and that connection is cut.
    internal static IReadOnlyList<KeyValuePair<string, string>> WebSocketVariables { get; } =
    [
        new("WSS_PROXY", $"http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}"),
        new("WS_PROXY", $"http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}")
    ];

    // Host apps such as T3 Code start claude.exe themselves. They need the same variables
    // in their own Claude settings, because the gateway never changes user or system proxies.
    public static IReadOnlyList<KeyValuePair<string, string>> ProxyVariables { get; } =
    [
        new("HTTPS_PROXY", $"http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}"),
        new("HTTP_PROXY", $"http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}"),
        .. WebSocketVariables,
        new("NO_PROXY", "localhost,127.0.0.1,::1,.local")
    ];

    public static IReadOnlyList<KeyValuePair<string, string>> Variables(bool disableTelemetry) =>
        disableTelemetry ? [.. ProxyVariables, .. ClaudeCodeTelemetry.Names.Select(name => KeyValuePair.Create(name, "1"))] : ProxyVariables;

    public static string VariableText(bool disableTelemetry) =>
        string.Join(Environment.NewLine, Variables(disableTelemetry).Select(v => $"{v.Key}={v.Value}"));

    public static IReadOnlyList<string> InstalledPaths()
    {
        var standalone = IsolationAudit.StandaloneCliPaths(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        var paths = standalone.Concat(CliLocations.Find().Select(item => item.Program));
        if (T3CodeLauncher.HasDedicatedCopy()) paths = paths.Append(T3CodeLauncher.DedicatedExecutable);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Read from the file, because starting the program takes seconds. Null when it carries no version.</summary>
    internal static Version? VersionOf(string program)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(program);
            var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            return version > new Version(0, 0, 0) ? version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static string EnableNotice(bool localApi, bool disableTelemetry = false) =>
        "启用后，独立安装的 Claude CLI 只能通过独立网关联网。未设置代理时，直接运行 claude 会断网，正在运行的会话需要重启。\n\n" +
        "命令行请用 claude-damn.Cli.exe claude 启动。T3 Code 请从 claude-damn 首页启动，会自动写入 Claude 提供方的代理变量。其他工具请在其 Claude 环境变量中填写：\n" +
        VariableText(disableTelemetry) + "\n\nCLI 访问其他本机端口也会被阻断，包括本机 MCP 和 IDE 连接。" +
        (UnknownNotice() is { Length: > 0 } notice ? "\n\n注意：" + notice : "") +
        (localApi ? "\n\n注意：Claude 用户设置中的 ANTHROPIC_BASE_URL 指向本机地址。启用后 CLI 无法连接该地址，请先改回官方地址或移除此项。" : "");

    // A CLI pointed at a relay on this machine never reaches the gateway, and WFP blocks that port.
    public static bool UsesLocalApi()
    {
        try { return UsesLocalApi(File.ReadAllText(Path.Combine(ClaudeCodeTelemetry.SettingsFolder(), "settings.json"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return false; }
    }

    internal static bool UsesLocalApi(string settings)
    {
        using var doc = JsonDocument.Parse(settings);
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object &&
            env.TryGetProperty("ANTHROPIC_BASE_URL", out var url) && url.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    public static ProcessStartInfo CreateStartInfo(string executable, IEnumerable<string> arguments, bool disableTelemetry = false)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove("ALL_PROXY");
        foreach (var (name, value) in Variables(disableTelemetry)) start.Environment[name] = value;
        ClaudeGit.UseGateway(start.Environment);
        return start;
    }

    // The child shares this console. Ctrl+C belongs to Claude, so this process must outlive it.
    internal static async Task<int> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        ConsoleCancelEventHandler keep = (_, args) => args.Cancel = true;
        Console.CancelKeyPress += keep;
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("未能启动 Claude CLI。");
            await process.WaitForExitAsync(token);
            return process.ExitCode;
        }
        finally { Console.CancelKeyPress -= keep; }
    }
}
