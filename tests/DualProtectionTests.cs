using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;

internal static class DualProtectionTests
{
    private static readonly ClaudeDamnConfig Config = new(IndependentGatewayEnabled: true, WfpStrictEnabled: true,
        GatewayCliEnabled: true);
    private static readonly ProcessInfo Desktop = new(981001, 1, "Claude.exe", @"C:\Programs\Claude\Claude.exe", "test");
    private static readonly ProcessInfo Cli = new(981002, 2, "claude.exe", @"C:\Test\bin\claude.exe", "test");
    private static readonly Guid Session = Guid.NewGuid();

    private static NetworkSnapshot Network()
    {
        var now = DateTimeOffset.UtcNow;
        return new("", "", "127.0.0.1", "", "1.1.1.1", "US", "", "", [], [], [], false, new Dictionary<string, string>(),
            HelperAlive: true, FirewallApiOk: true, FirewallPolicyEffective: true, WfpPolicyState: "active", TcpEndpoints: [],
            Observations: new Dictionary<string, CollectionObservation>
            {
                [ClaudeDamnCheckIds.ActiveConnections] = new(true, now), [ClaudeDamnCheckIds.WfpPolicy] = new(true, now)
            },
            IndependentGateway: new(true, "ok", "1.1.1.1", "US", Session, CheckedAt: now));
    }

    private static CheckResult Connections(bool fail) => new(ClaudeDamnCheckIds.ActiveConnections, "连接",
        fail ? CheckStatus.Fail : CheckStatus.Ok, true, fail ? "异常 11.22.33.44" : "正常", new Dictionary<string, string>());

    private static ClaudeDamnReport Report(bool desktopFails = false, bool cliFails = false)
    {
        var network = Network();
        var at = DateTimeOffset.UtcNow;
        return new(at, [Connections(desktopFails)], network, [Desktop])
        {
            Cli = new(at, [Connections(cliFails)], network, [Cli])
        };
    }

    internal static ClaudeDamnReport Healthy(bool t3Verified)
    {
        var report = Report();
        return report with { Cli = report.Cli! with { Network = report.Cli!.Network with { T3SettingsVerified = t3Verified } } };
    }

    private sealed class Probe : IEnvironmentProbe, IProcessInspector
    {
        public int SharedReads, CliReads;
        public bool FailCli, FailDesktop, ThrowCli, OldHelper, FailShared;
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => [Desktop];
        public IReadOnlyList<ProcessInfo> FindCliProcessTree() => [Cli];
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken token)
        {
            SharedReads++;
            return Task.FromResult(Network() with
            {
                HelperAlive = !FailShared,
                CliProtectionIssue = OldHelper ? GatewayHealth.UpdateHelperForCliBlock : null,
                TcpEndpoints = [Endpoint(Desktop, FailDesktop)]
            });
        }
        private static TransportEndpoint Endpoint(ProcessInfo owner, bool bad) => new(owner.ProcessId, "TCP", "127.0.0.1",
            owner == Cli ? 53922 : 53921, "127.0.0.1", bad ? 7897 : ClaudeDamnConfig.IndependentPort, bad ? "proxy.exe" : "");
        public (ConnectionTableEvidence Table, int InternalPairs) CaptureConnections(
            IReadOnlyList<ProcessInfo> processes, DateTimeOffset now)
        {
            CliReads++;
            if (ThrowCli || !processes.SequenceEqual([Cli])) throw new IOException("模拟 CLI 采集失败");
            return (new([Endpoint(Cli, FailCli)], [], new(true, now)), 0);
        }
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("双端防护：" + message); }
        var probe = new Probe();
        var engine = new ClaudeDamnCheckEngine(probe, probe);
        var off = await engine.RunAsync(Config with { GatewayCliEnabled = false }, true, default);
        Check(off.Cli is null && probe.CliReads == 0, "未接入时不读取 CLI 端点");
        probe.FailCli = true;
        var badCli = await engine.RunAsync(Config, true, default);
        Check(probe.SharedReads == 2 && probe.CliReads == 1 && badCli.BlockingFailures.Count == 0 &&
            badCli.Cli?.BlockingFailures.Single().Id == ClaudeDamnCheckIds.ActiveConnections &&
            badCli.Cli.ProtectedProcesses.SequenceEqual([Cli]) && badCli.ProtectedProcesses.SequenceEqual([Desktop]) &&
            badCli.AllChecks.Count == badCli.Checks.Count + 2 && badCli.AllChecks.Select(c => c.Id).Distinct().Count() == badCli.AllChecks.Count,
            "共用一次出口采集，分别判定异常连接，合并的检查项不重复");
        probe.FailCli = false;
        probe.FailDesktop = true;
        var badDesktop = await engine.RunSingleCheckAsync(badCli, ClaudeDamnCheckIds.CliConnections, Config, default);
        Check(badDesktop.BlockingFailures.Count == 1 && badDesktop.Cli?.BlockingFailures.Count == 0 &&
            badDesktop.Cli.Checks.All(c => c.Id is not (ClaudeDamnCheckIds.WebRtc or ClaudeDamnCheckIds.ClientLanguage)),
            "复检时 Desktop 的异常连接不得污染 CLI");
        var staleCli = EvidenceFreshness.AfterSingleCheckFailure(badDesktop, ClaudeDamnCheckIds.CliConnections, 10, true);
        Check(staleCli.Cli!.BlockingFailures.Single().IsCached && !staleCli.BlockingFailures.Single().IsCached &&
            EvidenceFreshness.AfterSingleCheckFailure(badDesktop, ClaudeDamnCheckIds.ActiveConnections, 10, false)
                .Cli!.BlockingFailures.Count == 0, "单侧复查失败仅使该侧证据过期");
        probe.FailDesktop = false;
        probe.ThrowCli = true;
        var failed = await engine.RunAsync(Config, false, default);
        Check(failed.BlockingFailures.Count == 0 && failed.Cli?.BlockingFailures.Count == 1, "CLI 采集故障不影响 Desktop");
        probe.ThrowCli = false;
        probe.OldHelper = true;
        var old = await engine.RunAsync(Config, false, default);
        Check(old.BlockingFailures.Count == 0 && old.Cli?.BlockingFailures.Single().Detail == GatewayHealth.UpdateHelperForCliBlock,
            "已启用 CLI 但助手被降级时仅阻止 CLI");
        probe.OldHelper = false;
        probe.FailShared = true;
        var shared = await engine.RunAsync(Config, false, default);
        Check(shared.BlockingFailures.Count > 0 && shared.Cli?.BlockingFailures.Count > 0, "助手离线两端都不能启动");
        probe.FailShared = false;
        var setup = await engine.RunAsync(Config.WithCliScope(GatewayCliScope.T3Only), true, default);
        Check(setup.Cli?.Checks.Any(c => c.Id == ClaudeDamnCheckIds.ClaudeProcess && c.Status == CheckStatus.Warn &&
            !c.Blocking && c.Detail.Contains("专用程序")) == true &&
            setup.Cli.BlockingFailures.Count == 0, "缺少提供方设置证明时提示配置，但不误关运行中的安全连接");

        await ProtectionCoordinatorTests.OnDispatcherAsync(async () =>
        {
            foreach (var (desktop, cli) in new[] { (false, true), (true, false), (true, true) })
            {
                await using var fx = new Fixture();
                fx.Next = () => Report(desktop, cli);
                await fx.Coordinator.StartAsync();
                var state = fx.Services.StateStore.Load();
                Check(fx.Helper.Commands.Contains("apply-block") == desktop && fx.Helper.Commands.Contains("terminate-tree") == desktop &&
                    fx.Helper.Commands.Contains("cli-block") == cli && state.Blocked == desktop && state.CliBlocked == cli &&
                    (!cli || state.CliTripReason!.Contains("<IP>")), $"异常端单独断开并脱敏保存 D={desktop} C={cli}");
                fx.Helper.Clear();
                fx.Next = () => Report();
                fx.CliRunning = false;
                fx.DesktopRunning = false;
                await fx.Coordinator.RunCheckAsync(false);
                Check(!fx.Helper.Commands.Any(c => c.Contains("clear-block")) && fx.State.Blocked == desktop && fx.State.CliBlocked == cli,
                    "巡检不自动解锁");
                await fx.Coordinator.LaunchT3CodeAsync();
                Check(fx.Launches == (cli ? 0 : 1), "启动 T3 Code 只受 CLI 一侧限制");
                if (cli)
                {
                    fx.Helper.FailCommand = "cli-clear-block";
                    await fx.Coordinator.RecoverCliAsync();
                    Check(fx.State.CliBlocked && fx.Services.StateStore.Load().CliBlocked, "助手未确认时保持 CLI 锁");
                    fx.Helper.FailCommand = null;
                    await fx.Coordinator.RecoverCliAsync();
                    Check(!fx.State.CliBlocked && !fx.Services.StateStore.Load().CliBlocked && fx.State.Blocked == desktop &&
                        fx.Helper.Commands.Contains("cli-clear-block") && !fx.Helper.Commands.Contains("clear-block"),
                        "恢复 CLI 不得解除 Desktop 阻断");
                }
                if (desktop)
                {
                    await fx.Coordinator.RecoverAsync();
                    Check(!fx.State.Blocked && fx.Helper.Commands.Contains("clear-block"), "Desktop 可单独恢复");
                }
            }
            await VerifyFailuresAndWaitAsync(Check);
        });
    }

    private static async Task VerifyFailuresAndWaitAsync(Action<bool, string> check)
    {
        await using (var fx = new Fixture())
        {
            fx.Services.ConfigStore.Save(Config.WithCliScope(GatewayCliScope.T3Only));
            fx.Coordinator.SyncExternalConfigIfChanged();
            fx.Next = () => Report(cliFails: true);
            await fx.Coordinator.StartAsync();
            check(fx.Helper.Commands.Contains("cli-block-t3") && !fx.Helper.Commands.Contains("cli-block") &&
                fx.State.CliBlocked && !fx.State.Blocked, "T3 防护不向旧助手发送全局 CLI 阻断命令");
        }
        await using (var fx = new Fixture())
        {
            fx.DesktopRunning = false;
            fx.Helper.FailCommand = "cli-block";
            fx.Next = () => throw new OperationCanceledException();
            await fx.Coordinator.StartAsync();
            check(fx.State.CliTrip is { Unconfirmed: true } && fx.Fallback.SequenceEqual([Cli]) &&
                !fx.State.Blocked && fx.Services.StateStore.Load().CliBlockUnconfirmed,
                "首次超时且助手失联，只在本地终止已核实的 CLI");
            fx.CliRunning = false;
            fx.Helper.FailCommand = null;
            fx.Next = () => Report();
            await fx.Coordinator.RunCheckAsync(false);
            check(fx.State.CliTrip is { Unconfirmed: false } && fx.Helper.Commands.Count(c => c == "cli-block") == 2,
                "助手恢复后应补齐未确认的 CLI 锁");
            fx.Helper.FailCommand = "cli-clear-block";
            await fx.Coordinator.ChangeGatewayCliAsync(false);
            check(fx.State.Config.ProtectCli && fx.State.CliBlocked, "未能清理阻断时不得遗留无人管理的 CLI 规则");
            fx.Helper.FailCommand = null;
            await fx.Coordinator.ChangeGatewayCliAsync(false);
            check(!fx.State.Config.ProtectCli && !fx.State.CliBlocked && fx.State.Presented?.Cli is null, "关闭接入会清理 CLI 锁和旧报告");
        }
        await using (var fx = new Fixture())
        {
            fx.Next = () => Report(false, true);
            await fx.Coordinator.StartAsync();
            var first = fx.State.CliTrip;
            fx.Helper.Clear();
            fx.Next = () => Report();
            await fx.Coordinator.RunCheckAsync(false);
            check(fx.Helper.Commands.SequenceEqual(["cli-block"]) && fx.State.CliTrip == first, "阻断后重启 CLI 仍会被断开且保留首个原因");
            fx.CliRunning = false;
            fx.Helper.OnCommand = command =>
            {
                if (command == "cli-clear-block") fx.Services.ConfigStore.Save(Config with { BlockOnWarning = true });
            };
            await fx.Coordinator.RecoverCliAsync();
            check(fx.State.CliBlocked && fx.Helper.Commands.Last() == "cli-block" && !fx.State.Blocked,
                "恢复期间配置改变须重新阻断原来的一端");
        }
        await using (var fx = new Fixture())
        {
            fx.Next = () => Report(cliFails: true);
            await fx.Coordinator.StartAsync();
            fx.DesktopRunning = fx.CliRunning = false;
            // The relay still refuses the CLI during the check before the recovery. The check after it fails.
            fx.Next = () => Report() is var report && report.Cli is { } cli
                ? report with { Cli = cli with { Network = cli.Network with { CliRelayBlocked = true } } } : report;
            fx.Helper.OnCommand = command =>
            {
                if (command == "cli-clear-block") fx.Next = () => throw new IOException("模拟复检失败");
            };
            await fx.Coordinator.RecoverCliAsync();
            check(!fx.State.CliBlocked && !fx.Services.StateStore.Load().CliBlocked,
                "恢复后复检失败，不得按旧报告重新显示 CLI 阻断");
        }
        await using (var fx = new Fixture())
        {
            fx.Next = () => Report(true, true);
            await fx.Coordinator.StartAsync();
            fx.Helper.Clear();
            await fx.Coordinator.ExitAsync();
            check(fx.Helper.Commands.Contains("clear-block") && fx.Helper.Commands.Contains("cli-clear-block") &&
                fx.Services.StateStore.Load() is { Blocked: false, CliBlocked: false }, "退出程序须解除两端的阻断");
        }

        static ClaudeDamnReport Pause(bool cliBad = false)
        {
            var paused = BlockDecisionTests.GatewayPaused(Network(), DateTimeOffset.UtcNow, Desktop);
            return paused with { Cli = paused with { ProtectedProcesses = [Cli], Checks = [.. paused.Checks, Connections(cliBad)] } };
        }
        await using (var fx = new Fixture())
        {
            fx.Next = () => Pause();
            await fx.Coordinator.StartAsync();
            check(fx.State.GatewayWaiting && !fx.State.CliBlocked && !fx.State.Blocked, "同一个暂停窗口保护两端");
            await fx.Coordinator.LaunchT3CodeAsync();
            check(fx.Launches == 0, "等待期间禁止启动 T3 Code");
            fx.Next = () => Pause(true);
            await fx.Coordinator.RunCheckAsync(false);
            check(fx.State.GatewayWaiting && fx.State.CliBlocked && !fx.State.Blocked, "等待期间一侧发生硬故障立即断开该侧");
            fx.Next = () => Report();
            fx.CliRunning = false;
            await fx.Coordinator.RunCheckAsync(false);
            check(!fx.State.GatewayWaiting && !fx.State.Blocked && fx.State.CliBlocked, "网关恢复只能取消等待，不能自动清除 CLI 阻断");
        }
        await using (var fx = new Fixture(TimeSpan.FromMilliseconds(180)))
        {
            fx.DesktopRunning = false;
            fx.Next = () => Pause();
            await fx.Coordinator.StartAsync();
            for (var i = 0; !fx.State.CliBlocked && i < 80; ++i) await Task.Delay(40);
            check(fx.State.CliBlocked && !fx.State.Blocked && !fx.State.GatewayWaiting, "只有 CLI 在用时宽限到期也必须执行复检并断开");
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("dual-guard-");
        internal bool DesktopRunning = true, CliRunning = true;
        internal int Launches;
        internal readonly List<ProcessInfo> Fallback = [];
        internal Func<ClaudeDamnReport> Next = () => Report();
        internal readonly ProtectionCoordinatorTests.FakeHelper Helper = new();
        internal readonly CoordinatorServices Services;
        internal readonly ProtectionCoordinator Coordinator;
        internal AppState State => Coordinator.State;
        internal Fixture(TimeSpan? grace = null)
        {
            var checks = new ProtectionCoordinatorTests.FakeChecks { Always = (_, _, _) => Task.FromResult(Next()) };
            Services = ProtectionCoordinatorTests.FakeServices(_folder.FullName, Helper, checks,
                findProcesses: () => DesktopRunning ? [Desktop] : [], findCliProcesses: () => CliRunning ? [Cli] : [],
                gatewayGrace: grace, startT3: _ => Launches++, terminate: p => { Fallback.Add(p); return true; });
            Services.ConfigStore.Save(Config);
            Coordinator = new ProtectionCoordinator(new ProtectionCoordinatorTests.SilentPrompt(), Dispatcher.CurrentDispatcher, Services);
        }
        public async ValueTask DisposeAsync()
        {
            try { await Coordinator.ExitAsync(); }
            finally { Coordinator.Dispose(); _folder.Delete(true); }
        }
    }
}
