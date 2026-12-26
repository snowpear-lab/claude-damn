using Microsoft.Win32;

namespace ClaudeDamn.Core;

public static class ClaudeGit
{
    // Process-only Git configuration. It overrides a saved http.proxy without changing it.
    internal static void UseGateway(IDictionary<string, string?> env)
    {
        var count = 0;
        if (env.TryGetValue("GIT_CONFIG_COUNT", out var raw) &&
            (!int.TryParse(raw, out count) || count is < 0 or > 4096))
            throw new InvalidOperationException("无法读取 Git 进程配置数量。");
        env[$"GIT_CONFIG_KEY_{count}"] = "http.proxy";
        env[$"GIT_CONFIG_VALUE_{count}"] = $"http://127.0.0.1:{ClaudeDamnConfig.IndependentPort}";
        env["GIT_CONFIG_COUNT"] = (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // Do not add shared Git executables to WFP's machine-wide application filters.
    // Require a live, same-user parent chain back to a recognized Desktop or opted-in CLI executable.
    public static bool IsHttpsChild(ProcessInfo process, IReadOnlyList<ProcessInfo> tree,
        IReadOnlyList<string> roots)
    {
        if (!Path.GetFileName(process.Path).Equals("git-remote-https.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        return IsInstalled(process.Path, @"mingw64\libexec\git-core\git-remote-https.exe") &&
            HasClaudeAncestor(process, tree, roots);
    }

    private static bool IsInstalled(string path, string file)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\GitForWindows");
        return root?.GetValue("InstallPath") is string folder && Path.IsPathFullyQualified(folder) &&
            path.Equals(Path.Combine(folder, file), StringComparison.OrdinalIgnoreCase);
    }

    // Git Bash programs reach these over loopback. They only hold keys and never go online.
    internal static bool IsKeyAgent(string name, Func<string> path) =>
        name.ToLowerInvariant() is "ssh-agent.exe" or "gpg-agent.exe" && IsInstalled(path(), @"usr\bin\" + name);

    internal static bool HasClaudeAncestor(ProcessInfo process, IReadOnlyList<ProcessInfo> tree,
        IReadOnlyList<string> roots)
    {
        var current = process;
        for (int depth = 0; depth < tree.Count; depth++)
        {
            var parent = tree.FirstOrDefault(p => p.ProcessId == current.ParentProcessId);
            if (parent == null || string.IsNullOrEmpty(parent.UserSid) || parent.UserSid != process.UserSid)
                return false;
            if (Path.GetFileName(parent.Path).Equals("Claude.exe", StringComparison.OrdinalIgnoreCase)
                && roots.Contains(parent.Path, StringComparer.OrdinalIgnoreCase)) return true;
            current = parent;
        }
        return false;
    }
}
