namespace ClaudeDamn.Core;

/// <summary>Claude CLI installed by a version manager or a package manager.</summary>
/// <remarks>A running program reports its real path, so links to a folder are resolved or skipped.</remarks>
internal static class CliLocations
{
    /// <param name="Commands">The folder that puts <c>claude</c> on the PATH.</param>
    internal sealed record Found(string Source, string Program, string Commands);

    private static readonly EnumerationOptions RealFolders =
        new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private static readonly object Gate = new();
    private static (long Until, IReadOnlyList<Found> Found)? _last;

    // Every connection of the CLI asks. Reading about 20 folders each time would slow it down.
    public static IReadOnlyList<Found> Find()
    {
        lock (Gate)
        {
            if (_last is { } last && Environment.TickCount64 < last.Until) return last.Found;
            var found = Read();
            _last = (Environment.TickCount64 + 10_000, found);
            return found;
        }
    }

    private static IReadOnlyList<Found> Read() => Find(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Saved);

    // The saved values, not those of this process: the helper and the app must find the same programs.
    private static string? Saved(string name) => name == "Path"
        ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) + ";" +
            Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine)
        : Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) ??
            Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);

    internal static IReadOnlyList<Found> Find(string home, string roaming, string local, Func<string, string?> variable)
    {
        var found = new List<Found>();
        void Add(string source, string program, string commands)
        {
            if (IsLocal(program) && File.Exists(program)) found.Add(new(source, program, commands));
        }
        // The npm package holds the program itself or a second package next to it or below it.
        void Packages(string source, string folder, string? commands = null)
        {
            var scope = Path.Combine(folder, "node_modules", "@anthropic-ai");
            Add(source, Path.Combine(scope, @"claude-code\bin\claude.exe"), commands ?? folder);
            foreach (var arch in new[] { "x64", "arm64" })
            {
                Add(source, Path.Combine(scope, $@"claude-code\node_modules\@anthropic-ai\claude-code-win32-{arch}\claude.exe"), commands ?? folder);
                Add(source, Path.Combine(scope, $@"claude-code-win32-{arch}\claude.exe"), commands ?? folder);
            }
        }

        foreach (var root in Roots(variable("NVM_HOME"), Path.Combine(roaming, "nvm"), Path.Combine(local, "nvm")))
            foreach (var version in Folders(root, "v*")) Packages("nvm", version);
        foreach (var root in Roots(variable("FNM_DIR"), Path.Combine(roaming, "fnm"), Path.Combine(local, "fnm")))
            foreach (var version in Folders(Path.Combine(root, "node-versions"), "v*")) Packages("fnm", Path.Combine(version, "installation"));
        foreach (var root in Roots(variable("VOLTA_HOME"), Path.Combine(local, "Volta")))
            Packages("Volta", Path.Combine(root, @"tools\image\packages\@anthropic-ai\claude-code"), Path.Combine(root, "bin"));
        foreach (var root in Roots(variable("PNPM_HOME"), Path.Combine(local, "pnpm")))
            foreach (var global in Folders(Path.Combine(root, "global"), "*"))
                foreach (var project in Folders(global, "*").Prepend(global))
                    foreach (var package in Folders(Path.Combine(project, "node_modules", ".pnpm"), "@anthropic-ai+claude-code*")
                                 .Concat(Folders(Path.Combine(project, ".pnpm"), "@anthropic-ai+claude-code*")))
                        Packages("pnpm", package, root);
        foreach (var root in Roots(variable("BUN_INSTALL"), Path.Combine(home, ".bun")))
            Packages("Bun", Path.Combine(root, @"install\global"), Path.Combine(root, "bin"));
        Packages("Yarn", Path.Combine(local, @"Yarn\Data\global"), Path.Combine(local, @"Yarn\bin"));
        foreach (var root in Roots(variable("SCOOP"), Path.Combine(home, "scoop")))
        {
            foreach (var version in Folders(Path.Combine(root, @"apps\claude-code"), "*"))
                Add("Scoop", Path.Combine(version, "claude.exe"), Path.Combine(root, "shims"));
            foreach (var node in Folders(Path.Combine(root, "persist"), "nodejs*")) Packages("Scoop", Path.Combine(node, "bin"));
        }
        foreach (var package in Folders(Path.Combine(local, @"Microsoft\WinGet\Packages"), "Anthropic.ClaudeCode_*"))
            Add("WinGet", Path.Combine(package, "claude.exe"), Path.Combine(local, @"Microsoft\WinGet\Links"));

        // Any other npm prefix has its claude.cmd on the PATH.
        var npm = Path.Combine(roaming, "npm");
        foreach (var folder in Commands(variable, "claude.cmd").Select(RealFolder))
            if (!folder.Equals(npm, StringComparison.OrdinalIgnoreCase)) Packages("npm 自定义目录", folder);
        return found.DistinctBy(item => item.Program, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>What a terminal starts for "claude" when it is none of the known programs, or null.</summary>
    public static string? Unknown()
    {
        var known = CliInspector.Installs(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Find()).Select(install => install.Commands).ToArray();
        return Unknown(Saved, known);
    }

    internal static string? Unknown(Func<string, string?> variable, IReadOnlyList<string> known)
    {
        var folder = Commands(variable, "claude.exe", "claude.cmd").FirstOrDefault();
        if (folder == null || known.Contains(folder, StringComparer.OrdinalIgnoreCase) ||
            known.Contains(RealFolder(folder), StringComparer.OrdinalIgnoreCase)) return null;
        var program = Path.Combine(folder, "claude.exe");
        return File.Exists(program) ? program : Path.Combine(folder, "claude.cmd");
    }

    // The Store puts an alias for Claude Desktop into WindowsApps. It is not the CLI.
    private static IEnumerable<string> Commands(Func<string, string?> variable, params string[] names) =>
        (variable("Path") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => folder.Trim().Trim('"').TrimEnd('\\'))
            .Where(folder => IsLocal(folder) && !folder.EndsWith(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(folder => names.Any(name => File.Exists(Path.Combine(folder, name))));

    /// <summary>nvm and others switch versions by pointing one folder at another.</summary>
    internal static string RealFolder(string folder)
    {
        try { return Directory.ResolveLinkTarget(folder, true)?.FullName.TrimEnd('\\') ?? folder; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return folder; }
    }

    private static IEnumerable<string> Roots(string? chosen, params string[] usual) =>
        usual.Prepend(chosen ?? "").Where(IsLocal).Select(root => RealFolder(root.TrimEnd('\\'))).Distinct(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Folders(string root, string pattern)
    {
        try { return Directory.Exists(root) ? Directory.GetDirectories(root, pattern, RealFolders).Order(StringComparer.OrdinalIgnoreCase) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsLocal(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal);
}
