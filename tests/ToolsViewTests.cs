using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>The new tools page: risk labels, confirmation before changes, and the output panel.</summary>
internal static class ToolsViewTests
{
    internal static Task RunAsync(ICollection<string> failures) =>
        ProtectionCoordinatorTests.OnDispatcherAsync(() => DriveAsync(failures));

    private static async Task DriveAsync(ICollection<string> failures)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-tools-");
        try
        {
            var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US");
            new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json")).Save(config);
            var report = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe(), new FakeInspector()).RunAsync(config, true, CancellationToken.None);
            var helper = new ProtectionCoordinatorTests.FakeHelper();
            var checks = new ProtectionCoordinatorTests.FakeChecks { Always = (_, _, _) => Task.FromResult(report) };
            using var coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(), Dispatcher.CurrentDispatcher,
                ProtectionCoordinatorTests.FakeServices(folder.FullName, helper, checks));

            var answer = false;
            var asked = new List<string>();
            string? exportTo = null;
            using var tools = new ToolsViewModel(coordinator, (title, _) => { asked.Add(title); return answer; },
                () => @"C:\configs\proxy.json", () => exportTo);

            var all = tools.AllTools.ToArray();
            if (all.Select(tool => tool.Key).Distinct().Count() != all.Length || all.Length != 14)
                failures.Add($"工具页应有 14 个不重复的工具（实际 {all.Length}）");
            string[] Shown() => tools.Groups.SelectMany(group => group.Tools).Select(tool => tool.Key).ToArray();
            string[] clashTun = ["one-click-fix", "adapt-region", "write-clash-rules", "enable-wfp", "disable-wfp"];
            var normal = Shown();
            if (clashTun.Except(normal).Any() || normal.Contains("sync-locale"))
                failures.Add($"普通模式应列出 Clash 与 WFP 工具，地区只保留一个入口（{string.Join("、", normal)}）");
            var raised = 0;
            tools.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(tools.Groups)) raised++; };
            coordinator.State.Config = coordinator.State.Config with { IndependentGatewayEnabled = true };
            var gateway = Shown();
            if (raised != 1 || gateway.Intersect(clashTun).Any() || !gateway.Contains("sync-locale") ||
                !gateway.Contains("clash-status") || tools.Groups.Any(group => group.Tools.Count == 0))
                failures.Add($"网关模式应隐藏无法使用的工具，保留地区格式和只读诊断（{string.Join("、", gateway)}）");
            coordinator.State.Config = coordinator.State.Config with { IndependentGatewayEnabled = false };
            if (!Shown().SequenceEqual(normal))
                failures.Add("停用网关后应恢复隐藏的工具");
            var changing = all.Where(tool => tool.Risk != ToolRisk.ReadOnly).ToArray();
            if (changing.Where(tool => tool.Risk == ToolRisk.Disruptive).Any(tool => tool.Confirm is null))
                failures.Add("可能中断网络或关闭 Claude 的工具必须先确认");
            if (all.Where(tool => tool.Risk == ToolRisk.ReadOnly).Any(tool => tool.Confirm is not null))
                failures.Add("只读工具不应弹确认");

            var disable = all.Single(tool => tool.Key == "disable-wfp");
            await tools.RunToolCommand.ExecuteAsync(disable);
            if (asked.Count != 1 || helper.Commands.Contains("wfp-disable"))
                failures.Add("取消确认后不应移除 WFP 锁");

            answer = true;
            await tools.RunToolCommand.ExecuteAsync(disable);
            if (!helper.Commands.Contains("wfp-disable") || !tools.Output.Contains("[通过]", StringComparison.Ordinal) || tools.OutputTitle != "移除 WFP 锁")
                failures.Add($"确认后应移除 WFP 锁并在输出区显示结果（{tools.Output}）");
            if (disable.IsRunning || tools.IsRunning || all.Any(tool => !tool.CanRun))
                failures.Add("工具结束后应恢复所有工具可用");

            tools.PickProxyConfigCommand.Execute(null);
            if (tools.ProxyUrl != @"C:\configs\proxy.json")
                failures.Add("选择配置文件后应填入代理诊断地址");

            var export = all.Single(tool => tool.Key == "export-diagnostics");
            var previous = tools.Output;
            await tools.RunToolCommand.ExecuteAsync(export);
            if (tools.Output != previous)
                failures.Add("取消选择保存位置时不应导出诊断包");
            exportTo = Path.Combine(folder.FullName, "diag.zip");
            await tools.RunToolCommand.ExecuteAsync(export);
            if (!File.Exists(exportTo) || !tools.Output.StartsWith("[通过] 脱敏诊断包已导出", StringComparison.Ordinal))
                failures.Add($"导出诊断包后应写出 ZIP 并替换输出（{tools.Output}）");

            tools.ClearOutputCommand.Execute(null);
            if (tools.HasOutput || tools.OutputTitle != "输出" || tools.ClearOutputCommand.CanExecute(null))
                failures.Add("清空后输出区应回到空状态");

            coordinator.State.CurrentOperation = "测试中";
            if (all.Any(tool => tool.CanRun))
                failures.Add("其他操作进行中时所有工具应不可用");
            coordinator.State.CurrentOperation = null;
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { }
        }
    }
}
