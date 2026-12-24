using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>One thing a Claude provider of T3 Code needs. <c>Problem</c> is null when it is in order.</summary>
public sealed record T3Requirement(string Name, string? Problem);

/// <summary>An enabled Claude provider of T3 Code.</summary>
public sealed record T3Provider(string Id, string Name, IReadOnlyList<T3Requirement> Requirements)
{
    public bool Ready => Requirements.All(item => item.Problem == null);
}

/// <summary>The dedicated program and the Claude Code it is copied from. Null when missing or without a version.</summary>
public sealed record T3Versions(Version? Dedicated, Version? Installed)
{
    public bool CanUpdate => Dedicated != null && Installed > Dedicated;

    public static T3Versions Read() => new(
        T3CodeLauncher.HasDedicatedCopy() ? ClaudeCliLauncher.VersionOf(T3CodeLauncher.DedicatedExecutable) : null,
        CurrentSource() is { } source ? ClaudeCliLauncher.VersionOf(source) : null);

    // The usual places first, in the same order as prepare-t3-code.ps1.
    internal static string? Source(string home, string roaming, IReadOnlyList<CliLocations.Found>? others = null) =>
        IsolationAudit.StandaloneCliPaths(home, roaming)
            .FirstOrDefault(path => Path.GetFileName(Path.GetDirectoryName(path)) is "bin" or "local") ??
        others?.Select(item => item.Program).FirstOrDefault();

    internal static string? CurrentSource() => Source(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), CliLocations.Find());
}

/// <summary>What T3 Code still needs for its Claude providers, item by item. Reads only.</summary>
public static class T3CodeCheck
{
    /// <param name="gatewayIssue">Why the gateway would not serve the CLI now, or null.</param>
    public static async Task<(bool Success, string Text)> RunAsync(ClaudeDamnConfig config, string? gatewayIssue, bool cliBlocked,
        CancellationToken token)
    {
        IReadOnlyList<T3Provider>? providers = null;
        try
        {
            providers = T3CodeLauncher.InspectProviders(await File.ReadAllTextAsync(T3CodeLauncher.SettingsPath, token),
                config.DisableCliTelemetry, config.GatewayT3Only);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        var signedIn = new Dictionary<string, bool?>();
        // Asking starts the dedicated program, and a block ends it at once.
        if (config.GatewayT3Only && !cliBlocked)
            foreach (var account in T3CodeLauncher.DedicatedAccounts())
                signedIn[account.Id] = await T3CodeSignIn.IsSignedInAsync(account, config.DisableCliTelemetry, token);
        return Compose(config, T3CodeLauncher.FindExecutable() != null, T3Versions.Read(), gatewayIssue, providers, signedIn);
    }

    /// <param name="providers">Null when the settings of T3 Code cannot be read.</param>
    /// <param name="signedIn">By provider ID. Null when the CLI gave no clear answer.</param>
    internal static (bool Success, string Text) Compose(ClaudeDamnConfig config, bool installed, T3Versions versions,
        string? gatewayIssue, IReadOnlyList<T3Provider>? providers, IReadOnlyDictionary<string, bool?> signedIn)
    {
        var text = new StringBuilder($"# T3 Code 体检 {DateTime.Now:yyyy-MM-dd HH:mm:ss}").AppendLine();
        var problems = 0;
        void Item(string name, string? problem, string passed = "")
        {
            if (problem != null) problems++;
            var detail = problem ?? passed;
            text.AppendLine($"[{(problem == null ? "通过" : "警告")}] {name}{(detail.Length > 0 ? "：" + detail : "")}");
        }

        Item("T3 Code", installed ? null : "没有找到，请先安装并运行一次", "已安装");
        Item("独立网关", gatewayIssue, "已核验");
        if (config.GatewayT3Only)
        {
            Item("专用程序", versions.Dedicated == null ? "没有找到，从首页启动 T3 Code 时会自动准备" : null, $"{versions.Dedicated}");
            if (versions.CanUpdate)
                text.AppendLine($"[提示] 本机的 Claude Code 是 {versions.Installed}。需要新版本时，先退出 T3 Code，再运行「更新 T3 Code 专用 Claude」");
        }
        else text.AppendLine("[信息] 防护范围：终端和 T3 Code 共用本机安装的 Claude CLI");
        if (providers == null) Item("T3 Code 设置", "无法读取或解析，请在 T3 Code 中检查设置");

        foreach (var provider in providers ?? [])
        {
            text.AppendLine().AppendLine(provider.Name == provider.Id ? provider.Id : $"{provider.Name}（{provider.Id}）");
            foreach (var item in provider.Requirements) Item(item.Name, item.Problem);
            if (!signedIn.TryGetValue(provider.Id, out var answer)) continue;
            if (answer == null) text.AppendLine("[未验证] 登录：Claude 没有返回登录状态");
            else Item("登录", answer == true ? null : "未登录", "已登录");
        }

        text.AppendLine();
        if (problems == 0) return (true, text.Append("没有需要处理的问题。").ToString());
        text.Append($"{problems} 项需要处理。");
        if (providers?.Any(provider => !provider.Ready) == true)
            text.Append("从首页启动 T3 Code，确认后会自动修正提供方设置，原设置会备份。");
        else if (signedIn.Values.Contains(false)) text.Append("从首页启动 T3 Code，会打开 Claude 官方登录。");
        return (false, text.ToString());
    }
}
