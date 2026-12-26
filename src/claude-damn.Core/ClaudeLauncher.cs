using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClaudeDamn.Core;

public static class ClaudeLauncher
{
    public const string DirectConnectionArgument = "--no-proxy-server";
    private const string AppsFolderPrefix = "shell:AppsFolder\\";

    public static void Launch(string target)
    {
        var config = new ClaudeDamnConfigStore().Load();
        var independent = config.IndependentGatewayEnabled;
        if (new WindowsProcessInspector().FindClaudeProcessTree().Count > 0)
        {
            throw new InvalidOperationException("请先完全退出已有 Claude，再从 claude-damn 安全启动，使网络设置生效。");
        }

        // ActivationManager has no per-process environment argument. Use the registered
        // Desktop executable for independent mode so Git settings stay in this tree.
        if (independent && target.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var install = ClaudeInstallDiscovery.Discover();
            var executable = Path.Combine(install.PackageInstallLocation, "app", "Claude.exe");
            if (!target.StartsWith(AppsFolderPrefix + install.PackageFamilyName + "!", StringComparison.OrdinalIgnoreCase)
                || !install.ExecutablePaths.Contains(executable, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法确认 MSIX 主程序路径，未启动 Claude。");
            target = executable;
        }
        if (target.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var managerType = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
            var manager = (IApplicationActivationManager)Activator.CreateInstance(managerType)!;
            try
            {
                var args = string.Join(" ", Arguments(independent).Select(arg => arg.Contains(' ') ? $"\"{arg}\"" : arg));
                var result = manager.ActivateApplication(target[AppsFolderPrefix.Length..], args, 0, out var pid);
                Marshal.ThrowExceptionForHR(result);
                using var activated = OpenActivatedProcess(pid);
                ConfirmLaunch(activated);
            }
            finally
            {
                Marshal.FinalReleaseComObject(manager);
            }
            return;
        }

        using var process = Process.Start(CreateStartInfo(target, independent, config.BlockDesktopTelemetry))
            ?? throw new InvalidOperationException("未能启动 Claude Desktop。");
        ConfirmLaunch(process);
    }

    private static Process OpenActivatedProcess(uint pid)
    {
        try { return Process.GetProcessById(checked((int)pid)); }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Claude Desktop 在激活后立即退出，请检查客户端版本和启动参数。", ex);
        }
    }

    // Windows reports successful activation even if Claude rejects its command line immediately.
    internal static void ConfirmLaunch(Process process)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (process.WaitForExit(200))
                throw new InvalidOperationException($"Claude Desktop 启动后退出（退出码 {process.ExitCode}），请检查客户端版本和启动参数。");
            process.Refresh();
            if (process.MainWindowHandle != IntPtr.Zero && wait.Elapsed >= TimeSpan.FromSeconds(2)) return;
        }
        throw new InvalidOperationException("Claude Desktop 进程已启动，但 15 秒内未检测到主窗口。请检查任务栏和系统托盘。");
    }

    // Desktop passes HTTP proxies to local Code sessions but explicitly skips SOCKS entries.
    private static string[] Arguments(bool independent) => independent
        ? [$"--proxy-server=http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}",
            "--disable-quic",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp"]
        : [DirectConnectionArgument];

    public static ProcessStartInfo CreateStartInfo(string executablePath, bool independent = false, bool withholdReports = false)
    {
        if (!Path.IsPathFullyQualified(executablePath) ||
            !string.Equals(Path.GetFileName(executablePath), "Claude.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("必须指定 Claude.exe 的绝对路径。", nameof(executablePath));
        }

        var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = false };
        foreach (var argument in Arguments(independent)) startInfo.ArgumentList.Add(argument);
        foreach (var name in startInfo.Environment.Keys.ToArray())
        {
            if (name.Equals("ELECTRON_RUN_AS_NODE", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("WS_PROXY", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("WSS_PROXY", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.Environment.Remove(name);
            }
        }
        if (Environment.GetEnvironmentVariable("CLAUDE_DAMN_MINIMAL_ENV") == "1")
        {
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "SystemRoot", "WINDIR", "COMSPEC", "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE",
                "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432",
                "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH", "SYSTEMDRIVE", "PROCESSOR_ARCHITECTURE"
            };
            foreach (var key in startInfo.Environment.Keys.ToArray())
                if (!allowed.Contains(key)) startInfo.Environment.Remove(key);
        }
        if (independent)
        {
            ClaudeGit.UseGateway(startInfo.Environment);
            startInfo.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1,.local";
            // Desktop itself passes only HTTP_PROXY and HTTPS_PROXY to its sessions.
            foreach (var (name, value) in ClaudeCliLauncher.WebSocketVariables) startInfo.Environment[name] = value;
            ClaudeWindow.UseForLinks(startInfo.Environment);
        }
        // Desktop sends usage events and crash reports to claude.ai, the address of the chat, so no gateway can tell them
        // apart. It keeps them back itself when CI has any value. "false" still means "not CI" to most tools Claude starts.
        if (withholdReports && string.IsNullOrEmpty(startInfo.Environment.TryGetValue("CI", out var ci) ? ci : null))
            startInfo.Environment["CI"] = "false";
        return startInfo;
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);

        [PreserveSig]
        int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);

        [PreserveSig]
        int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            IntPtr itemArray, out uint processId);
    }
}
