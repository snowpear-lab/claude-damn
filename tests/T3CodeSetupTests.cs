using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>Automatic setup of the Claude providers in T3 Code. Every file lives in a temporary folder.</summary>
internal static class T3CodeSetupTests
{
    private const string Settings = """
        {
          "theme": "深色",
          "futureSetting": { "ratio": 1.50 },
          "providerInstances": {
            "claudeAgent": {
              "driver": "claudeAgent",
              "usageAccess": "allowed",
              "environment": [
                { "name": "https_proxy", "value": "", "sensitive": true, "valueRedacted": true },
                { "name": "ANTHROPIC_BASE_URL", "value": "http://127.0.0.1:3425" },
                { "name": "KEEP_ME", "value": "1" }
              ]
            },
            "claudeAgent_2": { "driver": "claudeAgent", "displayName": "Claude", "config": { "customModels": ["x"] } },
            "off": { "driver": "claudeAgent", "enabled": false },
            "codex_1": { "driver": "codex", "environment": [{ "name": "HTTPS_PROXY", "value": "http://127.0.0.1:7897" }] }
          }
        }
        """;

    public static async Task RunAsync(ICollection<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("T3 Code 自动配置：" + message); }
        VerifySettings(Check);
        await ProtectionCoordinatorTests.OnDispatcherAsync(() => VerifyLaunchAsync(Check));
    }

    private static void VerifySettings(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("t3-setup-");
        try
        {
            var path = Path.Combine(folder.FullName, "userdata", "settings.json");
            IReadOnlyList<string> Left(bool dedicated) =>
                T3CodeLauncher.ProvidersWithoutGateway(File.ReadAllText(path), true, dedicated);
            string? Refused(string text)
            {
                File.WriteAllText(path, text);
                try { T3CodeSetup.Configure(path, true, true); return null; }
                catch (InvalidOperationException ex)
                {
                    return File.ReadAllText(path) == text && folder.GetFiles("*", SearchOption.AllDirectories).Length == 1 ? ex.Message : null;
                }
            }

            T3CodeSetup.Configure(path, true, true);
            check(Left(true).Count == 0, "T3 Code 还没有设置文件时配置内置提供方");
            check(Refused("{ not json")?.Contains("无法解析") == true && Refused("""{"providerInstances":[]}""")?.Contains("无法解析") == true,
                "无法解析的设置保持原样");
            check(Refused("""{"providerInstances":{"claudeAgent":{"driver":"claudeAgent","enabled":false}}}""")?.Contains("至少启用") == true,
                "不替用户启用已停用的提供方");

            File.WriteAllText(path, Settings);
            T3CodeSetup.Configure(path, true, false);
            var before = JsonNode.Parse(Settings)!;
            var shared = JsonNode.Parse(File.ReadAllText(path))!;
            JsonNode Provider(JsonNode root, string id) => root["providerInstances"]![id]!;
            check(Left(false).Count == 0 && (string?)Provider(shared, "claudeAgent")["usageAccess"] == "allowed" &&
                Provider(shared, "claudeAgent")["config"] == null && File.ReadAllText(path).Contains("ANTHROPIC_BASE_URL"),
                "共用 CLI 时只写代理变量");
            check(folder.GetFiles("*backup*", SearchOption.AllDirectories) is [var backup] && File.ReadAllText(backup.FullName) == Settings &&
                folder.GetFiles("*.tmp", SearchOption.AllDirectories).Length == 0, "写入前备份原文件，不留临时文件");

            File.WriteAllText(path, Settings);
            T3CodeSetup.Configure(path, true, true);
            var text = File.ReadAllText(path);
            var root = JsonNode.Parse(text)!;
            check(Left(true).Count == 0 && !text.Contains("ANTHROPIC_BASE_URL") && !text.Contains("valueRedacted") && text.Contains("KEEP_ME"),
                "专用模式替换脱敏的代理变量，移除接口地址覆盖，保留其他变量");
            check(JsonNode.DeepEquals(Provider(root, "codex_1"), Provider(before, "codex_1")) &&
                JsonNode.DeepEquals(Provider(root, "off"), Provider(before, "off")) &&
                JsonNode.DeepEquals(root["futureSetting"], before["futureSetting"]) && text.Contains("深色") &&
                Provider(root, "claudeAgent_2")["config"]!["customModels"] is JsonArray { Count: 1 },
                "其他提供方、停用的提供方和未知设置保持不变");
            check((string?)Provider(root, "claudeAgent_2")["config"]!["homePath"] == Path.Combine(T3CodeLauncher.ProfileRoot, "claudeAgent_2"),
                "每个提供方使用自己的配置目录");
        }
        finally { folder.Delete(true); }
    }

    private static async Task VerifyLaunchAsync(Action<bool, string> check)
    {
        await using (var fx = new Fixture(GatewayCliScope.Off))
        {
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.SequenceEqual(["copy", "configure:True", "start"]) && fx.Coordinator.State.Config.GatewayT3Only &&
                fx.Services.ConfigStore.Load().GatewayT3Only, $"未接入时一次完成准备、配置和启动，实际 {string.Join(",", fx.Steps)}");
            check(fx.Prompt.Asked == 1 && fx.Coordinator.State.StatusLine.Contains("登录"), "只确认一次，并提示登录");
            fx.Steps.Clear();
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.SequenceEqual(["start"]) && fx.Prompt.Asked == 1, "配置完成后直接启动，不再询问");
        }
        await using (var fx = new Fixture(GatewayCliScope.All))
        {
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.SequenceEqual(["configure:False", "start"]) && fx.Coordinator.State.Config.CliScope == GatewayCliScope.All,
                $"共用 CLI 时只写代理变量，保持防护范围，实际 {string.Join(",", fx.Steps)}");
        }
        await using (var fx = new Fixture(GatewayCliScope.All) { LocalApi = true })
        {
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.SequenceEqual(["copy", "configure:True", "start"]) && fx.Coordinator.State.Config.GatewayT3Only &&
                fx.Prompt.Text.Contains("不再受网关保护"), "使用本机中转时改用专用程序，并说明终端不再受保护");
        }
        await using (var fx = new Fixture(GatewayCliScope.All) { LocalApi = true })
        {
            fx.Prompt.Answer = false;
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.Count == 0 && fx.Coordinator.State.Config.CliScope == GatewayCliScope.All, "取消后不作任何修改");
        }
        await using (var fx = new Fixture(GatewayCliScope.Off))
        {
            fx.Helper.Status = fx.Helper.Status with { SupportsT3Only = false };
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.Count == 0 && fx.Coordinator.State.Config.CliScope == GatewayCliScope.Off, "旧版助手不支持时不修改 T3 Code");
        }
        await using (var fx = new Fixture(GatewayCliScope.All) { LocalApi = true })
        {
            fx.Services.StateStore.Save(new ClaudeDamnState(false, "", null, null, CliBlocked: true));
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Steps.Count == 0 && fx.Coordinator.State.Config.CliScope == GatewayCliScope.All, "CLI 已阻断时不能借自动配置改变防护范围");
        }
        await using (var fx = new Fixture(GatewayCliScope.T3Only))
        {
            await fx.Coordinator.RunCheckAsync(true);
            var status = ClientStatus.Compose(fx.Coordinator.State.Presented?.Cli, null, true, fx.Coordinator.State);
            check(status is { Label: "待配置", CanLaunch: true }, "待配置时首页按钮直接进入自动配置");
        }
    }

    private sealed class Prompt : IUserPrompt
    {
        public int Asked;
        public bool Answer = true;
        public string Text = "";
        public void ShowMainWindow() { }
        public void Alert(string title, string message, bool warning = true) => Text = message;
        public bool Confirm(string title, string message, bool warning = true, string action = "继续")
        {
            ++Asked;
            Text = message;
            return Answer;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("t3-launch-");
        private bool _copy, _configured;
        internal bool LocalApi;
        internal readonly List<string> Steps = [];
        internal readonly Prompt Prompt = new();
        internal readonly ProtectionCoordinatorTests.FakeHelper Helper = new()
        {
            Status = new(true, "ok", "off", SupportsGatewayMonitoring: true, SupportsGatewayCli: true, SupportsCliBlock: true, SupportsT3Only: true)
        };
        internal readonly CoordinatorServices Services;
        internal readonly ProtectionCoordinator Coordinator;

        internal Fixture(GatewayCliScope scope)
        {
            var checks = new ProtectionCoordinatorTests.FakeChecks
            {
                Always = (_, _, _) => Task.FromResult(DualProtectionTests.Healthy(t3Verified: _configured))
            };
            Services = ProtectionCoordinatorTests.FakeServices(_folder.FullName, Helper, checks,
                startT3: _ => Steps.Add("start"), missingT3Proxies: _ => _configured ? [] : ["Claude"],
                configureT3: (_, dedicated) => { Steps.Add($"configure:{dedicated}"); _configured = true; },
                prepareT3: () => { Steps.Add("copy"); _copy = true; return Task.CompletedTask; },
                usesLocalApi: () => LocalApi,
                findCli: () => _copy ? [@"C:\Test\bin\claude.exe", T3CodeLauncher.DedicatedExecutable] : [@"C:\Test\bin\claude.exe"]);
            Services.ConfigStore.Save(new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true).WithCliScope(scope));
            Coordinator = new ProtectionCoordinator(Prompt, Dispatcher.CurrentDispatcher, Services);
        }

        public async ValueTask DisposeAsync()
        {
            try { await Coordinator.ExitAsync(); }
            finally { Coordinator.Dispose(); _folder.Delete(true); }
        }
    }
}
