namespace ClaudeDamn.Core;

// Exercise the production check engine and both gates without calling any enforcement API.
public static class DisconnectTest
{
    private sealed class Scenario(NetworkSnapshot snapshot) : IEnvironmentProbe, IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => [new(1, 0, "Claude", "", "")];
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken cancellationToken) => Task.FromResult(snapshot);
    }

    public static async Task<(bool Success, string Text)> RunAsync(CancellationToken token)
    {
        var config = new ClaudeDamnConfig(WfpStrictEnabled: true, TcpOnlyEnabled: true, AllowOptionalFailures: true);
        var baseline = new NetworkSnapshot("Test", "", "", "", "192.0.2.1", "US", "", "", [], [], [],
            false, new Dictionary<string, string>(), FirewallPolicyEffective: true, WfpPolicyState: "active", TcpOnlyState: "active",
            DestinationRoutes: [new("192.0.2.1", 1, 1, true)],
            Observations: new Dictionary<string, CollectionObservation>
            {
                [ClaudeDamnCheckIds.DefaultRoute] = new(true, DateTimeOffset.UtcNow)
            });
        var cases = new (string Label, string Id, NetworkSnapshot Network)[]
        {
            ("代理进程退出", ClaudeDamnCheckIds.ProxyClient, baseline with { ProxyClientAlive = false }),
            ("TUN 消失", ClaudeDamnCheckIds.VpnAdapter, baseline with { AdapterName = "" }),
            ("路由回落到物理网卡", ClaudeDamnCheckIds.DefaultRoute, baseline with
                { DestinationRoutes = [new("192.0.2.1", 2, 1, true)] }),
            ("WFP 锁失效", ClaudeDamnCheckIds.WfpPolicy, baseline with { WfpPolicyState = "off" }),
            ("UDP 阻断失效", ClaudeDamnCheckIds.TcpOnlyPolicy, baseline with { TcpOnlyState = "off" }),
            ("代理链 DIRECT", ClaudeDamnCheckIds.LiveRoutes, baseline with
                { LiveRoutes = new(1, 0, 1, 0, 0, 0, 0, false) })
        };
        var lines = new List<string> { "断线模拟 · 仅验证保护决策，不切换网络、不执行阻断、不验证内核丢包" };
        var success = true;
        foreach (var (label, id, network) in cases)
        {
            var scenario = new Scenario(network);
            var result = await new ClaudeDamnCheckEngine(scenario, scenario).RunAsync(config, false, token);
            // Isolate the injected fault so unrelated missing observations cannot make the test pass.
            var report = result with { Checks = result.Checks.Where(c => c.Id == id).ToArray() };
            var passed = report.BlockingFailures.Count == 1 &&
                !ProtectionPolicyEvaluator.EvaluateLaunchGate(report with { ProtectedProcesses = [] }, false, false).Allowed &&
                ProtectionPolicyEvaluator.Evaluate(report, false, false).Action == ProtectionAction.ApplyBlockAndTerminate &&
                ProtectionPolicyEvaluator.Evaluate(report, true, false, true).Action == ProtectionAction.EnforceExistingBlockTerminateOnly &&
                ProtectionPolicyEvaluator.Evaluate(report with { ProtectedProcesses = [] }, true, false, true).Action == ProtectionAction.StayBlocked;
            success &= passed;
            lines.Add($"{(passed ? "通过" : "失败")} · {label}");
        }
        return (success, string.Join(Environment.NewLine, lines));
    }
}
