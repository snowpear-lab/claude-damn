using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>The new accounts page: slot cards, confirmation before switching, snapshot rules and kept paths.</summary>
internal static class AccountsViewTests
{
    internal static Task RunAsync(ICollection<string> failures) =>
        ProtectionCoordinatorTests.OnDispatcherAsync(() => DriveAsync(failures));

    private static async Task DriveAsync(ICollection<string> failures)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-accounts-");
        try
        {
            var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US");
            new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json")).Save(config);
            var report = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe(), new FakeInspector()).RunAsync(config, true, CancellationToken.None);
            var checks = new ProtectionCoordinatorTests.FakeChecks { Always = (_, _, _) => Task.FromResult(report) };
            var services = ProtectionCoordinatorTests.FakeServices(folder.FullName, new ProtectionCoordinatorTests.FakeHelper(), checks);
            var accounts = services.Accounts;
            var claudeData = Directory.CreateDirectory(Path.Combine(folder.FullName, "claude-data")).FullName;
            File.WriteAllText(Path.Combine(claudeData, "Local State"), "account-one");
            using var coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(), Dispatcher.CurrentDispatcher, services);

            var answer = false;
            var asked = new List<string>();
            string? exportTo = null;
            using var view = new AccountsViewModel(coordinator, (title, _) => { asked.Add(title); return answer; },
                _ => exportTo, _ => null);

            if (view.Slots.Count != 4 || view.Slots.Any(card => card.IsCurrent || card.HasArchive || !card.CanSwitch)
                || !view.CurrentText.Contains("槽位 A", StringComparison.Ordinal))
                failures.Add("账号页初始应显示四个可切换的空槽位，并说明首次切换归档到 A");

            var b = view.Slots.Single(card => card.Slot == "B");
            await view.SwitchCommand.ExecuteAsync(b);
            if (asked.Count != 1 || accounts.GetCurrentSlot().Length != 0)
                failures.Add("取消确认后不应切换账号");

            answer = true;
            await view.SwitchCommand.ExecuteAsync(b);
            var a = view.Slots.Single(card => card.Slot == "A");
            if (accounts.GetCurrentSlot() != "B" || !b.IsCurrent || b.CanSwitch || !a.HasArchive || view.MessageTone != Tone.Ok)
                failures.Add($"确认后应切换到 B 并归档 A（{view.Message}）");

            var leftover = Directory.CreateDirectory(Path.Combine(accounts.AccountsRoot, "B")).FullName;
            File.WriteAllText(Path.Combine(leftover, "Local State"), "stale");
            view.RefreshCommand.Execute(null);
            view.SnapshotSlot = "B";
            view.Password = "longenough";
            if (view.CanExport || view.CanImport)
                failures.Add("使用中的槽位既不能导出也不能导入");
            view.SnapshotSlot = "A";
            view.Password = "short";
            if (view.CanExport || view.ExportSnapshotCommand.CanExecute(null))
                failures.Add("导出密码不足 8 位时不能导出");
            view.Password = "longenough";
            if (!view.CanExport || view.CanImport)
                failures.Add("已归档、未使用的槽位应可导出、不可导入");
            exportTo = Path.Combine(folder.FullName, "a.csnap");
            await view.ExportSnapshotCommand.ExecuteAsync(null);
            if (!File.Exists(exportTo) || view.Password.Length != 0 || view.MessageTone != Tone.Ok)
                failures.Add($"导出快照应写出文件并清空密码（{view.Message}）");
            view.SnapshotSlot = "C";
            view.Password = "x";
            if (view.CanExport || !view.CanImport)
                failures.Add("空槽位应可导入、不可导出");

            view.KeepPaths = "claude_desktop_config.json\n";
            if (!view.KeepPathsDirty || !view.SaveKeepPathsCommand.CanExecute(null))
                failures.Add("编辑保留路径后应可保存");
            view.SaveKeepPathsCommand.Execute(null);
            if (view.KeepPathsDirty || accounts.ReadKeepPathsText() != "claude_desktop_config.json\n")
                failures.Add("保存保留路径后应写入文件并回到已保存状态");

            coordinator.State.CurrentOperation = "测试中";
            if (view.Slots.Any(card => card.CanSwitch) || view.CanImport)
                failures.Add("其他操作进行中时不能切换账号或导入快照");
            coordinator.State.CurrentOperation = null;
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { }
        }
    }
}
