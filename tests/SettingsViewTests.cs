using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>The new settings page: form round trip, change tracking, presets, and saving through the coordinator.</summary>
internal static class SettingsViewTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        FormRoundTrip(failures);
        await ProtectionCoordinatorTests.OnDispatcherAsync(() => SaveThroughCoordinatorAsync(failures));
        await ProtectionCoordinatorTests.OnDispatcherAsync(() => OverviewProtectionAsync(failures));
    }

    private static async Task OverviewProtectionAsync(ICollection<string> failures)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-overview-");
        try
        {
            var helper = new ProtectionCoordinatorTests.FakeHelper();
            var checks = new ProtectionCoordinatorTests.FakeChecks();
            var services = ProtectionCoordinatorTests.FakeServices(folder.FullName, helper, checks);
            var store = services.ConfigStore;
            var config = store.Save(new ClaudeDamnConfig(ExpectedExitCountry: "US"));
            var report = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe(), new FakeInspector())
                .RunAsync(config, true, CancellationToken.None);
            checks.Always = (_, _, _) => Task.FromResult(report with { ProtectedProcesses = [] });
            using var coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(),
                Dispatcher.CurrentDispatcher, services);
            var confirm = false;
            using var settings = new SettingsViewModel(coordinator, (_, _) => confirm);
            var toggle = settings.ToggleProtectionCommand;
            if (settings.GatewayMode) failures.Add("普通模式应显示首页防护开关");
            await toggle.ExecuteAsync("Wfp");
            if (store.Load().WfpStrictEnabled || helper.Commands.Count != 0 || toggle.CanExecute("Loopback"))
                failures.Add("取消首页 WFP 开启不得写入配置或应用规则，未启用时不得单独放行回环");
            confirm = true;
            await toggle.ExecuteAsync("Wfp");
            if (!store.Load().WfpStrictEnabled || !settings.Form.WfpStrict || !settings.Quick.Wfp ||
                !helper.Commands.Contains("wfp-enable") || settings.IsDirty || settings.Quick.WfpStatus == "已生效")
                failures.Add("首页开启 WFP 应同步设置页并应用规则，不得把未核验的锁标为已生效");
            helper.Clear();
            await toggle.ExecuteAsync("Loopback");
            if (!settings.Form.WfpLoopback || !store.Load().WfpAllowLoopback || !helper.Commands.Contains("wfp-enable"))
                failures.Add("首页切换回环应重新应用 WFP");
            await toggle.ExecuteAsync("TcpOnly");
            await toggle.ExecuteAsync("TcpOnly");
            if (store.Load().TcpOnlyEnabled || !helper.Commands.Contains("tcp-only-enable") ||
                !helper.Commands.Contains("tcp-only-disable")) failures.Add("首页 TCP-only 应应用和清理独立规则");
            helper.FailCommand = "wfp-disable";
            await toggle.ExecuteAsync("Wfp");
            if (!store.Load().WfpStrictEnabled || !settings.HasQuickNotice || !settings.Quick.Wfp)
                failures.Add("移除 WFP 失败时应保留严格配置并提示");
            helper.FailCommand = null;
            await toggle.ExecuteAsync("Wfp");
            if (store.Load().WfpStrictEnabled || settings.Form.WfpStrict || settings.HasQuickNotice)
                failures.Add("首页移除 WFP 成功后应关闭严格检查并同步表单");
            settings.Form.ExpectedCountry = "JP";
            if (toggle.CanExecute("Wfp") || toggle.CanExecute("TcpOnly") || !settings.HasQuickNotice)
                failures.Add("首页不得覆盖未保存的设置草稿");
            settings.DiscardCommand.Execute(null);
            store.Save(config with { IndependentGatewayEnabled = true, WfpStrictEnabled = true });
            coordinator.SyncExternalConfigIfChanged();
            if (!settings.GatewayMode || toggle.CanExecute("Wfp") || toggle.CanExecute("Loopback") || !settings.Quick.Wfp)
                failures.Add("网关运行时不得通过首页移除 WFP 或放行回环");
            await coordinator.ExitAsync();
        }
        finally { folder.Delete(true); }
    }

    private static void FormRoundTrip(ICollection<string> failures)
    {
        var saved = ClaudeDamnConfig.CreateDefault() with
        {
            ExpectedExitCountry = "US",
            ExpectedExitIp = "203.0.113.10",
            WfpStrictEnabled = true,
            ClaudeDomains = ["api.example.com", "*.example.org"],
            DisabledOptionalChecks = [ClaudeDamnCheckIds.OptionalIds[0]],
            IpReputation = new IpReputationConfig("https://rep.example/{ip}", "secret", 30, 5)
        };
        var form = new SettingsForm();
        form.ExitIpAllowlistEnabled = true;
        form.ExitIpAllowlist = "1.1.1.1，8.8.8.8\r\n1.1.1.1";
        var policy = form.Read();
        if (!form.IsDirty || !policy.ExitIpAllowlistEnabled || policy.ExitIpAllowlist?.SequenceEqual(["1.1.1.1", "8.8.8.8"]) != true)
            failures.Add("设置应支持多行、逗号和去重");
        form.Load(policy, asBaseline: true);
        if (form.IsDirty || !form.ExitIpAllowlistEnabled || !form.ExitIpAllowlist.Contains("8.8.8.8"))
            failures.Add("白名单载入应保留开关和地址");
        form.Load(saved, asBaseline: true);
        form.BlockTelemetry = true;
        var telemetry = SettingsService.MergeUiEditsOverLatestConfig(saved, saved, form.Read());
        if (!form.Changes().SequenceEqual(["遥测拦截"]) || !form.TelemetryState(saved, null).Text.Contains("待保存") ||
            telemetry is not { BlockDesktopTelemetry: true, BlockGatewayAnalytics: true, DisableCliTelemetry: true })
            failures.Add("遥测开关应同时开启桌面、分析服务和 CLI 拦截");
        form.Load(telemetry, asBaseline: true);
        if (form.IsDirty || !form.BlockTelemetry || form.TelemetryState(telemetry, null).Text.StartsWith("目前只", StringComparison.Ordinal))
            failures.Add("三项全部开启时遥测开关应显示为开");
        form.BlockTelemetry = false;
        if (form.Read() is not { BlockDesktopTelemetry: false, BlockGatewayAnalytics: false, DisableCliTelemetry: false })
            failures.Add("关闭遥测开关应关闭全部三项");
        // Flags set one by one from the CLI survive saving other settings.
        var mixed = saved with { DisableCliTelemetry = true };
        form.Load(mixed, asBaseline: true);
        form.ExpectedCountry = "JP";
        if (form.BlockTelemetry || !form.Changes().SequenceEqual(["期望出口国家"]) ||
            form.Read() is not { BlockDesktopTelemetry: false, BlockGatewayAnalytics: false, DisableCliTelemetry: true } ||
            !form.TelemetryState(mixed, null).Text.Contains("CLI 上报", StringComparison.Ordinal))
            failures.Add("单独设置的遥测项应如实显示，保存其他设置时不得改动");
        form.BlockTelemetry = true;
        form.BlockTelemetry = false;
        if (!form.Changes().SequenceEqual(["期望出口国家"]) || !form.Read().DisableCliTelemetry)
            failures.Add("遥测开关切换后再切回应恢复原设置");
        form.Load(saved, asBaseline: true);

        if (form.Changes().Count != 0 || form.IsDirty)
            failures.Add($"设置页刚载入时不应有改动：{string.Join("、", form.Changes())}");
        var read = form.Read();
        if (read.ExpectedExitCountry != "US" || read.ExpectedExitIp != "203.0.113.10" || !read.WfpStrictEnabled ||
            read.ClaudeDomains?.SequenceEqual(saved.ClaudeDomains!) != true ||
            !read.IsCheckDisabled(ClaudeDamnCheckIds.OptionalIds[0]) || read.IsCheckDisabled(ClaudeDamnCheckIds.OptionalIds[1]) ||
            read.IpReputation is not { Url: "https://rep.example/{ip}", Threshold: 30, CacheDays: 5 })
            failures.Add("设置页读回的配置应与载入的一致");
        if (read.IpReputation?.Key != string.Empty || form.IpRepKey != string.Empty || !form.IpRepKeyStatus.StartsWith("已配置", StringComparison.Ordinal))
            failures.Add("设置页不应回显已保存的 API Key，只提示已配置");

        form.ExpectedCountry = "JP";
        form.OptionalChecks[1].IsEnabled = false;
        form.IpRepKey = "new-key";
        var changes = form.Changes();
        if (!changes.SequenceEqual(["期望出口国家", "IP 信誉 API Key", "可选检查项"]))
            failures.Add($"设置页改动清单不正确：{string.Join("、", changes)}");
        form.ExpectedCountry = "US";
        form.OptionalChecks[1].IsEnabled = true;
        form.IpRepKey = string.Empty;
        if (form.IsDirty)
            failures.Add("改回原值后设置页不应再显示未保存");

        if (form.Preset != SettingsForm.Standard)
            failures.Add("WFP 开、其余关时应识别为标准预设");
        form.ApplyPreset(SettingsForm.Strict);
        if (form.Preset != SettingsForm.Strict || !form.Routing || !form.TcpOnly || !form.WfpStrict || form.WfpLoopback)
            failures.Add("严格预设应开启 WFP、TCP-only 和指定出口验证，关闭回环");
        form.WfpLoopback = true;
        if (form.Preset != SettingsForm.Custom)
            failures.Add("防护开关与预设都不同时应显示自定义");

        form.LightInterval = "fast";
        try
        {
            form.Read();
            failures.Add("检查间隔不是整数时保存应被拒绝");
        }
        catch (ArgumentException)
        {
        }
        if (form.RoutingDraft().ClaudeRoutingEnabled != true)
            failures.Add("预检草稿应使用表单里的分流开关，且不受其他字段格式影响");

        form.Load(ClaudeDamnConfig.CreateDefault(), asBaseline: false);
        if (!form.IsDirty || form.Baseline != saved || form.DraftBase is null)
            failures.Add("载入默认或上次设置后应保持未保存，并以已保存配置为基准");
    }

    private static async Task SaveThroughCoordinatorAsync(ICollection<string> failures)
    {
        var folder = Directory.CreateTempSubdirectory("cdg-settings-");
        try
        {
            var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US");
            var store = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            store.Save(config);
            var report = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe(), new FakeInspector()).RunAsync(config, true, CancellationToken.None);
            var checks = new ProtectionCoordinatorTests.FakeChecks { Always = (_, _, _) => Task.FromResult(report) };
            using var coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(), Dispatcher.CurrentDispatcher,
                ProtectionCoordinatorTests.FakeServices(folder.FullName, new ProtectionCoordinatorTests.FakeHelper(), checks));
            using var settings = new SettingsViewModel(coordinator, (_, _) => true, () => "Proxies");

            if (settings.Form.ExpectedCountry != "US" || settings.IsDirty || settings.SaveCommand.CanExecute(null))
                failures.Add("设置页应载入已保存的配置，且无改动时不能保存");

            settings.DetectProxyGroupCommand.Execute(null);
            settings.Form.ExpectedCountry = "JP";
            if (!settings.IsDirty || !settings.DirtyText.Contains("期望出口国家", StringComparison.Ordinal) || !settings.SaveCommand.CanExecute(null))
                failures.Add("改动后保存栏应列出改动项并允许保存");

            await settings.SaveCommand.ExecuteAsync(null);
            var onDisk = store.Load();
            if (onDisk.ExpectedExitCountry != "JP" || onDisk.ClashProxyGroup != "Proxies")
                failures.Add($"保存后配置文件应包含改动（国家 {onDisk.ExpectedExitCountry}，代理组 {onDisk.ClashProxyGroup}）");
            if (settings.IsDirty || settings.Form.Baseline.ExpectedExitCountry != "JP")
                failures.Add($"保存成功后设置页应以新配置为基准，不再显示未保存（{settings.Message}）");

            settings.Form.ExpectedLocale = "ja-JP";
            store.Save(store.Load() with { FullIntervalMinutes = 45 });
            coordinator.SyncExternalConfigIfChanged();
            if (settings.Form.ExpectedLocale != "ja-JP")
                failures.Add("外部配置变化不应覆盖设置页里未保存的编辑");

            settings.Form.LightInterval = "x";
            await settings.SaveCommand.ExecuteAsync(null);
            if (settings.MessageTone != Tone.Error || store.Load().ExpectedLocale == "ja-JP")
                failures.Add("表单无效时不应保存，并显示错误");
            // Saving queues network-history writes. Flush them before deleting the fixture.
            await coordinator.ExitAsync();
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { }
        }
    }
}
