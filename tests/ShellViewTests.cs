using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.Core;

/// <summary>New UI as the default, and its version / OTA update entry. Never runs the update itself.</summary>
internal static class ShellViewTests
{
    internal static Task RunAsync(ICollection<string> failures)
    {
        if (App.UseLegacyUi(Array.Empty<string>()) || App.UseLegacyUi(new[] { "--new-ui" }))
            failures.Add("不带参数或带 --new-ui 启动时应打开新界面");
        if (!App.UseLegacyUi(new[] { "--LEGACY-UI" }))
            failures.Add("--legacy-ui 应打开旧界面");

        return ProtectionCoordinatorTests.OnDispatcherAsync(() => DriveAsync(failures));
    }

    private static Task DriveAsync(ICollection<string> failures)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-shell-");
        try
        {
            using var coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(), Dispatcher.CurrentDispatcher,
                ProtectionCoordinatorTests.FakeServices(folder.FullName, new ProtectionCoordinatorTests.FakeHelper(), new ProtectionCoordinatorTests.FakeChecks()));
            using var shell = new ShellViewModel(coordinator);
            var state = coordinator.State;

            if (shell.VersionText != $"v{ProtectionCoordinator.GetInstalledVersion()}" || shell.UpdateActionText != "检查更新"
                || shell.HasUpdate || !shell.UpdateCommand.CanExecute(null))
                failures.Add("侧栏应显示版本号，并可检查更新");

            state.UpdateChecking = true;
            state.UpdateStatus = "正在检查 GitHub 更新…";
            if (!shell.UpdateWorking || shell.UpdateCommand.CanExecute(null) || shell.UpdateStatus != state.UpdateStatus)
                failures.Add("检查更新期间按钮应显示进度并不可再点");

            state.AvailableUpdate = new ClaudeDamnUpdate("9.9.9", "pkg.zip", new Uri("https://example.invalid/p"),
                new Uri("https://example.invalid/c"), new Uri("https://example.invalid/r"));
            state.UpdateChecking = false;
            if (!shell.HasUpdate || shell.UpdateActionText != "更新到 v9.9.9" || !shell.UpdateCommand.CanExecute(null))
                failures.Add("发现新版本后按钮应变为「更新到 v9.9.9」");

            state.UpdateInstalling = true;
            state.DownloadLabel = "下载 43%";
            if (!shell.Downloading || shell.VersionText != "下载 43%" || shell.UpdateCommand.CanExecute(null)
                || !shell.CancelDownloadCommand.CanExecute(null))
                failures.Add("下载时应显示进度并允许取消，不能重复安装");
            state.DownloadLabel = null;
            if (shell.Downloading || !shell.VersionText.StartsWith('v') || shell.UpdateActionText != "安装中")
                failures.Add("下载结束后恢复版本号，安装时不能取消下载");
            state.UpdateInstalling = false;

            state.CurrentOperation = "测试中";
            if (shell.UpdateCommand.CanExecute(null))
                failures.Add("其他操作进行中时不能更新");
            state.CurrentOperation = null;
            state.Exiting = true;
            if (shell.UpdateCommand.CanExecute(null))
                failures.Add("退出过程中不能更新");
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { }
        }

        return Task.CompletedTask;
    }
}
