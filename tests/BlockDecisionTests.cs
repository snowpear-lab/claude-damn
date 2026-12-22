using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

/// <summary>When an unexpected connection or a paused gateway may stop Claude. Synthetic tables only, no sockets.</summary>
internal static class BlockDecisionTests
{
    private const string Sid = "S-1-5-21-test";
    private static readonly ProcessInfo Claude = new(10, 1, "Claude.exe", @"C:\Apps\Claude.exe", Sid);
    private static readonly ProcessInfo Node = new(20, 10, "node.exe", @"C:\Tools\node.exe", Sid);
    private static readonly ProcessInfo Browser = new(30, 10, "chrome.exe", @"C:\Tools\chrome.exe", Sid);
    private static readonly ProcessInfo[] Tree = [Claude, Node, Browser];
    private static readonly RawProcessEntry[] Running =
        [new(10, 1, "Claude.exe"), new(20, 10, "node.exe"), new(30, 10, "chrome.exe"), new(31, 30, "chrome.exe"), new(90, 4, "verge-mihomo.exe")];

    private static TransportEndpoint Local(int pid, int from, int to, string address = "127.0.0.1") =>
        new(pid, "TCP", address, from, address, to);

    public static async Task RunAsync(ICollection<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("阻断判定：" + message); }
        VerifyPairs(Check);
        VerifyPeers(Check);
        await VerifyRecheckAsync(Check);
        await VerifyLogAsync(Check);
        VerifyGatewayWait(Check);
    }

    private static void VerifyPairs(Action<bool, string> check)
    {
        (string, string) Inspect(int pid) => Tree.Where(p => p.ProcessId == pid).Select(p => (p.Path, p.UserSid)).FirstOrDefault();
        IReadOnlyList<TransportEndpoint> Left(IReadOnlyList<ProcessInfo> tree, params TransportEndpoint[] rows) =>
            WindowsEnvironmentProbe.WithoutInternalPairs(rows, tree, Inspect);
        var client = Local(30, 50001, 8787);
        var server = Local(20, 8787, 50001);
        var outbound = new TransportEndpoint(20, "TCP", "192.168.1.5", 50002, "203.0.113.7", 443);
        check(Left(Tree, client, server).Count == 0 &&
            Left(Tree, client with { LocalAddress = "::1", RemoteAddress = "::1" }, server with { LocalAddress = "::1", RemoteAddress = "::1" }).Count == 0,
            "Claude 进程树内两个程序的本机连接应视为内部通信");
        check(Left(Tree, client, server, outbound).SequenceEqual([outbound]), "内部服务自己直连外网仍须列为异常");
        check(Left([Claude, Browser], client, server).Count == 2 &&
            Left([Claude, Browser, Node with { Path = @"C:\Other\node.exe" }], client, server).Count == 2 &&
            Left([Claude, Browser, Node with { UserSid = "other" }], client, server).Count == 2 &&
            Left(Tree, client).Count == 1, "任一端不在进程树内、身份不符或缺少对端时不能放行");
    }

    private static void VerifyPeers(Action<bool, string> check)
    {
        var api = new Table();
        var native = new NativeNetworkEvidence(api);
        var proxied = Local(30, 50001, 7897);
        var closed = Local(30, 50003, 7897);
        var missing = Local(30, 50004, 9999);
        api.Rows = [(90, TcpState.Listen, 7897, 0), (30, TcpState.Established, 50001, 7897),
            (91, TcpState.Established, 7897, 50001), (92, TcpState.TimeWait, 9999, 50004)];
        var peers = native.FindLoopbackPeers([proxied, closed, missing]);
        check(peers.Count == 2 && peers[proxied] == 91 && peers[closed] == 90,
            "对端优先取配对连接，连接已关闭时取该端口的监听程序，查不到时留空");
        check(native.CaptureConnections([Claude, Browser], DateTimeOffset.UtcNow).Tcp.SequenceEqual([proxied]),
            "监听端口和其他进程的连接不能混入 Claude 的连接列表");
        api.Error = 5;
        check(native.FindLoopbackPeers([proxied]).Count == 0, "端点表读取失败时对端按未知处理");

        string Name(int peer, IReadOnlyList<ProcessInfo>? tree = null) => WindowsEnvironmentProbe.WithPeerNames([proxied], tree ?? Tree,
            _ => new Dictionary<TransportEndpoint, int> { [proxied] = peer }, () => Running).Single().PeerName;
        check(Name(90) == "verge-mihomo.exe", "进程树以外的程序应给出名称");
        check(Name(31) == "" && Name(20) == "" && Name(404) == "", "Claude 新启动的子进程、树内进程和已退出的进程都不算外部程序");
        check(Name(31, [Claude with { ProcessId = 30 }]) == "", "父进程在列表中即可认定为 Claude 的子进程");
        var gateway = Local(10, 50005, ClaudeDamnConfig.IndependentPort);
        var outbound = proxied with { RemoteAddress = "203.0.113.7" };
        check(WindowsEnvironmentProbe.WithPeerNames([gateway, outbound], Tree, _ => throw new InvalidOperationException(),
            () => throw new InvalidOperationException()).SequenceEqual([gateway, outbound]), "网关入口和外网连接不需要查询对端");
    }

    private static readonly ClaudeDamnConfig Config = new(IndependentGatewayEnabled: true, WfpStrictEnabled: true);

    private static NetworkSnapshot Network(params TransportEndpoint[] tcp)
    {
        var now = new FakeClock().UtcNow;
        return new("", "", "127.0.0.1", "", "1.1.1.1", "US", "", "", [], [], [], false, new Dictionary<string, string>(),
            FirewallPolicyEffective: true, WfpPolicyState: "active", TcpEndpoints: tcp,
            Observations: new Dictionary<string, CollectionObservation> { [ClaudeDamnCheckIds.ActiveConnections] = new(true, now) },
            IndependentGateway: new(true, "ok", "1.1.1.1", "US", Guid.NewGuid(), CheckedAt: now));
    }

    private static async Task<(CheckResult Connections, int Samples, ClaudeDamnReport Report)> JudgeAsync(
        TransportEndpoint first, params Func<ConnectionTableEvidence>[] later)
    {
        var probe = new Probe(Network(first), later);
        var report = await new ClaudeDamnCheckEngine(probe, new Inspector(), new FakeClock())
            { ConnectionRecheckDelay = TimeSpan.FromMilliseconds(1) }.RunAsync(Config, false, CancellationToken.None);
        return (report.Checks.Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections), probe.Samples, report);
    }

    private static async Task VerifyRecheckAsync(Action<bool, string> check)
    {
        static ConnectionTableEvidence Sample(params TransportEndpoint[] tcp) => new(tcp, [], new(true, new FakeClock().UtcNow));
        var unknown = Local(30, 50001, 8787);
        var clean = await JudgeAsync(unknown, () => Sample());
        check(clean is { Connections.Status: CheckStatus.Ok, Samples: 1 } && clean.Report.ProtectedProcesses.Count == Tree.Length,
            "对端不明的本机连接复查后正常时不应阻断，并改用新的进程列表");
        var second = await JudgeAsync(unknown, () => Sample(unknown), () => Sample());
        check(second is { Connections.Status: CheckStatus.Ok, Samples: 2 }, "第二次复查恢复正常时不应阻断");
        var lasting = await JudgeAsync(unknown, () => Sample(unknown), () => Sample(unknown));
        check(lasting is { Connections: { Status: CheckStatus.Fail, Blocking: true }, Samples: 2 } &&
            lasting.Connections.Detail.Contains("未能核实对端程序"), "复查后仍异常必须阻断，最多复查两次");
        var named = await JudgeAsync(unknown, () => Sample(unknown with { PeerName = "verge-mihomo.exe" }), () => Sample());
        check(named is { Connections.Status: CheckStatus.Fail, Samples: 1 }, "复查时确认对端为外部程序应立即阻断");
        foreach (var direct in new[] { unknown with { RemotePort = 7897, PeerName = "verge-mihomo.exe" },
            unknown with { RemoteAddress = "203.0.113.7", RemotePort = 443 }, unknown with { RemoteAddress = "", RemotePort = 0 } })
            check(await JudgeAsync(direct, () => Sample()) is { Connections.Status: CheckStatus.Fail, Samples: 0 },
                $"外部程序、外网或未知地址不得等待复查：{direct.RemoteAddress}:{direct.RemotePort}");
        check(await JudgeAsync(unknown, () => new([], [], new(false, new FakeClock().UtcNow, "synthetic"))) is
                { Connections.Status: CheckStatus.Fail, Samples: 1 } &&
            await JudgeAsync(unknown, () => throw new InvalidOperationException()) is { Connections.Status: CheckStatus.Fail, Samples: 1 },
            "复查采集失败时保留首次结果并阻断");
    }

    private static async Task VerifyLogAsync(Action<bool, string> check)
    {
        var tcp = new[]
        {
            Local(30, 50001, 7897) with { PeerName = "verge-mihomo.exe" }, Local(30, 50002, 7897) with { PeerName = "verge-mihomo.exe" },
            new TransportEndpoint(20, "TCP", "192.168.1.5", 50003, "203.0.113.7", 443), Local(404, 50004, 8787) with { PeerName = "测试 a>b.exe" }
        };
        var report = await new ClaudeDamnCheckEngine(new Probe(Network(tcp)), new Inspector(), new FakeClock())
            .RunAsync(Config, false, CancellationToken.None);
        var connections = report.Checks.Single(c => c.Id == ClaudeDamnCheckIds.ActiveConnections);
        check(connections.Detail.Contains("chrome.exe（PID 30） → 127.0.0.1 · TCP 7897") && connections.Detail.Contains("对端为 verge-mihomo.exe"),
            "异常明细应写明对端程序");
        var log = new ClaudeDamnLogger(Path.GetTempFileName());
        try
        {
            log.LogAction("trip-block", "blocked", 0, [connections]);
            log.LogAction("trip-block", "blocked", 0, [connections with { Evidence = new Dictionary<string, string>
                { ["unexpected_count"] = "1", ["unexpected_sources"] = @"C:\Users\test\a.exe>local:1" } }]);
            var lines = log.ReadSanitizedTail();
            check(lines.Count == 2 && lines[0].EndsWith(
                    " tcp-source=chrome.exe>local:7897(verge-mihomo.exe),node.exe>remote:443,unknown>local:8787(___a_b.exe)", StringComparison.Ordinal) &&
                !lines[0].Contains("203.0.113.7") && !lines[0].Contains("127.0.0.1"),
                $"日志应记录去重后的程序名和目标端口，不含地址、PID 和路径：{lines.FirstOrDefault()}");
            check(lines[^1].Contains("tcp-unexpected=1") && !lines[^1].Contains("tcp-source") && !lines[^1].Contains("test"),
                "格式不符的来源不得写入日志，也不能丢失整行");
        }
        finally { File.Delete(log.LogPath); }
    }

    private static void VerifyGatewayWait(Action<bool, string> check)
    {
        var now = DateTimeOffset.UtcNow;
        var paused = GatewayPaused(Network(), now);
        bool Wait(ClaudeDamnReport report, ClaudeDamnConfig? config = null) =>
            ProtectionPolicyEvaluator.CanWaitForGateway(config ?? Config, report, now);
        check(Wait(paused), "上游网络中断且其他防护正常时允许短暂等待");
        ClaudeDamnReport With(Func<NetworkSnapshot, NetworkSnapshot> change) => paused with { Network = change(paused.Network) };
        ClaudeDamnReport Health(Func<GatewayHealth, GatewayHealth> change) =>
            With(n => n with { IndependentGateway = change(n.IndependentGateway!) });
        check(!Wait(With(n => n with { WfpPolicyState = "off" })) && !Wait(With(n => n with { HelperAlive = false })) &&
            !Wait(With(n => n with { FirewallApiOk = false })) && !Wait(With(n => n with { FirewallPolicyEffective = null })) &&
            !Wait(With(n => n with { IndependentGateway = null })), "助手、WFP 或防火墙未确认时不得等待");
        check(!Wait(Health(h => h with { Recoverable = false })) && !Wait(Health(h => h with { Ip = "1.1.1.1" })) &&
            !Wait(Health(h => h with { CheckedAt = null })) && !Wait(Health(h => h with { CheckedAt = now.AddSeconds(-46) })),
            "策略不符、出口已知但被拒绝或结果过期时不得等待");
        check(!Wait(paused with { Checks = [.. paused.Checks, new(ClaudeDamnCheckIds.ActiveConnections, "", CheckStatus.Fail, true, "",
                new Dictionary<string, string>())] }) && !Wait(paused, Config with { IndependentGatewayEnabled = false }),
            "同时存在异常连接或未使用独立网关时不得等待");
        check(IndependentGateway.IsNetworkFault(new SocketException((int)SocketError.ConnectionRefused)) &&
            IndependentGateway.IsNetworkFault(new IOException("", new SocketException((int)SocketError.ConnectionReset))) &&
            IndependentGateway.IsNetworkFault(new EndOfStreamException()) && IndependentGateway.IsNetworkFault(new TaskCanceledException()) &&
            !IndependentGateway.IsNetworkFault(new GatewayHandshakeException()) && !IndependentGateway.IsNetworkFault(new InvalidDataException()),
            "只有上游网络中断可以等待，握手被拒绝或报文无效不可以");
        var json = System.Text.Json.JsonSerializer.Serialize(paused.Network.IndependentGateway);
        check(System.Text.Json.JsonSerializer.Deserialize<GatewayHealth>(json)!.Recoverable &&
            !System.Text.Json.JsonSerializer.Deserialize<GatewayHealth>("""{"Ready":false,"Detail":"旧版助手"}""")!.Recoverable,
            "旧版助手未提供恢复标志时保持立即阻断");
    }

    /// <summary>What a cycle reports while the helper has paused forwarding after an upstream outage.</summary>
    internal static ClaudeDamnReport GatewayPaused(NetworkSnapshot network, DateTimeOffset at, params ProcessInfo[] processes)
    {
        static CheckResult Failed(string id) => new(id, id, CheckStatus.Fail, true, "出口 IP 探测超时，已暂停转发", new Dictionary<string, string>());
        return new(at, [Failed(ClaudeDamnCheckIds.ProxyClient), Failed(ClaudeDamnCheckIds.DefaultRoute), Failed(ClaudeDamnCheckIds.EgressIp)],
            network with
            {
                HelperAlive = true, WfpPolicyState = "active", FirewallApiOk = true, FirewallPolicyEffective = true, ProxyPathSkipped = true,
                IndependentGateway = new(false, "出口 IP 探测超时，已暂停转发", Session: Guid.NewGuid(), CheckedAt: at) { Recoverable = true }
            }, processes);
    }

    private sealed class Inspector : IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => Tree;
    }

    private sealed class Probe(NetworkSnapshot network, params Func<ConnectionTableEvidence>[] later) : IEnvironmentProbe
    {
        public int Samples { get; private set; }
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken token) => Task.FromResult(network);
        public (ConnectionTableEvidence Table, int InternalPairs) CaptureConnections(
            IReadOnlyList<ProcessInfo> processes, DateTimeOffset now) => (later[Samples++](), 0);
    }

    // IPv4 TCP rows on 127.0.0.1. Listeners carry a garbage remote port, as Windows leaves it undefined.
    private sealed class Table : INativeNetworkApi
    {
        public (int Pid, TcpState State, int Local, int Remote)[] Rows { get; set; } = [];
        public uint Error { get; set; }

        public uint ReadTransportTable(bool udp, int family, IntPtr buffer, ref int size)
        {
            if (Error != 0) return Error;
            var rows = udp || family != 2 ? [] : Rows;
            var bytes = new byte[4 + rows.Length * 24];
            if (buffer == IntPtr.Zero || size < bytes.Length) { size = bytes.Length; return 122; }
            BitConverter.GetBytes(rows.Length).CopyTo(bytes, 0);
            for (var index = 0; index < rows.Length; index++)
            {
                var (pid, state, local, remote) = rows[index];
                var at = 4 + index * 24;
                BitConverter.GetBytes((int)state).CopyTo(bytes, at);
                IPAddress.Loopback.GetAddressBytes().CopyTo(bytes, at + 4);
                BitConverter.GetBytes(IPAddress.HostToNetworkOrder((short)local)).CopyTo(bytes, at + 8);
                IPAddress.Loopback.GetAddressBytes().CopyTo(bytes, at + 12);
                BitConverter.GetBytes(IPAddress.HostToNetworkOrder((short)(state == TcpState.Listen ? 4321 : remote))).CopyTo(bytes, at + 16);
                BitConverter.GetBytes(pid).CopyTo(bytes, at + 20);
            }
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            size = bytes.Length;
            return 0;
        }

        public IReadOnlyList<NativeRoute> ReadRoutes() => [];
        public int BestRoute(IPAddress destination) => 0;
    }
}
