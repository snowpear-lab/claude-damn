using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

public static class IsolationAudit
{
    internal static IReadOnlyList<string> NetworkTargets(IReadOnlyList<string> desktop,
        string home, string roaming, string data)
    {
        var paths = new List<string>(desktop);
        paths.AddRange(StandaloneCliPaths(home, roaming));
        paths.AddRange(BundledCodePaths(data));
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The npm shim and its native package can be hard links to one file. Windows reports
    // whichever name started the process, so both must be covered.
    internal static IReadOnlyList<string> StandaloneCliPaths(string home, string roaming)
    {
        var paths = new List<string>();
        void Add(string root, string relative)
        {
            if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return;
            var file = Path.Combine(root, relative);
            if (File.Exists(file)) paths.Add(file);
        }
        Add(home, @".local\bin\claude.exe");
        Add(home, @".claude\local\claude.exe");
        const string npm = @"npm\node_modules\@anthropic-ai\claude-code\";
        Add(roaming, npm + @"bin\claude.exe");
        foreach (var arch in new[] { "x64", "arm64" })
            Add(roaming, npm + $@"node_modules\@anthropic-ai\claude-code-win32-{arch}\claude.exe");
        return paths;
    }

    // Desktop downloads its own CLI under <version>/[<build hash>/]claude.exe.
    // Do not follow links. Standalone installations are listed separately and need an explicit opt-in.
    internal static IReadOnlyList<string> BundledCodePaths(string data)
    {
        if (!Path.IsPathFullyQualified(data) || data.StartsWith(@"\\")) return [];
        var root = new DirectoryInfo(data);
        var bundled = new DirectoryInfo(Path.Combine(data, "claude-code"));
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            !bundled.Exists || bundled.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        var paths = new List<string>();
        try
        {
            foreach (var version in bundled.EnumerateDirectories("*", BundledCodeOptions))
                if (Version.TryParse(version.Name, out _)) paths.AddRange(VersionBinaries(version));
        }
        catch (DirectoryNotFoundException) { /* Removed during an update. */ }
        return paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // An unreadable folder must still throw: omitting it would leave a binary without a WFP block.
    private static readonly EnumerationOptions BundledCodeOptions =
        new() { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };

    internal static IReadOnlyList<string> VersionBinaries(DirectoryInfo version)
    {
        var paths = new List<string>();
        void AddBinary(DirectoryInfo dir)
        {
            var file = new FileInfo(Path.Combine(dir.FullName, "claude.exe"));
            if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)) paths.Add(file.FullName);
        }
        AddBinary(version);
        try
        {
            foreach (var build in version.EnumerateDirectories("*", BundledCodeOptions))
                if (build.Name.Length is >= 8 and <= 64 && build.Name.All(char.IsAsciiHexDigit)) AddBinary(build);
        }
        catch (DirectoryNotFoundException) { /* This version was removed during an update. Keep the others. */ }
        return paths;
    }

    internal static string SettingsSummary(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object)
            return "未发现 env 配置";
        string Read(string key) => env.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
        var target = Uri.TryCreate(Read("ANTHROPIC_BASE_URL"), UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" ? uri.IsLoopback ? "本机回环，需单独核验转发服务出口" : "远程地址" : "未设置或无效";
        var flags = new[] { "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING",
            "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "CLAUDE_CODE_ENABLE_TELEMETRY", "OTEL_EXPORTER_OTLP_ENDPOINT" };
        return $"API 地址类型：{target}\n" + string.Join("\n", flags.Select(k =>
            $"{k}：{Read(k) switch { "" => "未设置", "1" => "1", "0" => "0", _ => "已配置" }}"));
    }

    /// <summary>Whether new Claude Code sessions report usage and errors, by the user settings alone.</summary>
    internal static string TelemetrySwitches(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var env = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("env", out var value) &&
            value.ValueKind == JsonValueKind.Object ? value : default;
        var status = CodePrivacyStatus.From(env);
        var missing = new List<string>();
        if (!status.Telemetry) missing.Add("DISABLE_TELEMETRY");
        if (!status.Errors) missing.Add("DISABLE_ERROR_REPORTING");
        return missing.Count == 0
            ? "[通过] Claude Code 用户配置已关闭用量统计和错误上报。"
            : $"[警告] Claude Code 用户配置未关闭对应上报，请检查 {string.Join("、", missing)}。";
    }

    /// <summary>Events Claude Code could not send. It keeps them on disk, and nothing stays there after a successful upload.</summary>
    internal static string UnsentEvents(string folder)
    {
        var queue = new DirectoryInfo(Path.Combine(folder, "telemetry"));
        var files = queue.Exists ? queue.GetFiles("1p_failed_events.*.json") : [];
        return files.Length == 0 ? "[信息] 没有积压的 Claude Code 使用事件"
            : $"[信息] Claude Code 有 {files.Length} 个文件的使用事件没有发送成功，共 {AccountSlotInfo.FormatBytes(files.Sum(file => file.Length))}，" +
              $"最近一次 {files.Max(file => file.LastWriteTime):yyyy-MM-dd HH:mm}，保存在 {queue.FullName}";
    }

    /// <summary>
    /// Whether Desktop sent usage events to claude.ai since its last start, by its own log. It writes one of the two lines
    /// with the first event, so a session without either has not sent any yet.
    /// </summary>
    internal static (string Start, bool? Sends) DesktopEvents(FileInfo file, bool tailOnly = false)
    {
        // Desktop keeps the log open and moves it aside when it is full.
        using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        if (tailOnly && reader.BaseStream.Length > 1024 * 1024)
        {
            reader.BaseStream.Seek(-1024 * 1024, SeekOrigin.End);
            reader.ReadLine();
        }
        var (start, sends) = ("", (bool?)null);
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains("[info] Starting app", StringComparison.Ordinal)) (start, sends) = (line[..Math.Min(line.Length, 16)], null);
            else if (line.Contains("[EventLogging] Flushing is on", StringComparison.Ordinal)) sends = true;
            else if (line.Contains("[EventLogging] CI run: withholding", StringComparison.Ordinal)) sends = false;
        }
        return (start, sends);
    }

    internal static string DesktopReports(string logs)
    {
        var file = new FileInfo(Path.Combine(logs, "main.log"));
        if (!file.Exists) return "[信息] 没有找到 Claude Desktop 的日志，无法核对它是否上报使用事件";
        var (start, sends) = DesktopEvents(file);
        if (start.Length > 0) start = $"（{start} 启动）";
        return sends switch
        {
            true => $"[警告] Claude Desktop{start}会向 claude.ai 上报使用事件。请在「设置」中开启「拦截遥测和错误上报」，再从 claude-damn 重新启动 Claude",
            false => $"[通过] Claude Desktop{start}没有上报使用事件，日志显示已全部扣留",
            _ => $"[信息] Claude Desktop{start}还没有产生使用事件，请稍后再查"
        };
    }

    internal static string DesktopFields(string json)
    {
        using var doc = JsonDocument.Parse(json);
        string[] known = ["contentCapture", "rawApiBodies", "userPrompts", "assistantResponses",
            "toolDetails", "toolContent", "otlpEndpoint", "telemetry", "crashReporting"];
        var found = new HashSet<string>();
        void Scan(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Scan(item);
            if (node.ValueKind != JsonValueKind.Object) return;
            foreach (var property in node.EnumerateObject())
            {
                if (known.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    found.Add(property.Name + (property.Value.ValueKind switch
                    {
                        JsonValueKind.True => "=true", JsonValueKind.False => "=false", _ => "（值已隐藏）"
                    }));
                Scan(property.Value);
            }
        }
        Scan(doc.RootElement);
        return found.Count == 0 ? "未匹配已知字段，实际状态未知" : string.Join("、", found);
    }

    /// <summary>
    /// Which running programs the WFP rules name. Claude also starts shells, Git and console hosts. The rules never
    /// name those, so they are only counted.
    /// </summary>
    /// <param name="leftOut">CLI programs the user chose not to protect.</param>
    internal static string DescribeProcesses(IReadOnlyList<ProcessInfo> processes, IReadOnlyList<string> covered,
        IReadOnlyList<string> leftOut)
    {
        bool Covered(ProcessInfo p) => covered.Contains(p.Path, StringComparer.OrdinalIgnoreCase);
        var own = processes.Where(p => Covered(p) || Path.GetFileNameWithoutExtension(p.Name).Equals("claude", StringComparison.OrdinalIgnoreCase)).ToArray();
        var outside = own.Where(p => !Covered(p)).ToArray();
        var sb = new StringBuilder($"WFP 规则包含 {covered.Count} 个程序路径（是否生效见「WFP 出站锁」），Claude 进程 {own.Length} 个")
            .AppendLine(outside.Length == 0 ? "，都在规则范围内" : $"，其中 {outside.Length} 个不在规则范围内");
        foreach (var group in outside.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase))
        {
            var program = $"{(group.Key.Length == 0 ? "无法读取路径的 Claude" : group.Key)}（PID {string.Join("、", group.Select(p => p.ProcessId))}）";
            sb.AppendLine(leftOut.Contains(group.Key, StringComparer.OrdinalIgnoreCase)
                ? $"[提示] {program}是终端的 Claude CLI，按当前设置不受网关保护" : $"[警告] {program}不受 WFP 规则限制");
        }
        var others = processes.Except(own).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} {group.Count()} 个").ToArray();
        if (others.Length > 0)
            sb.AppendLine($"[信息] Claude 还启动了 {string.Join("、", others)}。WFP 规则不限制这些程序，它们的连接由「活动连接」检查核对");
        return sb.ToString();
    }

    public static string Report(ClaudeInstallation install, ClaudeDamnConfig config, string? baseline = null)
    {
        var sb = new StringBuilder("隐私审计（仅检查本地状态，不证明实际上传）\n");
        sb.AppendLine(DesktopPrivacyAudit.Scan(install, config, baseline).Text).AppendLine();
        var processes = new WindowsProcessInspector().FindClaudeProcessTree()
            .Concat(WindowsProcessInspector.FindCurrentUserCliProcesses()).DistinctBy(p => p.ProcessId).ToArray();
        // The gateway restricts Desktop and the CLI the user selected. The other modes cover every known installation.
        sb.Append(config.IndependentGatewayEnabled
            ? DescribeProcesses(processes, install.GatewayPaths, ClaudeCliLauncher.InstalledPaths())
            : DescribeProcesses(processes, install.NetworkPaths, []));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cliFolder = ClaudeCodeTelemetry.SettingsFolder();
        if (File.Exists(Path.Combine(home, ".claude.json")) || Directory.Exists(cliFolder))
            sb.AppendLine("[警告] 存在独立 CLI 状态，桌面账号切换不能保证隔离。");
        if (Environment.CurrentDirectory.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("[警告] 巡检工作目录包含用户名，请核对实际 CLI 工作目录。");
        if (Directory.Exists(Path.Combine(install.ActiveDataPath, "Crashpad")))
            sb.AppendLine("发现 Desktop Crashpad 目录，未读取转储正文。");
        try
        {
            sb.AppendLine(DesktopReports(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude", "logs")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sb.AppendLine("[警告] 无法读取 Claude Desktop 的日志");
        }
        foreach (var name in new[] { "config.json", "claude_desktop_config.json" })
        {
            try
            {
                var file = new FileInfo(Path.Combine(install.ActiveDataPath, name));
                var result = !file.Exists ? "未找到" : file.Length > 1048576 ? "超过读取限制"
                    : DesktopFields(File.ReadAllText(file.FullName));
                sb.AppendLine($"Desktop {name}：{result}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                sb.AppendLine($"Desktop {name}：读取或解析失败");
            }
        }
        try
        {
            var file = new FileInfo(Path.Combine(cliFolder, "settings.json"));
            sb.AppendLine("CLI 用户配置（未合并进程、项目或托管设置）");
            if (!file.Exists) sb.AppendLine("未找到配置文件");
            else if (file.Length > 1048576) sb.AppendLine("配置超过读取限制");
            else
            {
                var json = File.ReadAllText(file.FullName);
                sb.AppendLine(SettingsSummary(json)).AppendLine(TelemetrySwitches(json));
            }
            sb.AppendLine(UnsentEvents(cliFolder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            sb.AppendLine("[警告] 无法读取或解析配置");
        }
        return sb.ToString();
    }
}
