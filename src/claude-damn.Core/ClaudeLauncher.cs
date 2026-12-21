using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClaudeDamn.Core;

public static class ClaudeLauncher
{
    public const string DirectConnectionArgument = "--no-proxy-server";
    private const string AppsFolderPrefix = "shell:AppsFolder\\";

    public static void Launch(string target)
    {
        var independent = new ClaudeDamnConfigStore().Load().IndependentGatewayEnabled;
        if (new WindowsProcessInspector().FindClaudeProcessTree().Count > 0)
        {
            throw new InvalidOperationException("请先完全退出已有 Claude，再从 claude-damn 安全启动，使网络设置生效。");
        }

        if (target.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var managerType = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
            var manager = (IApplicationActivationManager)Activator.CreateInstance(managerType)!;
            try
            {
                var args = string.Join(" ", Arguments(independent).Select(arg => arg.Contains(' ') ? $"\"{arg}\"" : arg));
                var result = manager.ActivateApplication(target[AppsFolderPrefix.Length..], args, 0, out _);
                Marshal.ThrowExceptionForHR(result);
            }
            finally
            {
                Marshal.FinalReleaseComObject(manager);
            }
            return;
        }

        using var process = Process.Start(CreateStartInfo(target, independent))
            ?? throw new InvalidOperationException("未能启动 Claude Desktop。");
    }

    private static string[] Arguments(bool independent) => independent
        ? [$"--proxy-server=socks5://127.0.0.1:{ClaudeDamnConfig.IndependentPort}",
            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", "--disable-quic",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp"]
        : [DirectConnectionArgument];

    public static ProcessStartInfo CreateStartInfo(string executablePath, bool independent = false)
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
            if (name.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase) ||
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
