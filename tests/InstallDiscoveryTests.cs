using System.Diagnostics;
using System.IO;
using ClaudeDamn.Core;

internal static class InstallDiscoveryTests
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("claude-damn-install-");
        try
        {
            VerifyBundledCode(check, root.CreateSubdirectory("data"));
            VerifyMovedPackage(check, root);
        }
        finally
        {
            // Remove the junctions themselves first. Recursive delete fails on them.
            foreach (var dir in root.GetDirectories("*", new EnumerationOptions
                     { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) dir.Delete();
            root.Delete(true);
        }
    }

    private static void VerifyBundledCode(Action<bool, string> check, DirectoryInfo data)
    {
        string Add(params string[] parts)
        {
            var file = Path.Combine([data.FullName, "claude-code", .. parts, "claude.exe"]);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
            return file;
        }
        var first = Add("2.1.352");
        var cached = ClaudeInstallDiscovery.WithCurrentGatewayPaths(
            new ClaudeInstallation("family", "package", "folder", ["Claude.exe"], data.FullName, data.FullName));
        check(cached.GatewayPaths.SequenceEqual(["Claude.exe", first]), "gateway covers Desktop and bundled Code once");

        var second = Add("2.1.353", "f5626b3f7bde");
        check(ClaudeInstallDiscovery.WithCurrentGatewayPaths(cached).GatewayPaths.SequenceEqual(["Claude.exe", first, second]),
            "a new bundled Code must be found without waiting for the install cache");

        var removed = new FileInfo(first).Directory!;
        removed.Delete(true);
        check(IsolationAudit.VersionBinaries(removed).Count == 0, "a version removed during the scan is skipped");
        check(ClaudeInstallDiscovery.WithCurrentGatewayPaths(cached).GatewayPaths.SequenceEqual(["Claude.exe", second]),
            "a removed version must not hide the remaining one");
    }

    private static void VerifyMovedPackage(Action<bool, string> check, DirectoryInfo root)
    {
        const string name = "Claude_1.2.3.0_x64__pzs8sxrjxfjjc";
        var links = root.CreateSubdirectory("registered");
        string Link(string folder, string target)
        {
            var link = Path.Combine(links.CreateSubdirectory(folder).FullName, name);
            // Junctions need no administrator rights, unlike symbolic links.
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Could not create the test junction");
            return link;
        }
        var actual = root.CreateSubdirectory(@"volume\WindowsApps\" + name).FullName;
        var otherName = root.CreateSubdirectory(@"volume\WindowsApps\Other_1.0.0.0_x64__pzs8sxrjxfjjc").FullName;
        var otherParent = root.CreateSubdirectory(@"volume\Elsewhere\" + name).FullName;
        var moved = Link("moved", actual);
        check(actual.Equals(ClaudeInstallDiscovery.ResolvePackageRoot(moved, name), StringComparison.OrdinalIgnoreCase),
            "a moved MSIX package resolves to its real folder");
        check(ClaudeInstallDiscovery.ResolvePackageRoot(moved, "Claude_9.9.9.0_x64__pzs8sxrjxfjjc") == null,
            "the registered folder must match the package name");
        check(ClaudeInstallDiscovery.ResolvePackageRoot(Link("name", otherName), name) == null,
            "reject a target with another package name");
        check(ClaudeInstallDiscovery.ResolvePackageRoot(Link("parent", otherParent), name) == null,
            "reject a target outside WindowsApps");
        check(ClaudeInstallDiscovery.ResolvePackageRoot(actual, name) == null, "an unmoved package needs no second path");
        check(ClaudeInstallDiscovery.ResolvePackageRoot(Path.Combine(links.FullName, name), name) == null,
            "a missing package is not resolved");
    }
}
