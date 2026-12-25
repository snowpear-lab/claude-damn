using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed record AccountOperationResult(bool Success, string Message);

/// <summary>
/// Keeps up to four (A-D) separate data folders for Claude Desktop and swaps them. The data in use is only ever
/// renamed. A journal written before the first move lets the next run finish or undo a switch that was cut short.
/// Supports keep-in-workspace.txt shared relative paths.
/// </summary>
public sealed class AccountSlotManager
{
    public static readonly IReadOnlyList<string> Slots = new[] { "A", "B", "C", "D" };
    public const int MaxNameLength = 20;

    private const string AccountOpMutexName = @"Local\claude-damn.AccountOp";

    private readonly string _baseDir;
    private readonly string? _claudeDataDirOverride;
    private readonly Func<bool>? _stopClaudeOverride;
    private readonly Func<bool>? _startClaudeOverride;
    private readonly Func<bool>? _stopCliOverride;
    private readonly Func<bool>? _claudeOpenOverride;

    public AccountSlotManager(
        string? baseDir = null,
        string? claudeDataDir = null,
        Func<bool>? stopClaudeOverride = null,
        Func<bool>? startClaudeOverride = null,
        Func<bool>? stopCliOverride = null,
        Func<bool>? claudeOpenOverride = null)
    {
        _baseDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id);
        _claudeDataDirOverride = claudeDataDir;
        _stopClaudeOverride = stopClaudeOverride;
        _startClaudeOverride = startClaudeOverride;
        _stopCliOverride = stopCliOverride;
        _claudeOpenOverride = claudeOpenOverride;
    }

    private string ClaudeDataDir => _claudeDataDirOverride ?? ClaudeInstallDiscovery.Discover(forceRefresh: true).ActiveDataPath;

    public string AccountsRoot => Path.Combine(_baseDir, "accounts");
    public string KeepFilePath => Path.Combine(_baseDir, "keep-in-workspace.txt");
    private string CurrentSlotPath => Path.Combine(_baseDir, "current-account.txt");
    // What the user calls the slots. Shown on this PC only: neither logs nor snapshots contain it.
    private string NamesPath => Path.Combine(_baseDir, "slot-names.json");
    private string StagingRoot => Path.Combine(_baseDir, "staging");
    private string JournalPath => Path.Combine(StagingRoot, "switch.json");
    // Older versions write it too: that folder is archived and only has to be deleted.
    private string CleanupPath => Path.Combine(StagingRoot, "cleanup.json");
    // Unencrypted account data while a snapshot is made or read. What a cut-short run leaves here is removed by the next one.
    private string SnapshotWorkPath => Path.Combine(StagingRoot, "snapshot");
    private string ArchivePath(string slot) => Path.Combine(AccountsRoot, slot);

    // A folder can only be renamed within its drive. Both paths stay on the one that holds Claude's data.
    private string StagePath(string data) => SharesDrive(data) ? Path.Combine(StagingRoot, "Claude.new") : data + ".new";
    private string OldPath(string data) => SharesDrive(data) ? Path.Combine(StagingRoot, "Claude.old") : data + ".old";
    private bool SharesDrive(string data) => string.Equals(Path.GetPathRoot(Path.GetFullPath(_baseDir)),
        Path.GetPathRoot(Path.GetFullPath(data)), StringComparison.OrdinalIgnoreCase);

    /// <summary>What a switch does, recorded before its first move and removed after the last one.</summary>
    /// <param name="Data">Claude's data folder. While it is moved away, looking for it can lead somewhere else.</param>
    /// <param name="From">The archive that gets the old data. Empty when there was none.</param>
    private sealed record Journal(string Data, string From, string Target);

    /// <param name="Note">What was put right or is in the way, for the user. Empty when nothing was left over.</param>
    /// <param name="Pending">Claude has to be closed before the rest can be put right.</param>
    private sealed record Recovery(bool Success, string Note, bool Pending = false);

    private bool SwitchUnfinished => File.Exists(JournalPath) ||
        Directory.Exists(Path.Combine(StagingRoot, "Claude.old")) || Directory.Exists(Path.Combine(StagingRoot, "Claude.new"));

    public static bool IsValidSlot(string? slot) =>
        !string.IsNullOrWhiteSpace(slot) && Regex.IsMatch(slot.Trim(), "^[A-D]$");

    public string GetCurrentSlot()
    {
        try
        {
            return ReadCurrentSlot();
        }
        catch
        {
            return string.Empty;
        }
    }

    // Empty before the first switch. A record that exists but cannot be read is something else and must not pass for that.
    private string ReadCurrentSlot(bool requireValidRecord = false)
    {
        try
        {
            var value = File.ReadAllText(CurrentSlotPath, Encoding.ASCII).Trim();
            if (IsValidSlot(value)) return value;
            if (requireValidRecord) throw new IOException("当前槽位记录损坏，请先确认正在使用的账号");
            return string.Empty;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
    }

    /// <summary>The slot in use with its name, or empty. Measures no archive.</summary>
    public string GetCurrentLabel()
    {
        var current = GetCurrentSlot();
        return current.Length == 0 ? current : AccountSlotInfo.LabelOf(current, TryReadNames().GetValueOrDefault(current, string.Empty));
    }

    /// <summary>Names a slot and returns the name as it was saved. An empty one removes it.</summary>
    public string RenameSlot(string slot, string? name)
    {
        slot = slot.Trim().ToUpperInvariant();
        if (!IsValidSlot(slot)) throw new ArgumentException("账号槽位必须是 A、B、C 或 D", nameof(slot));
        var text = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length > MaxNameLength) throw new ArgumentException($"名称最多 {MaxNameLength} 个字符");
        var result = RunSerialized(() =>
        {
            SaveName(slot, text);
            return new AccountOperationResult(true, string.Empty);
        });
        if (!result.Success) throw new IOException(result.Message);
        return text;
    }

    private void SaveName(string slot, string text)
    {
        var names = ReadNames();
        if (text.Length > 0) names[slot] = text;
        else if (!names.Remove(slot)) return;
        WriteDurable(NamesPath, JsonSerializer.Serialize(names));
    }

    private Dictionary<string, string> TryReadNames()
    {
        try
        {
            return ReadNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Throws when the file cannot be opened: saving over it would lose the other names. A damaged one has none left to lose.
    private Dictionary<string, string> ReadNames()
    {
        try
        {
            var names = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesPath, Encoding.UTF8));
            return names is null || names.Values.Any(value => value is null) ? [] : names;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return [];
        }
    }

    public IReadOnlyList<AccountSlotInfo> ListSlots()
    {
        var current = GetCurrentSlot();
        var names = TryReadNames();
        var list = new List<AccountSlotInfo>(4);
        foreach (var slot in Slots)
        {
            var dir = Path.Combine(AccountsRoot, slot);
            var exists = Directory.Exists(dir);
            long size = exists ? MeasureBytes(dir) : 0;
            DateTimeOffset? lastWrite = exists ? new DirectoryInfo(dir).LastWriteTimeUtc : null;
            list.Add(new AccountSlotInfo(slot, string.Equals(current, slot, StringComparison.Ordinal), exists, size, lastWrite,
                names.GetValueOrDefault(slot, string.Empty)));
        }

        return list;
    }

    public string ReadKeepPathsText()
    {
        try
        {
            return File.Exists(KeepFilePath) ? File.ReadAllText(KeepFilePath, Encoding.UTF8) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SaveKeepPathsText(string content)
    {
        Directory.CreateDirectory(_baseDir);
        File.WriteAllText(KeepFilePath, content ?? string.Empty, new UTF8Encoding(false));
    }

    public AccountOperationResult SwitchToSlot(
        string targetSlot,
        bool environmentHealthy,
        string? environmentBlockReason,
        bool launchAfterSwitch = true,
        Func<bool>? canLaunch = null) =>
        RunSerialized(() => SwitchToSlotCore(targetSlot, environmentHealthy, environmentBlockReason, launchAfterSwitch, canLaunch));

    private AccountOperationResult SwitchToSlotCore(
        string targetSlot,
        bool environmentHealthy,
        string? environmentBlockReason,
        bool launchAfterSwitch,
        Func<bool>? canLaunch)
    {
        targetSlot = targetSlot?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!IsValidSlot(targetSlot))
        {
            return new AccountOperationResult(false, "账号槽位必须是 A、B、C 或 D");
        }

        if (!environmentHealthy)
        {
            var reason = string.IsNullOrWhiteSpace(environmentBlockReason)
                ? "当前环境检查未通过"
                : environmentBlockReason;
            return new AccountOperationResult(false, $"Fail-Closed 拦截：拒绝在异常环境下切换账号（{reason}）");
        }

        // Everything that can refuse the switch comes before anything is closed.
        var recovery = TryRecover(claudeClosed: false);
        if (!recovery.Pending && GetCurrentSlot() == targetSlot && Directory.Exists(ClaudeDataDir))
        {
            var already = $"当前已是账号 {targetSlot}" + (recovery.Success ? After(recovery.Note) : string.Empty);
            if (launchAfterSwitch)
            {
                if (canLaunch?.Invoke() == false) return new AccountOperationResult(true, already + LaunchDeferred);
                StartClaude();
            }

            return new AccountOperationResult(true, already);
        }

        if (!recovery.Success)
        {
            return new AccountOperationResult(false, recovery.Note);
        }

        if (!StopClaudeCliGracefully())
        {
            return new AccountOperationResult(false, "Claude Code CLI 仍在运行（10 秒内未退出），已中止切换，Claude Desktop 和账号数据都未改动。请先退出终端等程序里的 claude 会话");
        }

        if (!StopClaudeGracefully(out var wasOpen))
        {
            return new AccountOperationResult(false, "Claude 未能退出，请手动关闭 Claude 后重试");
        }

        // The sessions Desktop started end with it.
        var result = StopClaudeCliGracefully()
            ? SwitchClosed(targetSlot, recovery)
            : new AccountOperationResult(false, "Claude Desktop 启动的 Claude Code 仍未退出，已中止切换，账号数据未改动，请稍后重试");
        if (result.Success)
        {
            if (!launchAfterSwitch) return result;
            var outcome = canLaunch?.Invoke() == false ? LaunchDeferred
                : StartClaude() ? "。已启动 Claude" : "。未能自动启动 Claude，请从首页安全启动";
            return result with { Message = result.Message + outcome };
        }

        // The account from before is in place again, and so should be the window that was closed for the switch.
        if (!wasOpen) return result;
        var reopened = launchAfterSwitch && !SwitchUnfinished && canLaunch?.Invoke() != false && StartClaude();
        return result with { Message = result.Message + (reopened ? "。已重新打开 Claude" : "。Claude 已关闭，请从首页安全启动") };
    }

    private AccountOperationResult SwitchClosed(string target, Recovery recovery)
    {
        if (recovery.Pending)
        {
            recovery = TryRecover(claudeClosed: true);
            if (!recovery.Success) return new AccountOperationResult(false, recovery.Note);
        }

        try
        {
            var current = ReadCurrentSlot();
            var data = ClaudeDataDir;
            var hasData = Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any();
            // Data without a slot of its own takes a free one. It must never replace an archive that is already there.
            var from = !hasData ? string.Empty : current.Length > 0 ? current : PlaceFor();
            if (from == target)
            {
                if (current.Length == 0) WriteDurable(CurrentSlotPath, target);
                return new AccountOperationResult(true, $"当前已是账号 {target}" +
                    (current.Length == 0 ? $"（已将现有登录收编为账号 {target}）" : string.Empty) + After(recovery.Note));
            }

            if (current == target && !Directory.Exists(ArchivePath(target)))
            {
                Directory.CreateDirectory(data);
                return new AccountOperationResult(true, $"当前已是账号 {target}，没有找到它的数据和存档，Claude 会从空白开始{After(recovery.Note)}");
            }

            var result = Swap(data, from, target);
            var adopted = result.Success && current.Length == 0 && from.Length > 0 ? $"原来的登录已存到{Place(from)}" : string.Empty;
            return result with { Message = result.Message + After(adopted) + After(recovery.Note) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AccountOperationResult(false, $"账号数据或槽位记录被占用，已中止切换，数据未改动（{ex.Message}）");
        }
    }

    private AccountOperationResult Swap(string data, string from, string target)
    {
        var stage = StagePath(data);
        try
        {
            // The new folder is completed next to the old one. Until the moves below, the account in use does not change.
            if (Directory.Exists(ArchivePath(target))) CopyDirectory(ArchivePath(target), stage);
            else Directory.CreateDirectory(stage);
            CopyKeptPaths(data, stage);
            PreserveMigrationMarkers(data, stage);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(stage);
            return new AccountOperationResult(false, $"账号 {target} 的数据准备失败，当前数据未改动（{ex.Message}）");
        }

        try
        {
            WriteJournal(new Journal(data, from, target));
            Directory.CreateDirectory(Path.GetDirectoryName(data)!);
            if (from.Length > 0) MoveDirectory(data, OldPath(data));
            // It was empty when the switch began. If Claude has filled it since, this fails and the switch is undone.
            else if (Directory.Exists(data)) Directory.Delete(data);
            MoveDirectory(stage, data);
            WriteDurable(CurrentSlotPath, target);
        }
        catch (Exception ex)
        {
            return Undo(data, target, ex);
        }

        // Archiving the old data is what an interrupted switch would have left to do, so it is the same code.
        var finished = TryRecover(claudeClosed: true);
        return new AccountOperationResult(true, $"已切换到账号 {target}" +
            (finished.Success ? string.Empty : "。原账号的存档还没有归位，下次切换时会自动完成"));
    }

    private AccountOperationResult Undo(string data, string target, Exception cause)
    {
        var before = GetCurrentSlot();
        try
        {
            // The record still names the old account. With the new folder taken out again, the recovery puts the old one back.
            if (!Directory.Exists(StagePath(data)) && Directory.Exists(data)) MoveDirectory(data, StagePath(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then the recovery completes the switch instead, now or on the next run.
        }

        TryRecover(claudeClosed: true);
        if (before != target && GetCurrentSlot() == target) return new AccountOperationResult(true, $"已切换到账号 {target}");
        return new AccountOperationResult(false, Directory.Exists(OldPath(data))
            ? $"切换没有完成，原来的数据保留在 {OldPath(data)}，下次切换或安全启动时会自动处理（{cause.Message}）"
            : $"切换没有完成，已恢复到切换前的状态。请关闭正在使用 Claude 数据的程序后重试（{cause.Message}）");
    }

    private const string LaunchDeferred = "。网络状态变化或出口证明过期，未启动 Claude，请重新执行安全启动";

    private static string After(string note) => note.Length == 0 ? string.Empty : "。" + note;

    public AccountOperationResult ExportEncryptedSnapshot(string slot, string destinationFile, string password) =>
        RunSerialized(() => ExportEncryptedSnapshotCore(slot, destinationFile, password));

    private AccountOperationResult ExportEncryptedSnapshotCore(string slot, string destinationFile, string password)
    {
        slot = slot?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!IsValidSlot(slot))
        {
            return new AccountOperationResult(false, "账号槽位必须是 A、B、C 或 D");
        }

        if (UnsettledArchive() is { } unsettled)
        {
            return new AccountOperationResult(false, unsettled);
        }

        // Its archive is older than the data in use.
        if (string.Equals(GetCurrentSlot(), slot, StringComparison.Ordinal))
        {
            return new AccountOperationResult(false, $"账号 {slot} 正在使用中，请在账号管理页备份当前账号，或先切换到其他槽位再导出");
        }

        var source = ArchivePath(slot);
        if (!Directory.Exists(source))
        {
            return new AccountOperationResult(false, $"账号 {slot} 没有已归档快照");
        }

        return (RefuseExport(destinationFile, password) ?? ClearSnapshotWork()) is { } refused
            ? new AccountOperationResult(false, refused)
            : WriteSnapshot(source, slot, destinationFile, password, $"账号 {slot} 已加密导出到 {Path.GetFullPath(destinationFile)}");
    }

    /// <summary>
    /// Exports the account in use, also before it has a slot. Claude is closed only while its data is copied. The file is
    /// made from that copy, which takes much longer.
    /// </summary>
    /// <param name="canLaunch">Whether Claude may be started again. Asked once its data is copied, and only if it was open.</param>
    public AccountOperationResult BackupCurrent(string destinationFile, string password, Func<bool>? canLaunch = null) =>
        RunSerialized(() => BackupCurrentCore(destinationFile, password, canLaunch));

    private AccountOperationResult BackupCurrentCore(string destinationFile, string password, Func<bool>? canLaunch)
    {
        // Everything that can refuse the backup comes before Claude is closed.
        if (RefuseExport(destinationFile, password) is { } refused)
        {
            return new AccountOperationResult(false, refused);
        }

        // An interrupted switch is settled if it can be. Until then, the data in place need not be the account's.
        TryRecover(claudeClosed: false);
        if (File.Exists(JournalPath))
        {
            return new AccountOperationResult(false, "上次切换账号还没有完成，请再切换一次账号，成功后再备份");
        }

        if (ClearSnapshotWork() is { } inUse)
        {
            return new AccountOperationResult(false, inUse);
        }

        var data = ClaudeDataDir;
        try
        {
            if (!Directory.Exists(data) || !Directory.EnumerateFileSystemEntries(data).Any())
            {
                return new AccountOperationResult(false, "没有找到正在使用的 Claude 数据，没有可以备份的内容");
            }

            if (EncryptedSnapshotService.TooLarge(data) is { } tooLarge)
            {
                return new AccountOperationResult(false, tooLarge);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Claude is still changing its files. The copy is measured again.
        }

        if (!StopClaudeGracefully(out var wasOpen))
        {
            return new AccountOperationResult(false, "Claude 未能退出，请手动关闭 Claude 后重试");
        }

        var copy = Path.Combine(SnapshotWorkPath, "data");
        var failure = string.Empty;
        try
        {
            CopyDirectory(data, copy, durable: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = $"复制 Claude 数据失败，没有备份（{ex.Message}）";
        }

        var reopened = string.Empty;
        // Opened by the user in the meantime, it was writing to the files that were copied.
        if (ClaudeOpen()) failure = "复制数据时 Claude 又被打开，没有备份，请重试";
        else if (wasOpen) reopened = canLaunch?.Invoke() != false && StartClaude() ? "。已重新打开 Claude" : "。Claude 已关闭，请从首页安全启动";
        if (failure.Length > 0)
        {
            TryDeleteDirectory(SnapshotWorkPath);
            return new AccountOperationResult(false, failure + reopened);
        }

        var slot = GetCurrentSlot() is { Length: > 0 } current ? current : FreeSlot() ?? Slots[0];
        var result = WriteSnapshot(copy, slot, destinationFile, password, $"当前账号已备份到 {Path.GetFullPath(destinationFile)}");
        return result with { Message = result.Message + reopened };
    }

    /// <summary>Why no snapshot can be written there with this password, or null.</summary>
    private static string? RefuseExport(string destinationFile, string password) =>
        string.IsNullOrWhiteSpace(destinationFile) ? "请指定快照导出文件路径"
        : File.Exists(Path.GetFullPath(destinationFile)) ? "目标文件已存在，请换一个文件名"
        : string.IsNullOrEmpty(password) || password.Length < 8 ? "快照密码至少需要 8 位" : null;

    /// <summary>Why the work folder cannot be used, or null. Files left from another account must not get into this one's.</summary>
    private string? ClearSnapshotWork()
    {
        try
        {
            DeleteDirectory(SnapshotWorkPath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"上次导出或导入留下的临时文件被占用，请稍后重试（{ex.Message}）";
        }
    }

    private AccountOperationResult WriteSnapshot(string source, string slot, string destinationFile, string password, string done)
    {
        var fullDest = Path.GetFullPath(destinationFile);
        var zip = Path.Combine(SnapshotWorkPath, "snapshot.zip");
        try
        {
            if (EncryptedSnapshotService.TooLarge(source) is { } tooLarge)
            {
                return new AccountOperationResult(false, tooLarge);
            }

            Directory.CreateDirectory(SnapshotWorkPath);
            EncryptedSnapshotService.CreateNormalizedZip(source, zip, slot);
            EncryptedSnapshotService.ProtectFile(zip, fullDest, password);
            return new AccountOperationResult(true, done);
        }
        catch (Exception ex)
        {
            try { File.Delete(fullDest); } catch { }
            return new AccountOperationResult(false, $"导出失败：{ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(SnapshotWorkPath);
        }
    }

    public AccountOperationResult ImportEncryptedSnapshot(string sourceFile, string targetSlot, string password) =>
        RunSerialized(() => ImportEncryptedSnapshotCore(sourceFile, targetSlot, password));

    private AccountOperationResult ImportEncryptedSnapshotCore(string sourceFile, string targetSlot, string password)
    {
        targetSlot = targetSlot?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!IsValidSlot(targetSlot))
        {
            return new AccountOperationResult(false, "账号槽位必须是 A、B、C 或 D");
        }

        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile))
        {
            return new AccountOperationResult(false, "找不到指定的 .csnap 快照文件");
        }

        if (string.IsNullOrEmpty(password))
        {
            return new AccountOperationResult(false, "请输入快照密码");
        }

        if (UnsettledArchive() is { } unsettled)
        {
            return new AccountOperationResult(false, unsettled);
        }

        try
        {
            // The next switch would put the data in use over it.
            if (ReadCurrentSlot() == targetSlot)
            {
                return new AccountOperationResult(false, $"账号 {targetSlot} 正在使用中，只能导入到空槽位");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AccountOperationResult(false, $"读不到当前槽位记录，未导入，请稍后重试：{ex.Message}");
        }

        var destination = ArchivePath(targetSlot);
        var stage = destination + ".new";
        var previous = destination + ".previous";
        foreach (var path in new[] { destination, stage, previous })
        {
            if (Directory.Exists(path) || File.Exists(path))
            {
                return new AccountOperationResult(false, $"账号 {targetSlot} 已有快照或待恢复数据（{path}），拒绝覆盖");
            }
        }

        if (ClearSnapshotWork() is { } inUse)
        {
            return new AccountOperationResult(false, inUse);
        }

        var zip = Path.Combine(SnapshotWorkPath, "snapshot.zip");
        var extracted = Path.Combine(SnapshotWorkPath, "data");
        var ownsStage = false;
        try
        {
            Directory.CreateDirectory(SnapshotWorkPath);
            if (!EncryptedSnapshotService.UnprotectFile(sourceFile, zip, password))
            {
                return new AccountOperationResult(false, "密码错误或快照文件已被篡改/损坏");
            }

            var origin = EncryptedSnapshotService.ValidateSnapshotArchive(zip);
            EncryptedSnapshotService.ExtractSnapshotArchive(zip, extracted);

            Directory.CreateDirectory(AccountsRoot);
            ownsStage = true;
            CopyDirectory(extracted, stage);
            Directory.Move(stage, destination);
            ownsStage = false;
            return new AccountOperationResult(true, $"已成功导入加密快照到槽位 {targetSlot}（切换时生效）" +
                (origin == targetSlot ? string.Empty : $"。快照导出时在槽位 {origin}"));
        }
        catch (Exception ex)
        {
            if (ownsStage)
            {
                TryDeleteDirectory(stage);
            }

            return new AccountOperationResult(false, $"导入失败：{ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(SnapshotWorkPath);
        }
    }

    /// <summary>Deletes the archive and the name of a slot that is not in use.</summary>
    public AccountOperationResult ClearSlot(string slot, AccountSlotInfo? confirmed = null) =>
        RunSerialized(() => ClearSlotCore(slot, confirmed));

    private AccountOperationResult ClearSlotCore(string slot, AccountSlotInfo? confirmed)
    {
        slot = slot?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!IsValidSlot(slot))
        {
            return new AccountOperationResult(false, "账号槽位必须是 A、B、C 或 D");
        }

        // Recovery can replace the archive with newer data. Never recover and delete it in one operation.
        var archive = ArchivePath(slot);
        if (SwitchUnfinished || Directory.Exists(archive + ".previous"))
        {
            return new AccountOperationResult(false, "上次切换账号还没有完成，请再切换一次账号，成功后再清空");
        }

        var removed = archive + ".cleared";
        try
        {
            if (ReadCurrentSlot(requireValidRecord: true) == slot)
            {
                return new AccountOperationResult(false, $"账号 {slot} 正在使用中，请先切换到其他槽位再清空");
            }

            if (!Directory.Exists(archive))
            {
                return new AccountOperationResult(false, $"槽位 {slot} 没有存档，不需要清空");
            }

            // The user may have left the confirmation open during another account operation.
            if (confirmed is not null && (confirmed.Slot != slot || confirmed.IsCurrent || !confirmed.HasArchive ||
                confirmed.LastArchivedAt != Directory.GetLastWriteTimeUtc(archive) || confirmed.ArchiveBytes != MeasureBytes(archive) ||
                confirmed.Name != ReadNames().GetValueOrDefault(slot, string.Empty)))
                return new AccountOperationResult(false, "槽位信息已变化，请核对后重新确认清空");

            // A partial import next to an intact archive must not reappear after it is cleared.
            DeleteDirectory(archive + ".new");
            TryDeleteDirectory(removed);
            // In one step. A half-deleted archive must never pass for a complete one.
            MoveDirectory(archive, removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AccountOperationResult(false, $"未清空槽位 {slot}（{ex.Message}）");
        }

        var note = string.Empty;
        try { SaveName(slot, string.Empty); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note = "。名称未能移除，请手动改名";
        }
        TryDeleteDirectory(removed);
        return new AccountOperationResult(true, $"已清空槽位 {slot}" + note +
            (Directory.Exists(removed) ? "。部分文件被占用，下次切换账号时会继续删除" : string.Empty));
    }

    private AccountOperationResult RunSerialized(Func<AccountOperationResult> operation)
    {
        Mutex? mutex = null;
        var acquired = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: AccountOpMutexName);
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return new AccountOperationResult(false, "另一个账号切换或快照任务正在执行，请等待完成后重试");
            }

            return operation();
        }
        finally
        {
            if (acquired && mutex is not null)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }

            mutex?.Dispose();
        }
    }

    /// <summary>
    /// Puts back the data of a switch that was cut short, so that Claude does not start without it. Fails only while
    /// that data is still missing. The message is empty when there is nothing to tell.
    /// </summary>
    public AccountOperationResult RecoverInterrupted()
    {
        var nothing = new AccountOperationResult(true, string.Empty);
        if (!SwitchUnfinished)
        {
            // Claude need not wait for this. If the lock is taken, the folder is in use right now.
            if (Directory.Exists(SnapshotWorkPath)) RunSerialized(() => { TryDeleteDirectory(SnapshotWorkPath); return nothing; });
            return nothing;
        }

        return RunSerialized(() =>
        {
            var recovery = TryRecover(claudeClosed: false);
            if (recovery.Success) return new AccountOperationResult(true, recovery.Note);
            // Anything else that is left can wait for the next switch.
            return DataInPlace() ? nothing : new AccountOperationResult(false, recovery.Note);
        });
    }

    private bool DataInPlace()
    {
        try
        {
            return Directory.Exists(ReadJournal()?.Data ?? ClaudeDataDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // An interrupted switch can still owe a slot its archive. Until it has that, the slot is neither exported nor filled.
    private string? UnsettledArchive()
    {
        var recovery = TryRecover(claudeClosed: false);
        return !recovery.Success && File.Exists(JournalPath) ? recovery.Note : null;
    }

    private Recovery TryRecover(bool claudeClosed)
    {
        try
        {
            return Recover(claudeClosed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Recovery(false, $"账号数据或切换记录被占用，请稍后重试（{ex.Message}）");
        }
    }

    /// <summary>Finishes or undoes a switch that was cut short and clears what it left. Can itself be cut short anywhere.</summary>
    private Recovery Recover(bool claudeClosed)
    {
        // Older versions parked copies of the shared files here, and refused every switch while the folder existed.
        TryDeleteDirectory(Path.Combine(_baseDir, "keep-stage"));
        TryDeleteDirectory(SnapshotWorkPath);
        RepairArchives();

        var current = Retry(() => ReadCurrentSlot());
        var journal = Retry(ReadJournal);
        var data = journal?.Data ?? ClaudeDataDir;
        var (stage, old) = (StagePath(data), OldPath(data));
        var note = string.Empty;
        if (journal is not null)
        {
            // The prepared folder is renamed into place, so once it is gone only the record is missing.
            if (journal.Target != current && !Directory.Exists(stage) && Directory.Exists(data) &&
                (journal.From.Length == 0 || Directory.Exists(old)))
            {
                WriteDurable(CurrentSlotPath, journal.Target);
                current = journal.Target;
                note = $"上次切换到账号 {current} 时被中断，已自动完成";
            }

            if (journal.Target == current)
            {
                // An empty name would stand for the folder of all archives.
                if (Directory.Exists(old)) Archive(old, journal.From.Length > 0 ? journal.From : PlaceFor(current));
                if (Directory.Exists(old))
                {
                    // It was copied from another drive. What is left of it later on must not be archived again.
                    WriteDurable(CleanupPath, JsonSerializer.Serialize(new { version = 1, path = old, target = current }));
                    Retry(() => File.Delete(JournalPath));
                    DeleteDirectory(old);
                }
            }
            else if (Directory.Exists(old))
            {
                note = "上次切换账号时被中断，已恢复到切换前的数据";
                if (Directory.Exists(data))
                {
                    // Claude was opened in between and began a new folder, which may hold a new sign-in.
                    if (!claudeClosed)
                    {
                        return new Recovery(true, "上次切换账号时被中断，之后 Claude 新建了一份数据。原来的数据还在，下次切换槽位时会自动恢复", Pending: true);
                    }

                    var place = PlaceFor(current, journal.From, journal.Target);
                    Archive(data, place);
                    DeleteDirectory(data);
                    note += $"。中断后新建的数据已存到{Place(place)}";
                }

                MoveDirectory(old, data);
            }
        }
        else if (Directory.Exists(old))
        {
            if (IsArchived(old, current)) DeleteDirectory(old);
            else if (Directory.Exists(data)) return new Recovery(false, $"存在待恢复数据，拒绝覆盖。请先把这个文件夹移到别处再切换，确认不需要后再删除：{old}");
            else
            {
                MoveDirectory(old, data);
                note = "上次切换账号时被中断，已恢复到切换前的数据";
            }
        }

        // The journal goes before the prepared folder, whose absence would otherwise read as a switch that went through.
        foreach (var file in new[] { JournalPath, CleanupPath }.Where(File.Exists)) Retry(() => File.Delete(file));
        DeleteDirectory(stage);
        return new Recovery(true, note);
    }

    // Copies (.new) and replaced archives (.previous) outlive the run that made them only if it was cut short.
    private void RepairArchives()
    {
        foreach (var slot in Slots)
        {
            var archive = ArchivePath(slot);
            var (copy, previous) = (archive + ".new", archive + ".previous");
            // The old archive steps aside only once the new one is complete.
            if (!Directory.Exists(archive) && Directory.Exists(previous))
            {
                MoveDirectory(Directory.Exists(copy) ? copy : previous, archive);
            }

            TryDeleteDirectory(copy);
            TryDeleteDirectory(previous);
            TryDeleteDirectory(archive + ".cleared");
        }
    }

    /// <summary>Makes a folder the archive of a slot. It is renamed, or copied if it is on another drive.</summary>
    private void Archive(string folder, string slot)
    {
        var archive = ArchivePath(slot);
        var ready = folder;
        Directory.CreateDirectory(AccountsRoot);
        if (!SharesDrive(folder))
        {
            DeleteDirectory(ready = archive + ".new");
            CopyDirectory(folder, ready);
        }

        if (Directory.Exists(archive)) MoveDirectory(archive, archive + ".previous");
        MoveDirectory(ready, archive);
        TryDeleteDirectory(archive + ".previous");
        try { Directory.SetLastWriteTimeUtc(archive, DateTime.UtcNow); } catch { }
    }

    /// <summary>The slot for data that has none yet. Null when all of them are taken.</summary>
    public string? FreeSlot(params string[] reserved)
    {
        var free = Slots.Where(slot => !reserved.Contains(slot) && !Directory.Exists(ArchivePath(slot))).ToArray();
        // The first account becomes A. Next to imported ones it goes to the end, out of the way of those that may follow:
        // they are usually put back into the slot they came from.
        return free.Length == Slots.Count ? free[0] : free.LastOrDefault();
    }

    // With every slot taken, the data gets a folder of its own beside them.
    private string PlaceFor(params string[] reserved) => FreeSlot(reserved) ?? $"unassigned-{DateTime.Now:yyyyMMdd-HHmmss}";

    private string Place(string slot) => IsValidSlot(slot) ? $"槽位 {slot}" : $"单独的文件夹 {ArchivePath(slot)}";

    private Journal? ReadJournal() => ReadRecord(JournalPath) is { } root &&
        Text(root, "data") is { Length: > 0 } data && Text(root, "from") is { } from && Text(root, "target") is { } target && IsValidSlot(target)
            ? new Journal(data, from, target) : null;

    private void WriteJournal(Journal journal) => WriteDurable(JournalPath, JsonSerializer.Serialize(
        new { version = 1, data = journal.Data, from = journal.From, target = journal.Target }));

    private bool IsArchived(string old, string current) => ReadRecord(CleanupPath) is { } root &&
        string.Equals(Text(root, "path"), old, StringComparison.OrdinalIgnoreCase) && Text(root, "target") == current;

    // Null when there is none or it is damaged. A record that exists but cannot be opened throws.
    private static JsonElement? ReadRecord(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var version) &&
                version.TryGetInt32(out var number) && number == 1 ? root.Clone() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsKeepPathSafe(string relativePath, string claudeDataDir)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var rel = relativePath.Trim().Replace('/', '\\').TrimEnd('\\');
        while (rel.StartsWith(".\\", StringComparison.Ordinal))
        {
            rel = rel[2..];
        }

        if (string.IsNullOrEmpty(rel) || rel == "." || Path.IsPathRooted(rel) || Regex.IsMatch(rel, @"^[A-Za-z]:"))
        {
            return false;
        }

        var parts = rel.Split('\\');
        if (parts.Any(part => part is ".." or ""))
        {
            return false;
        }

        var prefix = claudeDataDir;
        foreach (var part in parts)
        {
            prefix = Path.Combine(prefix, part);
            if (File.Exists(prefix) || Directory.Exists(prefix))
            {
                if ((File.GetAttributes(prefix) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    // These notes describe the local Desktop installation, not the account in an archive.
    private static void PreserveMigrationMarkers(string data, string stage)
    {
        foreach (var pattern in new[] { ".user-data-back.claude_*", ".user-data-left.claude_*" })
        {
            foreach (var file in Directory.EnumerateFiles(stage, pattern))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            if (!Directory.Exists(data)) continue;
            foreach (var file in Directory.EnumerateFiles(data, pattern))
                if (!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    CopyFile(file, Path.Combine(stage, Path.GetFileName(file)));
        }
    }

    private void CopyKeptPaths(string data, string destination)
    {
        if (!File.Exists(KeepFilePath)) return;
        foreach (var raw in File.ReadAllLines(KeepFilePath, Encoding.UTF8))
        {
            var rel = raw.Trim();
            if (string.IsNullOrEmpty(rel) || rel.StartsWith('#') || !IsKeepPathSafe(rel, data))
            {
                continue;
            }

            var normalized = rel.Replace('/', '\\').TrimEnd('\\');
            while (normalized.StartsWith(".\\", StringComparison.Ordinal))
            {
                normalized = normalized[2..];
            }

            var (source, target) = (Path.Combine(data, normalized), Path.Combine(destination, normalized));
            if (Directory.Exists(source))
            {
                CopyDirectory(source, target);
            }
            else if (File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyFile(source, target);
            }
        }
    }

    private bool StopClaudeCliGracefully()
    {
        if (_stopCliOverride is not null)
        {
            return _stopCliOverride();
        }

        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        var initial = WindowsProcessInspector.FindCliBlockingSwitch();
        if (initial.Count == 0)
        {
            return true;
        }

        var currentSession = Process.GetCurrentProcess().SessionId;
        foreach (var info in initial)
        {
            try
            {
                using var proc = Process.GetProcessById(info.ProcessId);
                if (proc.SessionId == currentSession)
                {
                    proc.CloseMainWindow();
                }
            }
            catch
            {
            }
        }

        // Wait up to 10 seconds for CLI to exit gracefully; never force-kill CLI
        for (var i = 0; i < 20; i++)
        {
            if (WindowsProcessInspector.FindCliBlockingSwitch().Count == 0)
            {
                return true;
            }

            Thread.Sleep(500);
        }

        return WindowsProcessInspector.FindCliBlockingSwitch().Count == 0;
    }

    private bool ClaudeOpen() => _claudeOpenOverride?.Invoke() ??
        (_stopClaudeOverride is null && new WindowsProcessInspector().FindClaudeProcessTree().Count > 0);

    private bool StopClaudeGracefully(out bool wasOpen)
    {
        wasOpen = _claudeOpenOverride?.Invoke() ?? true;
        if (_stopClaudeOverride is not null)
        {
            return !wasOpen || _stopClaudeOverride();
        }

        var inspector = new WindowsProcessInspector();
        var targets = inspector.FindClaudeProcessTree();
        if (targets.Count == 0)
        {
            wasOpen = false;
            return true;
        }

        using var current = Process.GetCurrentProcess();
        var currentSession = current.SessionId;
        foreach (var info in targets)
            WindowsProcessInspector.TryStopOwned(info, currentSession, force: false);

        for (var i = 0; i < 10; i++)
        {
            if (inspector.FindClaudeProcessTree().Count == 0)
            {
                return true;
            }
            Thread.Sleep(500);
        }

        // Terminate only verified members. Their children can include the user's open documents.
        foreach (var info in inspector.FindClaudeProcessTree())
            WindowsProcessInspector.TryStopOwned(info, currentSession, force: true);

        for (var i = 0; i < 10; i++)
        {
            if (inspector.FindClaudeProcessTree().Count == 0)
            {
                return true;
            }
            Thread.Sleep(500);
        }

        return false;
    }

    private bool StartClaude()
    {
        if (_startClaudeOverride is not null)
        {
            return _startClaudeOverride();
        }

        var target = ClaudeInstallDiscovery.FindClaudeLaunchTarget();
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        try
        {
            ClaudeLauncher.Launch(target);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Links are left out along with what they point to, which is not Claude's data and can lead back into it.
    internal static readonly EnumerationOptions WithoutLinks = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static void CopyDirectory(string sourceDir, string destDir, bool durable = true)
    {
        Directory.CreateDirectory(destDir);
        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", WithoutLinks))
        {
            Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", WithoutLinks))
        {
            CopyFile(file, Path.Combine(destDir, Path.GetRelativePath(sourceDir, file)), durable);
        }
    }

    // Waits for the disk. A copy that a power cut leaves empty would otherwise replace the good archive one switch later.
    private static void CopyFile(string source, string destination, bool durable = true)
    {
        // Windows neither overwrites nor flushes a read-only file.
        if (File.Exists(destination)) File.SetAttributes(destination, FileAttributes.Normal);
        Retry(() => File.Copy(source, destination, overwrite: true));
        if (!durable) return;
        var attributes = File.GetAttributes(destination);
        var readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (readOnly) File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
        using (var copy = new FileStream(destination, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            copy.Flush(flushToDisk: true);
        }

        if (readOnly) File.SetAttributes(destination, attributes);
    }

    private static long MeasureBytes(string path)
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", WithoutLinks)) total += file.Length;
        }
        catch
        {
        }

        return total;
    }

    private static void MoveDirectory(string source, string destination) => Retry(() => Directory.Move(source, destination));

    private static void Retry(Action action) => Retry(() =>
    {
        action();
        return true;
    });

    // A virus scanner, an indexer or a program that is just closing holds files for a moment.
    private static T Retry<T>(Func<T> action)
    {
        for (var tries = 10; ; tries--)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (tries > 0 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    // Replaces the file in one step and waits for the disk, so a power cut leaves the old text or the new one.
    private static void WriteDurable(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        Retry(() => File.Move(temp, path, overwrite: true));
    }

    // Directory.Delete stops at read-only files, which Git makes of all its objects, and at links to folders.
    private static void DeleteDirectory(string path)
    {
        var folder = new DirectoryInfo(path);
        if (!folder.Exists) return;
        if (!folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                {
                    DeleteDirectory(entry.FullName);
                    continue;
                }

                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }

            if (folder.Attributes.HasFlag(FileAttributes.ReadOnly)) folder.Attributes &= ~FileAttributes.ReadOnly;
        }

        folder.Delete();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            DeleteDirectory(path);
        }
        catch
        {
        }
    }
}
