using Microsoft.Win32;

namespace ClaudeDamn.Core;

public static class ClaudeGit
{
    // Do not add shared Git executables to WFP's machine-wide application filters.
    // Require a live, same-user parent chain back to a recognized Desktop executable.
    public static bool IsHttpsChild(ProcessInfo process, IReadOnlyList<ProcessInfo> tree,
        IReadOnlyList<string> desktop)
    {
        if (!Path.GetFileName(process.Path).Equals("git-remote-https.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\GitForWindows");
        using (root)
        {
            if (root?.GetValue("InstallPath") is not string path || !Path.IsPathFullyQualified(path) ||
                !process.Path.Equals(Path.Combine(path, @"mingw64\libexec\git-core\git-remote-https.exe"),
                    StringComparison.OrdinalIgnoreCase)) return false;
        }
        return HasDesktopAncestor(process, tree, desktop);
    }

    internal static bool HasDesktopAncestor(ProcessInfo process, IReadOnlyList<ProcessInfo> tree,
        IReadOnlyList<string> desktop)
    {
        var current = process;
        for (int depth = 0; depth < tree.Count; depth++)
        {
            var parent = tree.FirstOrDefault(p => p.ProcessId == current.ParentProcessId);
            if (parent == null || string.IsNullOrEmpty(parent.UserSid) || parent.UserSid != process.UserSid)
                return false;
            if (Path.GetFileName(parent.Path).Equals("Claude.exe", StringComparison.OrdinalIgnoreCase)
                && desktop.Contains(parent.Path, StringComparer.OrdinalIgnoreCase)) return true;
            current = parent;
        }
        return false;
    }

    // Git for Windows uses two ends of a connected socket pair in the very same
    // process. Never suppress a single-ended connection or a second process's socket.
    internal static IReadOnlyList<TransportEndpoint> WithoutSocketPairs(
        IReadOnlyList<TransportEndpoint> tcp, IReadOnlySet<int> gitIds)
    {
        if (gitIds.Count == 0) return tcp;
        var all = tcp.ToHashSet();
        return tcp.Where(t => !(gitIds.Contains(t.ProcessId) && t.Protocol == "TCP" &&
            t.LocalAddress == "127.0.0.1" && t.RemoteAddress == "127.0.0.1" &&
            t.LocalPort != t.RemotePort && t.LocalPort != ClaudeDamnConfig.IndependentPort &&
            t.RemotePort != ClaudeDamnConfig.IndependentPort &&
            all.Contains(t with { LocalPort = t.RemotePort, RemotePort = t.LocalPort }))).ToArray();
    }
}
