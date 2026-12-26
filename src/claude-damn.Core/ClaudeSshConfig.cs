using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

/// <summary>
/// Keeps the lines of <see cref="ClaudeSsh.Config(string)"/> at the end of the user's ssh configuration, or takes them
/// out again. Everything else in the file stays as it is, byte for byte.
/// </summary>
public sealed class ClaudeSshConfig
{
    private readonly string _program;
    private readonly string[] _files;

    /// <param name="program">The command line program these lines call.</param>
    /// <param name="files">Configuration files of the user. The first one is created if none exists.</param>
    internal ClaudeSshConfig(string program, params string[] files)
    {
        _program = program;
        _files = files;
    }

    /// <summary>The ssh in Windows looks in the user profile, the one in Git where HOME points.</summary>
    public static ClaudeSshConfig ForUser()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var home = Environment.GetEnvironmentVariable("HOME");
        string[] folders = Path.IsPathFullyQualified(home ?? "") ? [profile, Path.GetFullPath(home!)] : [profile];
        return new(ClaudeSsh.Program, [.. folders.Select(folder => Path.Combine(folder.TrimEnd('\\', '/'), ".ssh", "config"))
            .Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    // The comment is optional: the lines may have been pasted by hand.
    private static readonly Regex Block = new(
        """
        ^(?:[ \t]*\#[ ]claude-damn:[^\r\n]*\r?\n)?
        [ \t]*Match[ \t]+exec[ \t]+"[^"\r\n]*claude-damn\.Cli\.exe[ ]ssh-check"[ \t]*\r?\n
        [ \t]*ProxyCommand[ \t]+[^\r\n]*claude-damn\.Cli\.exe[ ]ssh-tunnel[ ]%h[ ]%p[ \t]*(?:\r?\n|\z)
        """, RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    private static readonly Regex OtherProxy = new(@"^[ \t]*ProxyCommand(?:[ \t]*=|[ \t])[ \t]*(?!none\b)\S",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>What is added. Throws when this installation cannot be called from ssh.</summary>
    public string Lines => File.Exists(_program) ? ClaudeSsh.Config(_program)
        : throw new InvalidOperationException("安装目录缺少 claude-damn.Cli.exe，无法设置 ssh。请重新安装 claude-damn。");

    /// <summary>Whether the lines can be offered: ssh has been used here and they are missing.</summary>
    public bool CanOffer()
    {
        if (!File.Exists(_program) || ClaudeSsh.PlainPath(_program) is null) return false;
        var files = Existing();
        return files.Length > 0 && !files.All(HasLines) &&
            files.Any(file => Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(file)!).Any());
    }

    /// <summary>Whether the lines are in every configuration already, for example pasted by hand.</summary>
    public bool IsSet() => Existing() is { Length: > 0 } files && files.All(HasLines);

    /// <summary>Servers that bring their own ProxyCommand. ssh keeps that one, so they do not use the gateway.</summary>
    public int OtherProxies() => Existing().Sum(file => OtherProxy.Count(Block.Replace(Read(file) ?? "", "")));

    public static string OtherProxyNote(int count) =>
        $"有 {count} 处服务器设置自带 ProxyCommand，仍按原来的方式连接，不走独立网关。";

    /// <summary>Adds or removes the lines. Throws, with the file unchanged, when that is not safe.</summary>
    public void Sync(bool on)
    {
        var lines = on ? Lines : null;
        if (on && Existing().Length == 0) Directory.CreateDirectory(Path.GetDirectoryName(_files[0])!);
        foreach (var file in Existing()) Edit(file, lines);
    }

    private string[] Existing() => [.. _files.Where(file => Directory.Exists(Path.GetDirectoryName(file)))];

    private static bool HasLines(string file) => Block.IsMatch(Read(file) ?? "");

    private static string Target(string file) =>
        File.Exists(file) ? File.ResolveLinkTarget(file, true)?.FullName ?? file : file;

    // Latin1 maps every byte to one character and back, so names in any encoding survive.
    private static string? Read(string file) => File.Exists(file) ? Encoding.Latin1.GetString(File.ReadAllBytes(Target(file))) : null;

    internal static string Change(string original, string? lines)
    {
        if (original.Contains('\0'))
            throw new InvalidOperationException("ssh 配置文件是 ssh 无法识别的编码（可能是 UTF-16），未修改。请另存为 UTF-8 后重试。");
        var found = Block.Matches(original);
        if (lines is null && found.Count == 0) return original;
        var end = original.Contains("\r\n") ? "\r\n" : "\n";
        var block = lines?.ReplaceLineEndings(end) + end;
        if (found is [var only])
        {
            var rest = original[(only.Index + only.Length)..];
            // Settings added right below belong to these lines, so they cannot move.
            if (lines != null && Matches(only.Value, lines) && (string.IsNullOrWhiteSpace(rest) || HasOwnSettings(rest))) return original;
        }
        if (found.Any(match => HasOwnSettings(original[(match.Index + match.Length)..])))
            throw new InvalidOperationException("ssh 配置里 claude-damn 的几行后面紧跟着其他设置，自动修改会改变它们的作用范围，未修改。" +
                "请把这些设置移到文件开头，或放到对应的 Host 下面。");
        var kept = Remove(original);
        if (lines is null) return kept;
        if (kept.Length == 0) return block;
        return kept + (kept.EndsWith('\n') ? "" : end) + end + block;
    }

    // The empty line in front is ours too, as long as nothing follows.
    private static string Remove(string text)
    {
        while (Block.Match(text) is { Success: true } match)
        {
            var before = text[..match.Index];
            var after = text[(match.Index + match.Length)..];
            if (string.IsNullOrWhiteSpace(after))
            {
                if (before.EndsWith("\n\r\n", StringComparison.Ordinal)) before = before[..^2];
                else if (before.EndsWith("\n\n", StringComparison.Ordinal)) before = before[..^1];
            }
            text = before + after;
        }
        return text;
    }

    private static bool Matches(string block, string lines)
    {
        static IEnumerable<string> Settings(string text) =>
            text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] != '#');
        return Settings(block).SequenceEqual(Settings(lines), StringComparer.Ordinal);
    }

    private static bool HasOwnSettings(string rest) =>
        rest.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0 && line[0] != '#') is { } next &&
        !Regex.IsMatch(next, @"^(?:Host|Match)(?:\s|=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void Edit(string file, string? lines)
    {
        // The file may be a link into a folder of shared settings. Replacing the link would cut it off.
        var path = Target(file);
        var original = Read(file);
        var updated = Change(original ?? "", lines);
        if (updated == (original ?? "")) return;

        var staged = Path.Combine(Path.GetDirectoryName(path)!, $"config.claude-damn-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(staged, Encoding.Latin1.GetBytes(updated));
            if (original is null) File.Move(staged, path);
            else if (Read(file) != original) throw new InvalidOperationException("ssh 配置文件刚刚被其他程序修改，未写入，请重试。");
            else File.Replace(staged, path, path + ".claude-damn.bak");
        }
        finally { File.Delete(staged); }
    }
}
