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
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { }
        }
    }
}
