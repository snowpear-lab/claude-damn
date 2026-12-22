using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

/// <summary>Standalone Claude CLI (terminal, T3 Code) behind the independent gateway.</summary>
internal static class ClaudeCliTests
{
    private const string Cli = @"C:\Users\me\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\bin\claude.exe";

    private sealed class NoClaude : IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => [];
    }

    private sealed class LiveInspector : IProcessInspector
    {
        public bool CliOnly { get; set; }
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => CliOnly ? [] : new FakeInspector().FindClaudeProcessTree();
        public IReadOnlyList<ProcessInfo> FindCliProcessTree() => CliOnly ? [new(10, 1, "claude", Cli, "sid")] : [];
    }

    private sealed class LiveProbe : IEnvironmentProbe
    {
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken token) => throw new InvalidOperationException("live-audit 只读取已有证据");

        public (ConnectionTableEvidence Table, int InternalPairs) CaptureConnections(
            IReadOnlyList<ProcessInfo> processes, DateTimeOffset now) =>
            (new([new(10, "TCP", "127.0.0.1", 53721, "127.0.0.1", ClaudeDamnConfig.IndependentPort)], [], new(true, now)), 0);
    }

    private sealed class Prompt : IUserPrompt
    {
        public Func<bool> Accept { get; set; } = () => true;
        public string Message { get; private set; } = "";
        public void ShowMainWindow() { }
        public void Alert(string title, string message, bool warning = true) => Message = message;
        public bool Confirm(string title, string message, bool warning = true, string action = "继续")
        {
            Message = message;
            return Accept();
        }
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("Claude CLI: " + message); }
        var folder = Directory.CreateTempSubdirectory("claude-damn-cli-");
        try
        {
            VerifyPaths(Check, folder.CreateSubdirectory("paths"));
            VerifyProcesses(Check);
            VerifyT3Code(Check);
            await VerifyLaunchAsync(Check);
            await VerifyCommandsAsync(Check, folder.CreateSubdirectory("commands"));
            await ProtectionCoordinatorTests.OnDispatcherAsync(() =>
                VerifySwitchAsync(Check, folder.CreateSubdirectory("app")));
        }
        finally { folder.Delete(true); }
    }

    private static void VerifyPaths(Action<bool, string> check, DirectoryInfo root)
    {
        string Add(string relative)
        {
            var file = Path.Combine(root.FullName, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
            return file;
        }
        var native = Add(@".local\bin\claude.exe");
        var npm = Add(@"npm\node_modules\@anthropic-ai\claude-code\bin\claude.exe");
        Add(@"npm\node_modules\other\bin\claude.exe");
        var found = IsolationAudit.StandaloneCliPaths(root.FullName, root.FullName);
        check(found.SequenceEqual([native, npm]), "find the native and npm installs only");

        var install = new ClaudeInstallation("family", "package", "folder", ["Claude.exe"], root.FullName, root.FullName);
        check(ClaudeInstallDiscovery.WithCurrentGatewayPaths(install) is { GatewayCliPaths.Count: 0 } off &&
            off.GatewayPaths.SequenceEqual(["Claude.exe"]), "the CLI is not restricted unless selected");
        var on = ClaudeInstallDiscovery.WithCurrentGatewayPaths(install, found);
        check(on.GatewayPaths.SequenceEqual(["Claude.exe", native, npm]) && on.GatewayCliPaths.SequenceEqual(found) &&
            on.ExecutablePaths.SequenceEqual(["Claude.exe"]), "a selected CLI joins the WFP and allow lists, not the Desktop identity");
        check(ClaudeInstallDiscovery.WithCurrentGatewayPaths(on).GatewayPaths.SequenceEqual(["Claude.exe"]),
            "turning the setting off removes the CLI");

        var store = new ClaudeDamnConfigStore(Path.Combine(root.FullName, "config.json"));
        var installed = ClaudeCliLauncher.InstalledPaths();
        store.Save(new(GatewayCliEnabled: true));
        check(store.Load().GatewayCliEnabled && ClaudeInstallDiscovery.SelectedCliPaths(store).SequenceEqual(installed),
            "the helper follows the saved setting");
        File.WriteAllText(store.ConfigPath, "{");
        check(ClaudeInstallDiscovery.SelectedCliPaths(store).SequenceEqual(installed),
            "an unreadable config must not lift the CLI restriction");
        store.Save(new());
        check(ClaudeInstallDiscovery.SelectedCliPaths(store).Count == 0, "the CLI is off by default");
    }

    private static void VerifyProcesses(Action<bool, string> check)
    {
        RawProcessEntry[] entries =
        [
            new(10, 4, "T3 Code.exe"), new(11, 10, "claude.exe"), new(12, 11, "git.exe"), new(13, 12, "git-remote-https.exe"),
            new(20, 10, "claude.exe"), new(30, 10, "claude.exe"), new(40, 10, "git-remote-https.exe")
        ];
        (string, string) Inspect(int pid) => pid switch
        {
            10 => (@"C:\T3\T3 Code.exe", "me"),
            11 => (Cli.ToUpperInvariant(), "me"),
            20 => (@"C:\Downloads\claude.exe", "me"),
            30 => (Cli, "other"),
            12 => (@"C:\Git\git.exe", "me"),
            _ => (@"C:\Git\git-remote-https.exe", "me")
        };
        check(WindowsProcessInspector.FilterClaudeTree(entries, Inspect, "me").Count == 0,
            "account switching and launch checks ignore the standalone CLI");
        var tree = WindowsProcessInspector.FilterClaudeTree(entries, Inspect, "me", [Cli]);
        check(tree.Select(p => p.ProcessId).Order().SequenceEqual([11, 12, 13]),
            "authorize the selected CLI and its children, not the host app, other paths or other users");
        var push = tree.Single(p => p.ProcessId == 13);
        check(ClaudeGit.HasClaudeAncestor(push, tree, [Cli]) && !ClaudeGit.HasClaudeAncestor(push, tree, [@"C:\Apps\Claude.exe"]),
            "Git started by the CLI needs the CLI to be selected");

        RawProcessEntry[] mixed = [.. entries, new(50, 11, "Claude.exe"), new(51, 50, "node.exe"),
            new(52, 50, "claude.exe"), new(60, 11, "T3 Code (Beta).exe"), new(61, 60, "codex.exe"),
            new(62, 11, InstallationIdentity.HelperFile), new(63, 62, "child.exe"), new(64, 10, "claude.exe")];
        (string, string) InspectMixed(int pid) => pid switch
        {
            50 => (@"C:\Programs\Claude\Claude.exe", "me"),
            52 => (Cli, "me"),
            64 => ("", ""),
            _ => Inspect(pid)
        };
        var desktop = WindowsProcessInspector.FilterClaudeTree(mixed, InspectMixed, "me");
        var standalone = WindowsProcessInspector.FilterCliTree(mixed, InspectMixed, "me", [Cli]);
        check(desktop.Select(p => p.ProcessId).Order().SequenceEqual([50, 51, 52]) &&
            standalone.Select(p => p.ProcessId).Order().SequenceEqual([11, 12, 13, 20, 64]) &&
            standalone.Single(p => p.UncoveredCli).ProcessId == 20, "CLI cannot capture the T3 host, guard, Desktop, or another user");
        check(WindowsProcessInspector.BelongsToDesktop(desktop.Last(), desktop) &&
            !WindowsProcessInspector.BelongsToDesktop(push, tree), "the gateway tracks ownership of child processes");
    }

    private static void VerifyT3Code(Action<bool, string> check)
    {
        check(T3CodeLauncher.ExecutableOf("\"C:\\Apps\\T3 Code (Beta).exe\" \"%1\"") == @"C:\Apps\T3 Code (Beta).exe" &&
            T3CodeLauncher.ExecutableOf("\"T3 Code.exe\"") == null &&
            T3CodeLauncher.ExecutableOf("\"C:\\Apps\\T3 Code updater.exe\"") == null &&
            T3CodeLauncher.ExecutableOf("\"\\\\server\\share\\T3 Code.exe\"") == null,
            "accept only a fully qualified local T3 Code executable");
        var settings = """
            {"providerInstances":{
              "claudeAgent":{"driver":"claudeAgent","environment":[
                {"name":"HTTPS_PROXY","value":"http://127.0.0.1:37429"},
                {"name":"HTTP_PROXY","value":"http://127.0.0.1:37429"},
                {"name":"NO_PROXY","value":"localhost,127.0.0.1,::1,.local"}]},
              "work":{"driver":"claudeAgent","displayName":"Work"},
              "other":{"driver":"codex"},"off":{"driver":"claudeAgent","enabled":false}}}
            """;
        var optOut = settings.Replace(".local\"}", ".local\"},{\"name\":\"DISABLE_TELEMETRY\",\"value\":\"1\"},{\"name\":\"DISABLE_ERROR_REPORTING\",\"value\":\"1\"}");
        check(T3CodeLauncher.ProvidersWithoutGateway(settings, true).Count == 2 &&
            T3CodeLauncher.ProvidersWithoutGateway(optOut, true).SequenceEqual(["Work"]) &&
            ClaudeCliLauncher.VariableText(true).Contains("DISABLE_ERROR_REPORTING=1") &&
            !ClaudeCliLauncher.VariableText(false).Contains("DISABLE_"), "按开关核验 Claude 提供方的遥测变量");
        check(T3CodeLauncher.ProvidersWithoutGateway(settings).SequenceEqual(["Work"]) &&
            T3CodeLauncher.ProvidersWithoutGateway("{}").SequenceEqual(["Claude"]) &&
            T3CodeLauncher.ProvidersWithoutGateway(settings.Replace("37429", "7897")).Count == 2 &&
            T3CodeLauncher.ProvidersWithoutGateway(settings.Replace(".local", "*")).Count == 2,
            "read enabled Claude providers only and detect missing, indirect, or bypassed proxies");
    }

    private static async Task VerifyLaunchAsync(Action<bool, string> check)
    {
        var start = ClaudeCliLauncher.CreateStartInfo(Cli, ["-p", "two words", "--help"]);
        var git = int.Parse(start.Environment["GIT_CONFIG_COUNT"]!) - 1;
        check(start.ArgumentList.SequenceEqual(["-p", "two words", "--help"]) && !start.UseShellExecute &&
            start.Environment["HTTPS_PROXY"] == "http://127.0.0.1:37429" && start.Environment["HTTP_PROXY"] == "http://127.0.0.1:37429" &&
            start.Environment["NO_PROXY"]!.Contains("127.0.0.1") && !start.Environment.ContainsKey("ALL_PROXY") &&
            start.Environment[$"GIT_CONFIG_VALUE_{git}"] == "http://127.0.0.1:37429",
            "arguments pass through unchanged and the gateway proxy is set for this process only");
        // The variable is resolved by the child, so this also proves that it receives the proxy.
        var child = ClaudeCliLauncher.CreateStartInfo(Environment.GetEnvironmentVariable("ComSpec")!,
            ["/d", "/c", "if", "%HTTPS_PROXY%==http://127.0.0.1:37429", "exit", "7"]);
        check(await ClaudeCliLauncher.RunAsync(child, CancellationToken.None) == 7, "return the exit code of Claude");
        check(ClaudeCliLauncher.UsesLocalApi("""{"env":{"ANTHROPIC_BASE_URL":"http://127.0.0.1:3425"}}""") &&
            ClaudeCliLauncher.UsesLocalApi("""{"env":{"ANTHROPIC_BASE_URL":"http://localhost:1/v1"}}""") &&
            !ClaudeCliLauncher.UsesLocalApi("""{"env":{"ANTHROPIC_BASE_URL":"https://api.anthropic.com"}}""") &&
            !ClaudeCliLauncher.UsesLocalApi("""{"env":{}}""") && !ClaudeCliLauncher.UsesLocalApi("[]"),
            "recognize an API relay on this machine");
    }

    private static async Task VerifyCommandsAsync(Action<bool, string> check, DirectoryInfo root)
    {
        var store = new ClaudeDamnConfigStore(Path.Combine(root.FullName, "config.json"));
        IReadOnlyList<string> installed = [];
        bool supported = false, supportsBlock = false, ready = false, relayBlocked = false;
        var stateStore = new ClaudeDamnStateStore(Path.Combine(root.FullName, "state.json"));
        var session = Guid.NewGuid();
        var output = new StringWriter();
        var error = new StringWriter();
        ProcessStartInfo? launched = null;
        GatewayTelemetry? telemetry = null;
        var context = new ClaudeDamnCliContext
        {
            ConfigStore = store, StateStore = stateStore, Logger = new ClaudeDamnLogger(Path.Combine(root.FullName, "cli.log")),
            Out = output, Error = error, ProcessInspector = new NoClaude(),
            FindClaudeCli = () => installed, UsesLocalApi = () => true,
            RunClaude = (start, _) => { launched = start; return Task.FromResult(5); },
            SendHelper = (command, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                ok = command == "status" || ready, supportsGatewayRouteGuard = true, supportsGatewayCli = supported,
                supportsCliBlock = supportsBlock, flow = new GatewayFlow(session, DateTimeOffset.UtcNow, 0, 0, 0, 0, 0, 0, null, [],
                    Health: new GatewayHealth(true, "ok", "1.1.1.1", "US", session, CheckedAt: DateTimeOffset.UtcNow)
                        { Telemetry = telemetry }, CliBlocked: relayBlocked)
            }))
        };
        Task<int> Run(params string[] args)
        {
            output.GetStringBuilder().Clear();
            error.GetStringBuilder().Clear();
            return ClaudeDamnCliRunner.RunAsync(args, context);
        }

        store.Save(new(IndependentGatewayEnabled: true, WfpStrictEnabled: true));
        check(await Run("gateway-cli", "on") == 1 && error.ToString().Contains("未找到") && !store.Load().GatewayCliEnabled,
            "nothing to enable without an installed CLI");
        installed = [Cli];
        check(await Run("gateway-cli", "on") == 1 && error.ToString().Contains(GatewayHealth.UpdateHelperForCli) &&
            !store.Load().GatewayCliEnabled, "an old helper cannot cover the CLI");
        check(await Run("claude") == 1 && launched == null, "do not launch while the CLI is not covered");
        supported = true;
        check(await Run("gateway-cli", "on") == 1 && error.ToString().Contains(GatewayHealth.UpdateHelperForCliBlock) &&
            !store.Load().GatewayCliEnabled, "a helper with CLI routing alone cannot isolate it");
        supportsBlock = true;
        check(await Run("gateway-cli", "ON") == 0 && store.Load() is { GatewayCliEnabled: true, IndependentGatewayEnabled: true } &&
            output.ToString().Contains("HTTPS_PROXY=http://127.0.0.1:37429") && output.ToString().Contains(Cli) &&
            output.ToString().Contains("ANTHROPIC_BASE_URL"), "enabling prints the T3 Code variables and the local relay warning");
        check(await Run("claude") == 1 && launched == null && error.ToString().Contains("未就绪"), "do not launch behind a stopped gateway");
        ready = true;
        relayBlocked = true;
        check(await Run("claude") == 1 && launched == null, "an existing relay block must stop CLI launch even without local state");
        relayBlocked = false;
        stateStore.Save(new(false, "", null, null, CliBlocked: true));
        check(await Run("claude") == 1 && launched == null, "a persistent CLI lock must gate the command line");
        stateStore.Save(stateStore.Load().WithoutCliBlock());
        store.Save(store.Load() with { BlockDesktopTelemetry = true });
        check(await Run("claude") == 1 && launched == null, "旧助手缺少遥测核验证据时不能启动 CLI");
        telemetry = new(true, 1, 0, 2, 3);
        var port = 53721;
        int[]? cliPorts = [];
        var supportsGroups = true;
        var inspector = new LiveInspector();
        var live = new ClaudeDamnCliContext
        {
            ConfigStore = store, StateStore = stateStore, Logger = context.Logger, Out = output, Error = error,
            ProcessInspector = inspector, Probe = new LiveProbe(),
            SendHelper = (command, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                ok = command == "gateway-status", supportsGatewayRouteGuard = true,
                supportsGatewayCli = supportsGroups, supportsCliBlock = supportsGroups,
                flow = new GatewayFlow(session, DateTimeOffset.UtcNow, 1, 1, 1, 0, 0, 0, null, [],
                    Health: new GatewayHealth(true, "ok", "1.1.1.1", "US", session, CheckedAt: DateTimeOffset.UtcNow)
                        { Telemetry = telemetry }, ClientPorts: [port], CliPorts: cliPorts)
            }))
        };
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 0 &&
            output.ToString().Contains("已拦截 3 次") && output.ToString().Contains("已匹配 1/1"),
            "live-audit 核对助手计数与进程端点");
        supportsGroups = false;
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 1, "旧助手不能核验双端连接");
        supportsGroups = true;
        cliPorts = null;
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 1, "双端保护需要分端证据");
        cliPorts = [port];
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 1, "CLI 端口不能作为 Desktop 连接通过核验");
        inspector.CliOnly = true;
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 0, "仅运行独立 CLI 时可核对其活跃端口");
        cliPorts = [];
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 1, "Desktop 端口不能作为 CLI 连接通过核验");
        inspector.CliOnly = false;
        port++;
        check(await ClaudeDamnCliRunner.RunAsync(["live-audit"], live) == 1, "端口不匹配不能仅凭遥测核验通过");
        check(await Run("set-check-config", """{"blockGatewayAnalytics":true,"disableCliTelemetry":true}""") == 0 &&
            store.Load() is { BlockGatewayAnalytics: true, DisableCliTelemetry: true } &&
            await Run("get-check-config") == 0 && output.ToString().Contains("disableCliTelemetry"),
            "CLI 两个遥测开关可以独立保存和读取");
        check(await Run("claude") == 1 && launched == null, "只有桌面遥测证据不能通过分析服务核验");
        telemetry = telemetry with { BlockAnalytics = true, Analytics = 0, Services = new(0, 0, 0) };
        check(await Run("claude", "-p", "Hello World") == 5 && launched!.FileName == Cli &&
            launched.Environment["DISABLE_TELEMETRY"] == "1" && launched.Environment["DISABLE_ERROR_REPORTING"] == "1" &&
            launched.ArgumentList.SequenceEqual(["-p", "Hello World"]), "launch the covered CLI and keep its exit code");
        store.Save(store.Load() with { BlockDesktopTelemetry = false });
        supported = false;
        check(await Run("gateway-start", "--claude-only") == 1 && error.ToString().Contains(GatewayHealth.UpdateHelperForCli),
            "an old helper must not start a gateway that leaves the selected CLI unrestricted");
        check(await Run("get-check-config") == 0 && output.ToString().Contains("gatewayCliEnabled"), "report the setting");
        check(await Run("gateway-cli", "off") == 0 && !store.Load().GatewayCliEnabled && store.Load().IndependentGatewayEnabled,
            "turning the CLI off keeps the gateway and needs no helper support");
        check(await Run("gateway-cli", "maybe") == 1 && await Run("gateway-cli") == 0 && output.ToString().Contains("未启用"),
            "reject unknown actions and default to status");
    }

    private static async Task VerifySwitchAsync(Action<bool, string> check, DirectoryInfo root)
    {
        var prompt = new Prompt();
        var helper = new ProtectionCoordinatorTests.FakeHelper();
        IReadOnlyList<string> installed = [];
        var store = new ClaudeDamnConfigStore(Path.Combine(root.FullName, "config.json"));
        store.Save(new(IndependentGatewayEnabled: true, WfpStrictEnabled: true));
        using var coordinator = new ProtectionCoordinator(prompt, Dispatcher.CurrentDispatcher, new CoordinatorServices
        {
            Helper = helper, CreateCheckRunner = _ => new ProtectionCoordinatorTests.FakeChecks(), ConfigStore = store,
            Gateway = new IndependentGatewayTests.FakeSetup(),
            StateStore = new ClaudeDamnStateStore(Path.Combine(root.FullName, "state.json")),
            Logger = new ClaudeDamnLogger(Path.Combine(root.FullName, "audit.log")),
            Accounts = new AccountSlotManager(Path.Combine(root.FullName, "accounts"), Path.Combine(root.FullName, "data"),
                stopClaudeOverride: () => true, startClaudeOverride: () => true, stopCliOverride: () => true),
            FindClaudeProcesses = () => [], FindCliProcesses = () => [], FindClaudeCli = () => installed,
            WatchSystem = false, CheckUpdatesOnStart = false
        });
        await coordinator.ChangeGatewayCliAsync(true);
        check(prompt.Message == ClaudeCliLauncher.NotFound && !store.Load().GatewayCliEnabled, "the app reports a missing CLI");
        installed = [Cli];
        prompt.Accept = () => false;
        await coordinator.ChangeGatewayCliAsync(true);
        check(prompt.Message.Contains("HTTPS_PROXY=") && !store.Load().GatewayCliEnabled, "cancelling changes nothing");
        prompt.Accept = () => true;
        await coordinator.ChangeGatewayCliAsync(true);
        check(prompt.Message == GatewayHealth.UpdateHelperForCli && !store.Load().GatewayCliEnabled, "the app rejects an old helper");
        helper.Status = helper.Status with { SupportsGatewayCli = true };
        await coordinator.ChangeGatewayCliAsync(true);
        check(prompt.Message == GatewayHealth.UpdateHelperForCliBlock && !store.Load().GatewayCliEnabled,
            "the UI rejects a helper without independent CLI blocking");
        helper.Status = helper.Status with { SupportsCliBlock = true };
        prompt.Accept = () => { store.Save(store.Load() with { BlockOnWarning = true }); return true; };
        await coordinator.ChangeGatewayCliAsync(true);
        check(store.Load() is { GatewayCliEnabled: false, BlockOnWarning: true }, "a config change while confirming is kept");
        prompt.Accept = () => true;
        await coordinator.ChangeGatewayCliAsync(true);
        check(store.Load() is { GatewayCliEnabled: true, IndependentGatewayEnabled: true, BlockOnWarning: true } &&
            coordinator.State.Config.GatewayCliEnabled, "the switch saves only its own setting");
        var current = store.Load();
        await coordinator.SaveSettingsAsync(current with { GatewayCliEnabled = false }, current, true, _ => { });
        check(store.Load().GatewayCliEnabled, "restored settings cannot lift the CLI restriction");
        helper.Status = helper.Status with { SupportsGatewayCli = false };
        await coordinator.ChangeGatewayCliAsync(false);
        check(!store.Load().GatewayCliEnabled, "turning it off needs no helper support");
        await coordinator.ExitAsync();
    }
}
