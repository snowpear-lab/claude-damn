using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

/// <summary>On-demand snapshot of Claude Code transcripts. No watcher, extra index, or network requests.</summary>
public static class PrivacyTranscriptReader
{
    public static (bool Complete, string Text) Read(int days, CancellationToken token = default)
    {
        if (days is not (1 or 7 or 30)) throw new ArgumentOutOfRangeException(nameof(days));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var audit = Scan(Path.Combine(home, ".claude"), T3CodeLauncher.ProfileRoot, DateTimeOffset.UtcNow, days, token);
        return (!audit.Incomplete, audit.Format(days));
    }

    internal static PrivacyAuditReport Scan(string profile, string profiles, DateTimeOffset now, int days,
        CancellationToken token = default, long budget = 1024L * 1024 * 1024)
    {
        var since = now.AddDays(-days);
        PrivacyAuditReport report = new();
        List<(FileInfo File, bool Dedicated)> files = new();
        // Enumerate only known transcript locations. In particular, never descend into tool-results or linked trees.
        void Visit(string path, Action<DirectoryInfo> action, bool optional = false, bool root = false)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // A redirected profile must not turn a local audit into a network share read.
                if (root && (!Path.IsPathFullyQualified(path) || path[1] != ':' ||
                    new DriveInfo(path[..3]).DriveType != DriveType.Fixed))
                {
                    report.Skipped++;
                    return;
                }
                var directory = new DirectoryInfo(path);
                if (Linked(directory, root))
                {
                    report.Skipped++;
                    return;
                }
                action(directory);
            }
            catch (Exception ex) when (optional && ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { report.Skipped++; }
        }
        void Collect(DirectoryInfo directory, bool dedicated)
        {
            foreach (var file in directory.EnumerateFiles("*.jsonl"))
            {
                token.ThrowIfCancellationRequested();
                if (file.LastWriteTimeUtc < since.UtcDateTime) continue;
                if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) report.Skipped++;
                else files.Add((file, dedicated));
            }
        }
        void Projects(string folder, bool dedicated) => Visit(Path.Combine(folder, "projects"), projects =>
        {
            foreach (var project in projects.EnumerateDirectories())
                Visit(project.FullName, dir =>
                {
                    Collect(dir, dedicated);
                    foreach (var session in dir.EnumerateDirectories())
                        Visit(session.FullName, sub => Visit(Path.Combine(sub.FullName, "subagents"),
                            agents => Collect(agents, dedicated), optional: true));
                });
        }, optional: true);

        Visit(profile, dir => Projects(dir.FullName, false), optional: true, root: true);
        Visit(profiles, root =>
        {
            foreach (var account in root.EnumerateDirectories())
                Visit(account.FullName, dir => Projects(dir.FullName, true));
        }, optional: true, root: true);

        var buffer = new byte[64 * 1024];
        var line = new byte[4 * 1024 * 1024];
        foreach (var (file, dedicated) in files.OrderByDescending(f => f.File.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            if (budget <= 0) { report.Limited = true; break; }
            try
            {
                if (Linked(file.Directory!, true) ||
                    (File.GetAttributes(file.FullName) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                {
                    report.Skipped++;
                    continue;
                }
                using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                var length = input.Length;
                var take = Math.Min(budget, length);
                budget -= take;
                if (take < length)
                {
                    report.Limited = true;
                    input.Position = length - take;
                }
                ReadLines(input, take, buffer, line, dedicated, since, now, report, token);
                report.Files++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { report.Skipped++; }
        }
        return report;
    }

    private static bool Linked(DirectoryInfo directory, bool checkParents) =>
        (checkParents && directory.Parent is { } parent && Linked(parent, true)) ||
        (File.GetAttributes(directory.FullName) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0;

    // Bound memory even for an unterminated line or an embedded screenshot. Keep parsing after the next newline.
    private static void ReadLines(Stream input, long remaining, byte[] buffer, byte[] line, bool dedicated,
        DateTimeOffset since, DateTimeOffset now, PrivacyAuditReport report, CancellationToken token)
    {
        var discard = input.Position != 0;
        var evidence = new PrivacyEvidence(dedicated, since, now, report);
        var used = 0;
        void Finish()
        {
            if (discard || used == 0) return;
            try
            {
                var start = line.AsSpan(0, used).StartsWith("\uFEFF"u8) ? 3 : 0;
                using var doc = JsonDocument.Parse(line.AsMemory(start, used - start));
                evidence.Inspect(doc.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or RegexMatchTimeoutException or InvalidOperationException)
            {
                // Parser/regex exception messages can contain private data.
                report.Invalid++;
            }
        }
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) throw new EndOfStreamException();
            remaining -= count;
            var chunk = buffer.AsSpan(0, count);
            while (!chunk.IsEmpty)
            {
                int end = chunk.IndexOf((byte)'\n');
                var part = end < 0 ? chunk : chunk[..end];
                if (!discard && used + part.Length > line.Length)
                {
                    discard = true;
                    report.Invalid++;
                }
                if (!discard)
                {
                    part.CopyTo(line.AsSpan(used));
                    used += part.Length;
                }
                if (end < 0) break;
                Finish();
                discard = false;
                used = 0;
                chunk = chunk[(end + 1)..];
            }
        }
        Finish();
    }
}
