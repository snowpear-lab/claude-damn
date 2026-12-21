using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

internal static class IndependentGatewayTests
{
    private sealed class Probe(NetworkSnapshot network) : IEnvironmentProbe
    {
        public Task<NetworkSnapshot> CaptureNetworkAsync(ClaudeDamnConfig config, IReadOnlyList<ProcessInfo> processes,
            bool full, CancellationToken token) => Task.FromResult(network);
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("Independent: " + message); }
        var cfg = new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true);
        var network = new NetworkSnapshot("", "", "127.0.0.1", "", "1.1.1.1", "US", "", "", [], [], [],
            false, new Dictionary<string, string>(), FirewallPolicyEffective: true, WfpPolicyState: "active",
            TcpEndpoints: [new(10, "TCP", "127.0.0.1", 63412, "127.0.0.1", ClaudeDamnConfig.IndependentPort)],
            Observations: new Dictionary<string, CollectionObservation>
            {
                [ClaudeDamnCheckIds.ActiveConnections] = new(true, DateTimeOffset.UtcNow)
            },
            IndependentGateway: new(true, "ok", "1.1.1.1", "US", Guid.NewGuid()));
        async Task<bool> Gate(NetworkSnapshot snapshot)
        {
            var report = await new ClaudeDamnCheckEngine(new Probe(snapshot), new FakeInspector(), new FakeClock())
                .RunAsync(cfg, true, CancellationToken.None);
            return ProtectionPolicyEvaluator.EvaluateLaunchGate(report, false, false).Allowed;
        }
        Check(await Gate(network), "independent mode does not need TUN");
        Check(!await Gate(network with { IndependentGateway = null }) &&
              !await Gate(network with { WfpPolicyState = "off" }) &&
              !await Gate(network with { HelperAlive = false }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "127.0.0.1", 50002, "127.0.0.1", 7890)] }) &&
              !await Gate(network with { TcpEndpoints = [new(10, "TCP", "192.168.1.5", 50002, "1.1.1.1", 443)] }),
              "fail closed on missing gateway, policy, helper, foreign loopback or direct traffic");
        var args = ClaudeLauncher.CreateStartInfo(@"C:\Apps\Claude.exe", true).ArgumentList;
        Check(args.Contains("--proxy-server=socks5://127.0.0.1:37429") && args.Contains("--disable-quic") &&
            !args.Contains("--no-proxy-server"), "explicit proxy launch");
        foreach (var invalid in new[] { cfg with { ManagedGatewayEnabled = true }, cfg with { WfpAllowLoopback = true },
                     cfg with { ClaudeRoutingEnabled = true }, cfg with { WfpStrictEnabled = false } })
        {
            try { ClaudeDamnConfigStore.SanitizeAndValidate(invalid, true); failures.Add("accepted inconsistent gateway settings"); }
            catch (ArgumentException) { }
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var endpoint = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        using var gateway = new IndependentGateway(endpoint, _ => true, 0);
        var before = gateway.Snapshot();
        using var browser = new TcpClient();
        await browser.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var front = browser.GetStream();
        async Task<byte[]> Read(Stream stream, int length)
        {
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }
        byte[] hello = [5, 1, 0], ok = [5, 0];
        var name = Encoding.ASCII.GetBytes("never-resolve.invalid");
        byte[] connect = [5, 1, 0, 3, (byte)name.Length, .. name, 1, 187];
        byte[] connected = [5, 0, 0, 1, 127, 0, 0, 1, 17, 10];
        await front.WriteAsync(hello, token);
        Check((await Read(front, 2)).SequenceEqual(ok), "local greeting");
        await front.WriteAsync(connect, token);
        using var server = await upstream.AcceptTcpClientAsync(token);
        var back = server.GetStream();
        Check((await Read(back, 3)).SequenceEqual(hello), "upstream greeting");
        await back.WriteAsync(ok, token);
        Check((await Read(back, connect.Length)).SequenceEqual(connect), "upstream receives original unresolved domain");
        await back.WriteAsync(connected, token);
        Check((await Read(front, 10)).SequenceEqual(connected), "SOCKS response");
        for (var i = 0; i < 3; i++)
        {
            await front.WriteAsync("ping"u8.ToArray(), token);
            Check(Encoding.ASCII.GetString(await Read(back, 4)) == "ping", "long-lived upload");
            await back.WriteAsync("hello"u8.ToArray(), token);
            Check(Encoding.ASCII.GetString(await Read(front, 5)) == "hello", "long-lived download");
        }
        while (gateway.Snapshot().Download != 15) await Task.Delay(5, token);
        var sample = gateway.Snapshot();
        Check(sample is { Active: 1, Attempts: 1, Connected: 1, Upload: 12, Download: 15, Errors: 0 },
            "real counts exclude handshake");
        Check(!JsonSerializer.Serialize(sample).Contains("never-resolve") && !JsonSerializer.Serialize(sample).Contains("hello"),
            "no destination or content captured");
        var view = FlowView.Compose(cfg, null, sample, before with { At = sample.At.AddSeconds(-1) }, false);
        Check(view.Ingress.Pulse is { Send: true, Receive: true } && view.State == "传输中" &&
            view.Ingress.Up.Contains("12 B/s") && view.Ingress.Down.Contains("15 B/s"), "both animation lanes");
        var next = sample with { At = sample.At.AddSeconds(1), Upload = 24, Download = 30 };
        var continued = FlowView.Compose(cfg, null, next, sample, false);
        Check(continued.Ingress.Pulse is { Send: true, Receive: true } && continued.Ingress.Pulse != view.Ingress.Pulse &&
            continued.Egress.Pulse == continued.Ingress.Pulse, "consecutive samples refresh both links");
        Check(FlowView.Compose(cfg, null, next with { Upload = sample.Upload }, sample, false).Ingress.Pulse is { Send: false, Receive: true } &&
            FlowView.Compose(cfg, null, next with { Download = sample.Download }, sample, false).Ingress.Pulse is { Send: true, Receive: false } &&
            FlowView.Compose(cfg, null, next, sample, true).Ingress.Pulse == null, "single direction and blocked flow");
        Check(FlowView.Compose(cfg, null, sample, sample, false).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, sample, before with { Session = Guid.NewGuid() }, false).Ingress.Pulse == null &&
            FlowView.Compose(cfg, null, null, sample, false).Metrics[0].Value == "—", "idle, reset and missing sample");
        using var rejected = new IndependentGateway(endpoint, _ => false, 0);
        using var stranger = new TcpClient();
        await stranger.ConnectAsync(IPAddress.Loopback, rejected.Port, token);
        try { Check(await stranger.GetStream().ReadAsync(new byte[1], token) == 0, "foreign caller rejected"); }
        catch (IOException) { }
        Check(!upstream.Pending() && rejected.Snapshot().Attempts == 0, "no foreign traffic or counters");
        upstream.Stop();
        using var offline = new TcpClient();
        await offline.ConnectAsync(IPAddress.Loopback, gateway.Port, token);
        var stream = offline.GetStream();
        await stream.WriteAsync(hello, token);
        await Read(stream, 2);
        await stream.WriteAsync(connect, token);
        Check(await stream.ReadAsync(new byte[1], token) == 0 && gateway.Snapshot().Errors == 1, "upstream offline fails closed");
        gateway.Dispose();
        Check(await back.ReadAsync(new byte[1], token) == 0 && !gateway.Online, "shutdown closes established streams");
    }
}
