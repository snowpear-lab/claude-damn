using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public static class CliInspector
{
    /// <summary>One way Claude Code is installed for the terminal. <c>Commands</c> is the folder that has to be on the PATH.</summary>
    internal sealed record Install(string Source, string Program, string Commands)
    {
        public bool Owns(string command) => Path.GetDirectoryName(command) is { } folder &&
            (folder.Equals(Commands, StringComparison.OrdinalIgnoreCase) || CliLocations.RealFolder(folder).Equals(Commands, StringComparison.OrdinalIgnoreCase));
    }

    public static string RunReport(ClaudeDamnConfig config)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Claude Code CLI 体检（只读） {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var installs = Installs(home, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), CliLocations.Find());
        var command = FindExecutableOnPath("claude.exe", "claude.cmd", "claude.bat", "claude");
        // Only running a program from an unknown place tells its version.
        var other = command != null && !installs.Any(install => install.Owns(command))
            ? RunCapture(command, ["--version"], 4000) : null;
        sb.Append(DescribeInstalls(command, other, installs.Select(install => (install, ClaudeCliLauncher.VersionOf(install.Program))).ToArray()));

        var claude = ClaudeInstallDiscovery.Discover();
        var bundled = IsolationAudit.BundledCodePaths(claude.ActiveDataPath).Select(ClaudeCliLauncher.VersionOf).Max();
        sb.AppendLine(bundled == null ? "[信息] 桌面版内置：未发现" : $"[通过] 桌面版内置：{bundled}");
        var t3 = T3Versions.Read();
        if (t3.Dedicated != null)
            sb.AppendLine($"[通过] T3 Code 专用程序：{t3.Dedicated}" + (t3.CanUpdate ? $"，可更新到 {t3.Installed}" : ""));

        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configDir)) configDir = Path.Combine(home, ".claude");
        sb.AppendLine(Directory.Exists(configDir)
            ? $"[通过] 配置目录：{configDir}（{AccountSlotInfo.FormatBytes(MeasureDirectoryBytes(configDir))}）"
            : "[信息] 配置目录：未创建（尚未运行过 CLI）");
        sb.AppendLine($"[信息] 桌面版活跃数据目录：{claude.ActiveDataPath}");
        if (!string.IsNullOrWhiteSpace(claude.PackageFamilyName)) sb.AppendLine($"[信息] MSIX 包：{claude.PackageFamilyName}");

        sb.AppendLine().Append(IsolationAudit.Report(claude, config));
        return sb.ToString().TrimEnd();
    }

    internal static IReadOnlyList<Install> Installs(string home, string roaming, IReadOnlyList<CliLocations.Found>? others = null)
    {
        var npm = Path.Combine(roaming, "npm");
        return IsolationAudit.StandaloneCliPaths(home, roaming)
            .Select(path => path.StartsWith(npm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? new Install("npm 全局安装", path, npm) : new Install("官方脚本安装", path, Path.GetDirectoryName(path)!))
            .Concat((others ?? []).Select(item => new Install(item.Source + " 安装", item.Program, item.Commands)))
            // The npm package and its native part are one installation.
            .DistinctBy(install => install.Commands, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <param name="command">What the terminal runs for "claude", or null.</param>
    /// <param name="other">Version of <paramref name="command"/> when it belongs to none of the known installations.</param>
    internal static string DescribeInstalls(string? command, string? other, IReadOnlyList<(Install Install, Version? Version)> installs)
    {
        var sb = new StringBuilder();
        if (command == null)
            sb.AppendLine("[警告] 终端命令：PATH 中没有 claude" + (installs.Count == 0 ? "" : $"。已安装在 {installs[0].Install.Commands}，请把它加入 PATH"));
        else sb.AppendLine($"[通过] 终端命令：{command}" + (other == null ? "" : $"（{(other.Length > 0 ? other : "没有取得版本")}）"));
        foreach (var (install, version) in installs)
            sb.AppendLine($"[通过] {install.Source}：{version?.ToString() ?? "没有取得版本"}");
        if (installs.Count == 0) sb.AppendLine("[信息] 没有找到可识别的 Claude Code 安装");
        if (other != null) sb.AppendLine("[警告] 终端运行的 Claude Code 不在可识别的位置，不受保护。请改用官方脚本或 npm 安装");
        if (installs.Count + (other == null ? 0 : 1) > 1)
            sb.AppendLine("[警告] 本机有多份 Claude Code。" + (command == null ? "" : $"终端运行的是 {command}，") + "更新其他几份不会影响它");
        return sb.ToString();
    }

    private static string? FindExecutableOnPath(params string[] names)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(trimmed))
            {
                continue;
            }

            foreach (var name in names)
            {
                var candidate = Path.Combine(trimmed, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string RunCapture(string filePath, string[] arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return string.Empty;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(true); } catch { }
                return string.Empty;
            }

            var stdout = outputTask.GetAwaiter().GetResult().Trim();
            return stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static long MeasureDirectoryBytes(string path)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }
}

public static class SafeBrowserLauncher
{
    public sealed record LaunchResult(bool Success, string Message);

    /// <param name="flow">State of the independent gateway. Not needed in the other modes.</param>
    public static LaunchResult Launch(string url, ClaudeDamnConfig config, string? detectedLocale, GatewayFlow? flow)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            Regex.IsMatch(url, @"[\x00-\x20""]"))
        {
            return new LaunchResult(false, "只允许有效的 http:// 或 https:// 链接");
        }

        if (Issue(config, flow) is { } issue)
        {
            return new LaunchResult(false, issue);
        }

        var browserPath = InstalledBrowsers().FirstOrDefault();
        if (browserPath is null)
        {
            return new LaunchResult(false, "未找到 Chrome / Edge / Brave / Chromium 可执行文件");
        }

        var profileDir = Path.Combine(Path.GetTempPath(), "cdg-safe-browser-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(profileDir);
            var psi = new ProcessStartInfo
            {
                FileName = browserPath,
                UseShellExecute = false
            };
            foreach (var argument in CommandLine(profileDir, parsed, config, detectedLocale, config.IndependentGatewayEnabled))
                psi.ArgumentList.Add(argument);

            var process = Process.Start(psi);
            if (process is null)
            {
                TryDeleteDirectory(profileDir);
                return new LaunchResult(false, "无法启动隔离浏览器进程");
            }

            // Clean up temporary profile automatically after browser closes
            _ = Task.Run(async () =>
            {
                try
                {
                    await process.WaitForExitAsync();
                    await Task.Delay(500);
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                    TryDeleteDirectory(profileDir);
                }
            });

            return new LaunchResult(
                true,
                $"已在一次性隔离浏览器打开（{Path.GetFileName(browserPath)}，{(config.IndependentGatewayEnabled ? "所有网站都走独立网关，" : "")}" +
                "禁用扩展与非代理 UDP，关闭窗口后自动销毁临时 profile）");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(profileDir);
            return new LaunchResult(false, $"启动隔离浏览器失败：{ex.Message}");
        }
    }

    /// <summary>Why a website could see the real address of this PC now, or null.</summary>
    private static string? Issue(ClaudeDamnConfig config, GatewayFlow? flow)
    {
        // It shares the entrance of Claude's own window, which refuses every site while the gateway is paused.
        if (config.IndependentGatewayEnabled) return ClaudeWindow.Issue(config, flow)?.Replace("专用窗口", "隔离浏览器");
        var (_, clientAlive, _) = WindowsEnvironmentProbe.DetectProxyClient(config.ProxyClientMode);
        var adapter = WindowsEnvironmentProbe.FindBestVpnAdapter(config).Adapter;
        return TunIssue(clientAlive, adapter is null ? null : WindowsEnvironmentProbe.PublicRoute(adapter));
    }

    // Tailscale and similar adapters can be online without carrying the traffic, so the route decides.
    internal static string? TunIssue(bool clientAlive, DestinationRoute? route) =>
        !clientAlive || route is null ? "代理或 TUN 网卡未就绪，已拒绝打开隔离浏览器以防真实 IP 直连"
        : route.Matches ? null : "访问外网的路由没有经过 TUN 网卡，已拒绝打开隔离浏览器以防真实 IP 直连";

    /// <summary>All arguments of a sealed browser. With the gateway every site goes through its entrance.</summary>
    internal static IEnumerable<string> CommandLine(string profile, Uri url, ClaudeDamnConfig config, string? detectedLocale, bool viaGateway)
    {
        foreach (var argument in Arguments(profile, config, detectedLocale)) yield return argument;
        if (viaGateway) yield return $"--proxy-server=http://127.0.0.1:{ClaudeDamnConfig.WindowPort}";
        yield return ClaudeWindow.StartPage(url, viaGateway);
    }

    internal static IEnumerable<string> Arguments(string profile, ClaudeDamnConfig config, string? detectedLocale)
    {
        var locale = !string.IsNullOrWhiteSpace(config.ExpectedLocale) ? config.ExpectedLocale
            : !string.IsNullOrWhiteSpace(detectedLocale) ? detectedLocale : "en-US";
        const string proxiedOnly = "webrtc-ip-handling-policy=disable_non_proxied_udp";
        return
        [
            $"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check", "--disable-sync", "--disable-extensions",
            // Current versions know only the first name. The second is for older ones.
            "--" + proxiedOnly, "--force-" + proxiedOnly, $"--lang={locale.Replace('_', '-')}"
        ];
    }

    internal static IReadOnlyList<string> InstalledBrowsers()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(local, "Chromium", "Application", "chrome.exe")
        };
        return candidates.Where(File.Exists).ToArray();
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var i = 0; i < 4; i++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch
            {
                Thread.Sleep(300);
            }
        }
    }
}

public static class ProxyDiagnosticsRunner
{
    public sealed record TargetProbeResult(
        string Name,
        string Url,
        bool TransportReached,
        int HttpStatus,
        string Access,
        double ElapsedSeconds,
        string Error,
        string Failure = "");

    public sealed record ProxyDiagnosticsReport(
        int SchemaVersion,
        string Mode,
        string State,
        string Scheme,
        int Port,
        string HostScope,
        bool AuthenticationConfigured,
        IReadOnlyList<TargetProbeResult> Checks,
        string Error = "");

    public static async Task<ProxyDiagnosticsReport> RunAsync(
        string proxyUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl) || Regex.IsMatch(proxyUrl, @"[\s\x00-\x1f\x7f]"))
        {
            return ErrorReport("代理地址不能为空且不能包含空白或控制字符");
        }

        if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return ErrorReport("代理地址格式无效，请使用 http://、https://、socks5:// 或 socks5h:// 并显式指定端口");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "socks5" or "socks5h") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.Port < 1 || uri.Port > 65535 ||
            !Regex.IsMatch(proxyUrl.Trim(), @":\d+/?$") ||
            (uri.AbsolutePath is not ("" or "/")) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return ErrorReport("代理地址必须包含支持的协议（http/https/socks5/socks5h）和显式端口，且不能含路径或查询参数");
        }

        var host = uri.Host.Trim('[', ']');
        var isLoopback = (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)) ||
                         host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        var hostScope = isLoopback ? "loopback" : "remote";
        var hasAuth = !string.IsNullOrEmpty(uri.UserInfo);

        // .NET does not know the name socks5h, but its socks5 already leaves resolving the site to the proxy.
        var proxy = new WebProxy(scheme == "socks5h" ? new UriBuilder(uri) { Scheme = "socks5" }.Uri : uri)
        {
            BypassProxyOnLocal = false
        };
        if (hasAuth)
        {
            var userInfo = uri.UserInfo.Split(':', 2);
            proxy.Credentials = new NetworkCredential(
                Uri.UnescapeDataString(userInfo[0]),
                userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty);
        }

        using var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(6)
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };

        var targets = new[]
        {
            ("anthropic_api", "https://api.anthropic.com/v1/models"),
            ("claude_web", "https://claude.ai/")
        };

        var results = new List<TargetProbeResult>();
        foreach (var (name, targetUrl) in targets)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                req.Headers.UserAgent.ParseAdd("claude-damn/2.0");
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                sw.Stop();
                results.Add(new TargetProbeResult(
                    name,
                    targetUrl,
                    TransportReached: true,
                    HttpStatus: (int)resp.StatusCode,
                    Access: AccessOf(resp),
                    ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 3),
                    Error: string.Empty));
            }
            catch (Exception ex)
            {
                sw.Stop();
                var failure = ClaudeHttpsResult.FailureCode(ex);
                // .NET names the refusal of a proxy only in the message.
                if (failure == "proxy" && ex.Message.Contains("407", StringComparison.Ordinal)) failure = "proxy_auth";
                results.Add(new TargetProbeResult(
                    name,
                    targetUrl,
                    TransportReached: false,
                    HttpStatus: 0,
                    Access: "unknown",
                    ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 3),
                    Error: $"{ex.GetType().Name}: {ex.Message}",
                    Failure: failure));
            }
        }

        var reachedAll = results.All(r => r.TransportReached);
        return new ProxyDiagnosticsReport(
            SchemaVersion: 1,
            Mode: "proxy_diagnostics",
            State: reachedAll ? "transport_reached" : "transport_failed",
            Scheme: scheme,
            Port: uri.Port,
            HostScope: hostScope,
            AuthenticationConfigured: hasAuth,
            Checks: results);
    }

    internal static string AccessOf(HttpResponseMessage response) => (int)response.StatusCode switch
    {
        401 => "unauthenticated",
        // Cloudflare asks every client that is not a browser for this. It says nothing about the exit.
        403 when response.Headers.TryGetValues("cf-mitigated", out var action) && action.Contains("challenge") => "browser_check",
        403 or 407 => "access_restricted",
        >= 300 and < 400 when response.Headers.Location?.OriginalString.Contains("unavailable-in-region", StringComparison.OrdinalIgnoreCase) == true
            => "region_unsupported",
        >= 500 => "server_error",
        _ => "http_response"
    };

    /// <summary>The report for people. Scripts read the JSON.</summary>
    public static string Describe(ProxyDiagnosticsReport report)
    {
        var text = new StringBuilder($"# 独立代理传输诊断 {DateTime.Now:yyyy-MM-dd HH:mm:ss}").AppendLine();
        if (report.Checks.Count == 0) return text.Append($"[失败] {report.Error}").ToString();
        text.AppendLine($"代理：{report.Scheme}，{(report.HostScope == "loopback" ? "本机" : "其他设备")}的 {report.Port} 端口" +
            (report.AuthenticationConfigured ? "，带用户名和密码" : "")).AppendLine();
        foreach (var check in report.Checks)
        {
            var (label, meaning) = (check.TransportReached ? check.Access : check.Failure) switch
            {
                "unauthenticated" => ("通过", "没带密钥时就是这个回应，线路是通的"),
                "browser_check" => ("通过", "网站要求浏览器验证，不是浏览器都会遇到，线路是通的"),
                "http_response" when check.HttpStatus == 429 => ("警告", "请求太频繁，请稍后再试"),
                "http_response" => ("通过", "线路是通的"),
                "server_error" => ("警告", "线路是通的，网站暂时出错"),
                "region_unsupported" => ("失败", "网站提示这个出口所在的地区不能使用，请更换节点"),
                "access_restricted" => ("警告", "网站拒绝了这个出口，可能是地区或 IP 受限，请更换节点再试"),
                "connect" => ("失败", "连不上代理。请确认代理程序正在运行，地址和端口正确"),
                "proxy_auth" => ("失败", "代理要求用户名和密码，或者填写的不正确"),
                "proxy" => ("失败", "代理没能连到这个网站，请检查节点和代理协议"),
                "timeout" => ("失败", "超时，代理或节点没有回应"),
                "tls" => ("失败", "TLS 握手失败，连接可能被中途改动"),
                "dns" => ("失败", "域名解析失败"),
                _ => ("失败", "传输中断")
            };
            text.AppendLine($"[{label}] {new Uri(check.Url).Host}：" +
                (check.TransportReached ? $"HTTP {check.HttpStatus}，{check.ElapsedSeconds:0.0} 秒。" : "") + meaning);
        }
        var missed = report.Checks.Count(check => !check.TransportReached);
        return text.AppendLine().Append(missed > 0 ? $"{missed} 个网站没有连上，这个代理现在不能用于 Claude。"
            : report.Checks.Any(check => check.Access is "region_unsupported" or "access_restricted")
                ? "代理是通的，但 Claude 可能不接受这个出口。"
            : "这个代理能连上 Claude。结果只说明线路，不代表账号状态。").ToString();
    }

    public static int GetExitCode(ProxyDiagnosticsReport report) => report.State switch
    {
        "transport_reached" => 0,
        "transport_failed" => 1,
        _ => 2
    };

    public static string? LoadProxyUrlFromConfig(string configPath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(configPath))
        {
            error = "配置文件路径不能为空";
            return null;
        }

        if (!File.Exists(configPath))
        {
            error = $"代理诊断配置文件不存在：{configPath}";
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("proxy_url", out var prop) ||
                prop.ValueKind != JsonValueKind.String)
            {
                error = "配置文件必须为 JSON 对象并包含字符串字段 proxy_url";
                return null;
            }

            var value = prop.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                error = "配置文件中的 proxy_url 不能为空";
                return null;
            }

            return value;
        }
        catch (Exception ex)
        {
            error = $"无法解析代理诊断配置文件：{ex.Message}";
            return null;
        }
    }

    public static Task<ProxyDiagnosticsReport> RunFromSourcesAsync(
        string? explicitProxy,
        string? configPath,
        string? envProxy,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitProxy))
        {
            return RunAsync(explicitProxy, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            var loaded = LoadProxyUrlFromConfig(configPath, out var configError);
            if (loaded is null)
            {
                return Task.FromResult(ErrorReport(configError));
            }

            return RunAsync(loaded, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(envProxy))
        {
            return RunAsync(envProxy, cancellationToken);
        }

        return Task.FromResult(ErrorReport("请通过 --proxy <url>、--config <file.json> 或环境变量 CLAUDE_SWITCHER_PROXY_URL 指定代理地址"));
    }

    public static string FormatReportJson(ProxyDiagnosticsReport report) =>
        JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });

    private static ProxyDiagnosticsReport ErrorReport(string error) =>
        new(1, "proxy_diagnostics", "configuration_error", string.Empty, 0, string.Empty, false, Array.Empty<TargetProbeResult>(), error);
}
