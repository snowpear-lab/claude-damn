using System.IO;
using System.Windows.Threading;
using ClaudeDamn.App;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;

/// <summary>Drives ProtectionCoordinator with a fake helper and fake check runner, on a real dispatcher thread.</summary>
internal static class ProtectionCoordinatorTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        var healthy = await new ExtendedFakeProbe().CaptureNetworkAsync(
            new ClaudeDamnConfig(), Array.Empty<ProcessInfo>(), true, CancellationToken.None);
        healthy = healthy with
        {
            HelperAlive = true,
            ProxyPathSkipped = false,
            LocalPolicyPending = false,
            ContextChanged = false,
            ExitWindowsTimezone = "China Standard Time",
            CurrentWindowsTimezone = "China Standard Time"
        };

        var pipe = new FakeHelper();
        var disconnected = new HelperCallResult(false, "broken pipe", null, TransportFailure: true);
        var verified = new HelperCallResult(true, "verified", "active");
        foreach (var first in new[] { disconnected, new HelperCallResult(false, "denied", null), verified with { WfpState = "off" } })
        {
            pipe.Clear();
            pipe.Reads.Enqueue(first);
            if (first.TransportFailure) pipe.Reads.Enqueue(verified);
            var reply = await ProtectionCoordinator.ReadHelperStatusAsync(pipe, "adapter", false, default);
            if (reply != (first.TransportFailure ? verified : first) || pipe.Commands.Count != (first.TransportFailure ? 2 : 1))
                failures.Add("仅在助手管道通信中断时复核一次，不得覆盖策略拒绝或 WFP 关闭");
        }
        pipe.Clear();
        pipe.Reads.Enqueue(disconnected);
        pipe.Reads.Enqueue(disconnected);
        if ((await ProtectionCoordinator.ReadHelperStatusAsync(pipe, "adapter", false, default)).Success || pipe.Commands.Count != 2)
            failures.Add("助手持续离线仍必须拒绝放行");
        foreach (var next in new[] { verified, disconnected, verified with { WfpState = "off" } })
        {
            pipe.Clear();
            pipe.Reads.Enqueue(disconnected);
            pipe.Reads.Enqueue(next);
            var result = await ProtectionCoordinator.ReadHelperStatusAsync(pipe, "", false, default, independent: true);
            if (result != next || !pipe.Commands.SequenceEqual(["status", "gateway-status-retry"]))
                failures.Add("独立网关通信失败只允许一次暂停复核，不能覆盖新的失败结果");
        }
        pipe.Clear();
        pipe.Reads.Enqueue(verified with { WfpState = "off" });
        if ((await ProtectionCoordinator.ReadHelperStatusAsync(pipe, "", false, default, independent: true)).WfpState != "off" ||
            !pipe.Commands.SequenceEqual(["status"]))
            failures.Add("独立网关不得重试已确认的 WFP 失效");
        await OnDispatcherAsync(() => BlockOnFailureAsync(healthy, failures));
        await OnDispatcherAsync(() => PausedGatewayWaitsAsync(healthy, failures));
        await OnDispatcherAsync(() => TimeoutMarksStaleAndReevaluatesAsync(healthy, failures));
        await OnDispatcherAsync(() => FailureUsesCurrentProcessesAsync(healthy, failures));
        await OnDispatcherAsync(() => NetworkChangeCancelsCycleAsync(healthy, failures));
        await OnDispatcherAsync(() => ExitRestoresTimezoneAndPolicyAsync(healthy, failures));
    }

    private static readonly ProcessInfo Claude = new(990_001, 4, "Claude.exe", @"C:\Users\test\AppData\Local\AnthropicClaude\app\Claude.exe", "S-1-5-21-1");

    private static CheckResult Check(string id, CheckStatus status, bool blocking = true) =>
        new(id, id, status, blocking, $"{id} detail", new Dictionary<string, string>());

    private static ClaudeDamnReport Report(NetworkSnapshot network, CheckStatus vpn, params ProcessInfo[] processes) =>
        new(DateTimeOffset.UtcNow,
            new[] { Check(ClaudeDamnCheckIds.VpnAdapter, vpn), Check(ClaudeDamnCheckIds.Dns, CheckStatus.Ok) },
            network,
            processes);

    // Blocking failure with Claude running → apply-block, then terminate-tree, Trip set and persisted.
    private static async Task BlockOnFailureAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        var running = false;
        await using var fx = new Fixture(() => running ? [Claude] : []);
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Fail, Claude)));
        await fx.Coordinator.StartAsync();
        if (fx.Coordinator.State.Blocked || fx.Helper.Commands.Contains("apply-block"))
            failures.Add("完整检测期间 Claude 已退出，不应因旧进程记录触发阻断");
        running = true;
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Fail)));
        await fx.Coordinator.RunCheckAsync(false);

        var commands = fx.Helper.Commands;
        var block = commands.IndexOf("apply-block");
        var terminate = commands.IndexOf("terminate-tree");
        if (block < 0 || terminate < block)
            failures.Add($"阻断项失败且 Claude 运行时应先 apply-block 再 terminate-tree，实际：{string.Join(",", commands)}");
        if (fx.Coordinator.State.Trip is null || !fx.Coordinator.State.Blocked)
            failures.Add("阻断后 AppState.Trip 必须被设置");
        if (!fx.StateStore.Load().Blocked)
            failures.Add("阻断状态必须写入 state 文件");
        if (fx.Coordinator.State.Badge?.Label != "已阻断")
            failures.Add($"阻断后状态徽标应为「已阻断」，实际：{fx.Coordinator.State.Badge?.Label}");
        var original = fx.Coordinator.State.Trip;
        fx.Helper.Clear();
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok, Claude)));
        await fx.Coordinator.RunCheckAsync(false);
        if (!fx.Helper.Commands.Contains("terminate-tree") || fx.Helper.Commands.Contains("clear-block") ||
            fx.Coordinator.State.Trip != original)
            failures.Add("手动解除前重新启动须继续执行阻断并保留最初原因");
    }

    // An upstream outage keeps Claude open until the deadline. Recovery cancels it, any other failure ends it at once.
    private static async Task PausedGatewayWaitsAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        Task<ClaudeDamnReport> Paused() => Task.FromResult(BlockDecisionTests.GatewayPaused(healthy, DateTimeOffset.UtcNow, Claude));
        async Task<Fixture> StartAsync(TimeSpan grace)
        {
            var fx = new Fixture(() => [Claude], grace);
            new ClaudeDamnConfigStore(fx.ConfigPath).Save(new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true));
            fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok, Claude)));
            await fx.Coordinator.StartAsync();
            fx.Checks.Next((_, _, _) => Paused());
            await fx.Coordinator.RunCheckAsync(false);
            if (fx.Coordinator.State.Blocked || fx.Helper.Commands.Contains("terminate-tree") ||
                !fx.Coordinator.State.StatusLine.Contains("等待恢复"))
                failures.Add($"上游短暂中断时应先等待恢复，状态：{fx.Coordinator.State.StatusLine}");
            return fx;
        }

        await using (var fx = await StartAsync(TimeSpan.FromMinutes(1)))
        {
            fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok, Claude)));
            await fx.Coordinator.RunCheckAsync(false);
            var log = File.ReadAllText(fx.LogPath);
            if (fx.Coordinator.State.Blocked || !log.Contains("action=gateway-hold status=waiting") ||
                !log.Contains("action=gateway-hold status=recovered"))
                failures.Add("网关在等待期内恢复时不应结束 Claude，并应记录等待和恢复");
            fx.Checks.Next((_, _, _) => Paused());
            fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Fail, Claude)));
            await fx.Coordinator.RunCheckAsync(false);
            await fx.Coordinator.RunCheckAsync(false);
            if (!fx.Coordinator.State.Blocked || !fx.Helper.Commands.Contains("terminate-tree"))
                failures.Add("等待期间出现其他阻断项必须立即阻断");
        }

        await using (var fx = await StartAsync(TimeSpan.FromMilliseconds(300)))
        {
            fx.Checks.Always = (_, _, _) => Paused();
            // No further check is requested here: the deadline has to bring its own.
            for (var tries = 0; tries < 100 && !fx.Coordinator.State.Blocked; tries++) await Task.Delay(50);
            if (!fx.Coordinator.State.Blocked || !fx.Helper.Commands.Contains("apply-block") || !fx.Helper.Commands.Contains("terminate-tree"))
                failures.Add("超过等待时间仍未恢复必须阻断并结束 Claude");
        }
    }

    // A timed-out cycle marks the last evidence stale and re-evaluates it; with Claude running that blocks.
    private static async Task TimeoutMarksStaleAndReevaluatesAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        await using var fx = new Fixture(() => [Claude]);
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok, Claude)));
        fx.Checks.Next((_, _, _) => Task.FromException<ClaudeDamnReport>(new OperationCanceledException()));
        await fx.Coordinator.StartAsync();
        if (fx.Coordinator.State.Trip is not null || fx.Helper.Commands.Contains("apply-block"))
        {
            failures.Add("全部通过时不得阻断");
            return;
        }

        await fx.Coordinator.RunCheckAsync(false);
        var report = fx.Coordinator.LastReport;
        if (report is null || !report.Checks.All(c => c.IsCached && c.Detail.StartsWith("本轮检查超时", StringComparison.Ordinal)))
            failures.Add("检查超时后旧证据必须标为过期（超时）");
        if (report?.Network.LastCycleTimedOut != true)
            failures.Add("检查超时后报告需记录 LastCycleTimedOut");
        if (fx.Coordinator.State.Trip is null || !fx.Helper.Commands.Contains("apply-block"))
            failures.Add("超时导致证据未验证且 Claude 运行时必须重新评估并阻断");
        if (fx.Coordinator.State.Trip?.Reason.Contains("超时", StringComparison.Ordinal) != true)
            failures.Add("超时阻断原因应写明检查超时");
    }

    private static async Task FailureUsesCurrentProcessesAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        foreach (var running in new[] { true, false })
        foreach (var first in new[] { true, false })
        foreach (var timedOut in new[] { true, false })
        {
            await using var fx = new Fixture(() => running ? [Claude] : []);
            if (!first) fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok, running ? [] : [Claude])));
            fx.Checks.Next((_, _, _) => Task.FromException<ClaudeDamnReport>(
                timedOut ? new OperationCanceledException() : new IOException("synthetic")));
            await fx.Coordinator.StartAsync();
            if (!first) await fx.Coordinator.RunCheckAsync(false);
            if (fx.Helper.Commands.Contains("apply-block") != running ||
                fx.Helper.Commands.Contains("terminate-tree") != running || fx.Coordinator.State.Blocked != running)
                failures.Add($"采集失败应按当前进程决定阻断，运行={running}，首次={first}，超时={timedOut}");
        }
    }

    // A network change during a cycle cancels it, drops its result and marks the old evidence stale.
    private static async Task NetworkChangeCancelsCycleAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        await using var fx = new Fixture();
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(healthy, CheckStatus.Ok)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        fx.Checks.Next(async (_, _, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }

            return Report(healthy, CheckStatus.Ok);
        });
        await fx.Coordinator.StartAsync();

        var cycle = fx.Coordinator.RunCheckAsync(false);
        await entered.Task;
        fx.Coordinator.SimulateNetworkChange(NetworkEventKind.Address);
        var result = await cycle.WaitAsync(TimeSpan.FromSeconds(5));

        if (!cancelled)
            failures.Add("网络变化必须取消正在进行的检查轮次");
        if (result is not null)
            failures.Add("网络变化前开始的检查结果不得被采用");
        if (fx.Coordinator.LastReport?.Checks.All(c => c.IsCached && c.Detail.StartsWith("本轮采集失败", StringComparison.Ordinal)) != true)
            failures.Add("网络变化后上轮证据必须标为失效");
        if (fx.Coordinator.State.StatusLine.Contains("已失效", StringComparison.Ordinal) != true)
            failures.Add($"网络变化后状态行应说明结果已失效，实际：{fx.Coordinator.State.StatusLine}");
    }

    // Exit restores the timezone the app changed, clears the block and removes WFP, then approves the exit.
    private static async Task ExitRestoresTimezoneAndPolicyAsync(NetworkSnapshot healthy, ICollection<string> failures)
    {
        await using var fx = new Fixture();
        var foreign = healthy with { ExitWindowsTimezone = "Pacific Standard Time" };
        fx.Checks.Next((_, _, _) => Task.FromResult(Report(foreign, CheckStatus.Ok)));
        await fx.Coordinator.StartAsync();

        var applied = fx.Helper.Calls.FirstOrDefault(c => c.Command == "apply-timezone");
        if (applied.TimezoneId != "Pacific Standard Time")
            failures.Add("完整检查后应把系统时区切到出口时区");
        var saved = fx.StateStore.Load();
        if (!saved.TimezoneOverrideActive || saved.OriginalWindowsTimezone != "China Standard Time")
            failures.Add("切换时区前必须记录原时区");

        var approved = false;
        fx.Coordinator.ExitApproved += () => approved = true;
        fx.Helper.Clear();
        await fx.Coordinator.ExitAsync();

        var restore = fx.Helper.Calls.FirstOrDefault(c => c.Command == "restore-timezone");
        if (restore.TimezoneId != "China Standard Time")
            failures.Add($"退出时必须恢复原时区，实际调用：{string.Join(",", fx.Helper.Commands)}");
        if (!fx.Helper.Commands.Contains("clear-block") || !fx.Helper.Commands.Contains("wfp-disable"))
            failures.Add($"退出时必须解除阻断并移除 WFP，实际调用：{string.Join(",", fx.Helper.Commands)}");
        if (!approved || !fx.Coordinator.ExitAllowed)
            failures.Add("退出清理成功后必须批准退出");
        if (fx.StateStore.Load().TimezoneOverrideActive)
            failures.Add("恢复时区后 state 中的时区覆盖标记必须清除");
    }

    internal static async Task OnDispatcherAsync(Func<Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await body();
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>Coordinator services that touch nothing outside <paramref name="folder"/>.</summary>
    internal static CoordinatorServices FakeServices(string folder, FakeHelper helper, FakeChecks checks,
        ClaudeDamnStateStore? stateStore = null, IGatewaySetup? gateway = null,
        Func<IReadOnlyList<ProcessInfo>>? findProcesses = null, TimeSpan? gatewayGrace = null,
        Func<IReadOnlyList<ProcessInfo>>? findCliProcesses = null, Action<string>? startT3 = null,
        Func<bool, IReadOnlyList<string>>? missingT3Proxies = null, Func<ProcessInfo, bool>? terminate = null,
        Action<bool, bool>? configureT3 = null, Func<Task>? prepareT3 = null, Func<bool>? usesLocalApi = null,
        Func<IReadOnlyList<string>>? findCli = null, Func<IReadOnlyList<T3Account>>? signedOutT3 = null,
        Func<T3Account, Task>? signInT3 = null) => new()
    {
        GatewayGrace = gatewayGrace ?? TimeSpan.FromSeconds(20),
        Helper = helper,
        Gateway = gateway ?? new IndependentGatewayTests.FakeSetup(),
        CreateCheckRunner = _ => checks,
        ConfigStore = new ClaudeDamnConfigStore(Path.Combine(folder, "config.json")),
        StateStore = stateStore ?? new ClaudeDamnStateStore(Path.Combine(folder, "state.json")),
        Logger = new ClaudeDamnLogger(Path.Combine(folder, "audit.log")),
        Accounts = new AccountSlotManager(Path.Combine(folder, "accounts-home"), Path.Combine(folder, "claude-data"),
            stopClaudeOverride: () => true, startClaudeOverride: () => true, stopCliOverride: () => true),
        FindClaudeProcesses = findProcesses ?? (() => Array.Empty<ProcessInfo>()),
        FindCliProcesses = findCliProcesses ?? (() => []),
        FindClaudeCli = findCli ?? (() => [@"C:\Test\bin\claude.exe"]),
        FindT3Code = () => @"C:\Test\T3 Code (Beta).exe",
        MissingT3Proxies = (_, dedicated) => missingT3Proxies?.Invoke(dedicated) ?? [],
        UsesLocalApi = usesLocalApi ?? (() => false),
        PrepareT3Copy = prepareT3 ?? (() => throw new InvalidOperationException("Unexpected T3 copy")),
        ConfigureT3Code = configureT3 ?? ((_, _) => throw new InvalidOperationException("Unexpected T3 setup")),
        FindSignedOutT3 = (_, _) => Task.FromResult(signedOutT3?.Invoke() ?? []),
        SignInT3 = (account, _, _) => signInT3?.Invoke(account) ?? throw new InvalidOperationException("Unexpected T3 sign-in"),
        StartT3Code = startT3 ?? (_ => throw new InvalidOperationException("Unexpected T3 launch")),
        TerminateOwned = terminate ?? (_ => false),
        WatchSystem = false,
        CheckUpdatesOnStart = false
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("cdg-coordinator-");

        public string ConfigPath => Path.Combine(_folder.FullName, "config.json");
        public string LogPath => Path.Combine(_folder.FullName, "audit.log");

        public Fixture(Func<IReadOnlyList<ProcessInfo>>? findProcesses = null, TimeSpan? gatewayGrace = null)
        {
            StateStore = new ClaudeDamnStateStore(Path.Combine(_folder.FullName, "state.json"));
            Coordinator = new ProtectionCoordinator(new SilentPrompt(), Dispatcher.CurrentDispatcher,
                FakeServices(_folder.FullName, Helper, Checks, StateStore, findProcesses: findProcesses, gatewayGrace: gatewayGrace));
        }

        public FakeHelper Helper { get; } = new();
        public FakeChecks Checks { get; } = new();
        public ClaudeDamnStateStore StateStore { get; }
        public ProtectionCoordinator Coordinator { get; }

        public async ValueTask DisposeAsync()
        {
            // The normal exit path drains the background network history writer.
            try { await Coordinator.ExitAsync(); }
            finally { Coordinator.Dispose(); }
            _folder.Delete(true);
        }
    }

    internal sealed class FakeHelper : IHelperChannel
    {
        private readonly List<(string Command, string? TimezoneId)> _calls = new();

        public IReadOnlyList<(string Command, string? TimezoneId)> Calls => _calls;
        public List<string> Commands => _calls.Select(c => c.Command).ToList();
        public Queue<HelperCallResult> Reads { get; } = new();
        public string? FailCommand { get; set; }
        public Action<string>? OnCommand { get; set; }
        public void Clear() => _calls.Clear();

        public Task<HelperCallResult> SendAsync(string command, ClaudeDamnReport? report, string? timezoneId = null,
            string? adapterGuid = null, bool allowLoopback = false, IReadOnlyList<string>? adapterNames = null,
            int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            _calls.Add((command, timezoneId));
            OnCommand?.Invoke(command);
            if (command is "status" or "gateway-status-retry" && Reads.TryDequeue(out var reply)) return Task.FromResult(reply);
            if (command == FailCommand) return Task.FromResult(new HelperCallResult(false, "模拟助手失败", "unknown"));
            return Task.FromResult(new HelperCallResult(true, "ok", "off"));
        }

        public HelperCallResult Status { get; set; } = new(true, "ok", "off", SupportsGatewayMonitoring: true);
        public Task<HelperCallResult> EnsureStartedAsync() => Task.FromResult(Status);
    }

    internal sealed class FakeChecks : ICheckRunner
    {
        private readonly Queue<Func<ClaudeDamnConfig, bool, CancellationToken, Task<ClaudeDamnReport>>> _next = new();

        public void Next(Func<ClaudeDamnConfig, bool, CancellationToken, Task<ClaudeDamnReport>> run) => _next.Enqueue(run);

        /// <summary>Answers every round once the queue is empty. Null: an unexpected round fails.</summary>
        public Func<ClaudeDamnConfig, bool, CancellationToken, Task<ClaudeDamnReport>>? Always { get; set; }

        public Task<ClaudeDamnReport> RunAsync(ClaudeDamnConfig config, bool full, CancellationToken cancellationToken) =>
            _next.Count > 0
                ? _next.Dequeue()(config, full, cancellationToken)
                : Always?.Invoke(config, full, cancellationToken) ?? throw new InvalidOperationException("测试未准备下一轮检查结果");

        public Task<ClaudeDamnReport> RunSingleCheckAsync(ClaudeDamnReport previous, string checkId, ClaudeDamnConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(previous);

        public Task<RegionAdaptProbeResult> ProbeRegionForAdaptAsync(ClaudeDamnConfig config, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    internal sealed class SilentPrompt : IUserPrompt
    {
        public void ShowMainWindow()
        {
        }

        public void Alert(string title, string message, bool warning = true)
        {
        }

        public bool Confirm(string title, string message, bool warning = true, string action = "继续") => true;
    }
}
