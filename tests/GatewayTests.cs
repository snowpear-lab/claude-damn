using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeDamn.Core;
using ClaudeDamn.Helper;

internal static class GatewayTests
{
    private sealed class NoClaude : IProcessInspector
    {
        public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => [];
    }

    private sealed class FakeGateway : IManagedGateway
    {
        public bool Requested => true;
        public bool HasSession => Adapter.HasValue;
        public Guid? Adapter { get; private set; }
        public bool Matches(string? id, bool loopback) => !loopback && Guid.TryParse(id, out var guid) && guid == Adapter;
        public Task<Guid> StartAsync() { Adapter = Guid.NewGuid(); return Task.FromResult(Adapter.Value); }
        public void Dispose() => Adapter = null;
    }

    public static async Task RunAsync(List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add("Gateway: " + message); }
        var instanceName = $@"Local\claude-damn.Helper.Tests.{Guid.NewGuid():N}";
        Check(!HelperInstance.IsRunning(instanceName), "helper initially absent");
        using (var first = HelperInstance.TryRegister(instanceName))
        {
            Check(first != null && HelperInstance.IsRunning(instanceName), "helper registered");
            using var second = await Task.Run(() => HelperInstance.TryRegister(instanceName));
            Check(second == null && HelperInstance.IsRunning(instanceName), "duplicate cannot own the gateway pipe");
        }
        Check(!HelperInstance.IsRunning(instanceName), "helper registration released on exit");
        using (var restarted = HelperInstance.TryRegister(instanceName))
            Check(restarted != null, "helper can restart after exit");

        await IndependentGatewayTests.RunAsync(failures);
        foreach (var host in new[] { "0.0.0.0", "proxy.example", "::1", "127.0.0.2", "8.8.8.8", "172.32.0.1" })
        {
            try { new GatewayProfile(host, 7890).Build(); failures.Add("Invalid upstream " + host); }
            catch (ArgumentException) { }
        }
        var profile = JsonNode.Parse(new GatewayProfile("192.168.10.1", 1080).Build())!;
        var tun = profile["inbounds"]![0]!;
        Check(tun["strict_route"]!.GetValue<bool>() && tun["auto_route"]!.GetValue<bool>() &&
            tun["interface_name"]!.ToString() == ClaudeDamnConfig.GatewayAdapter, "dedicated TUN");
        Check(profile["outbounds"]!.AsArray().Count == 1 && profile["route"]!["final"]!.ToString() == "upstream" &&
            profile["dns"]!["servers"]![0]!["detour"]!.ToString() == "upstream", "no direct fallback including DNS");
        var helper = new HelperStatusSnapshot(true, "", "active", "", true, 0, "");
        string State(HelperStatusSnapshot status, string name = ClaudeDamnConfig.GatewayAdapter, bool loopback = false) =>
            WindowsEnvironmentProbe.RequireManagedGateway(status, name, loopback).WfpState!;
        Check(State(helper) != "active", "legacy helper cannot satisfy managed mode");
        helper = helper with { GatewayReady = true };
        Check(State(helper) == "active" && State(helper, "other") != "active" && State(helper, loopback: true) != "active" &&
            State(helper with { HelperAlive = false }) != "active", "adapter and loopback gate");
        var cfg = ClaudeDamnConfigStore.SanitizeAndValidate(new(ManagedGatewayEnabled: true, WfpAllowLoopback: true), false);
        Check(cfg.WfpStrictEnabled && !cfg.WfpAllowLoopback, "configuration cannot weaken managed mode");

        var executor = new FakeHelperExecutor();
        using var gateway = new FakeGateway();
        var dispatcher = new HelperCommandDispatcher(executor, gateway);
        var status = await dispatcher.HandleLineAsync(JsonSerializer.Serialize(new { token = executor.Token, command = "status" }));
        Check(JsonSerializer.SerializeToElement(status).GetProperty("supportsGatewayMonitoring").GetBoolean(),
            "status advertises independent monitoring support");
        async Task<bool> Send(string command, Guid? adapterGuid = null, bool allowLoopback = false)
        {
            var request = JsonSerializer.Serialize(new { token = executor.Token, command, adapterGuid, allowLoopback });
            return JsonSerializer.SerializeToElement(await dispatcher.HandleLineAsync(request)).GetProperty("ok").GetBoolean();
        }
        Check(!await Send("gateway-start") && !gateway.HasSession, "running client must exit first");
        executor.NoProcesses = true;
        Check(!await Send("gateway-start-claude") && !gateway.HasSession, "independent command cannot launch a system TUN");
        Check(!await Send("gateway-status-retry"), "status retry requires a live independent gateway");
        Check(await Send("gateway-start") && executor.GatewayBlocks == 1 && await Send("gateway-status"), "start behind WFP");
        Check(!await Send("wfp-enable", Guid.NewGuid()) && !await Send("wfp-enable", gateway.Adapter, true) &&
            !await Send("wfp-disable") && await Send("wfp-enable", gateway.Adapter), "only exact adapter can rebind");
        Check(await Send("gateway-stop") && !await Send("gateway-status") && executor.GatewayBlocks == 2 &&
            executor.WfpRemovedCount == 0, "stop keeps block");
        executor.SimulatedRemainingAfterWfpKill = 1;
        Check(!await Send("gateway-start") && !gateway.HasSession && executor.GatewayBlocks == 4,
            "stale connection rolls back to blocked");
        Check(await Send("gateway-disable") && executor.WfpRemovedCount == 1, "explicit disable");

        var folder = Directory.CreateTempSubdirectory("claude-gateway-");
        try
        {
            var store = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            store.Save(new(WfpAllowLoopback: true, VpnAdapterPattern: "previous-vpn"));
            bool? monitoring = null;
            var commands = new List<string>();
            var context = new ClaudeDamnCliContext
            {
                ConfigStore = store,
                StateStore = new ClaudeDamnStateStore(Path.Combine(folder.FullName, "state.json")),
                Logger = new ClaudeDamnLogger(Path.Combine(folder.FullName, "cli.log")),
                Out = TextWriter.Null, Error = TextWriter.Null, ProcessInspector = new NoClaude(),
                SendHelper = (cmd, _) =>
                {
                    commands.Add(cmd);
                    return Task.FromResult(cmd == "status" && monitoring == true
                        ? JsonSerializer.SerializeToElement(new { ok = true, supportsGatewayMonitoring = true, supportsGatewayRouteGuard = true })
                        : JsonSerializer.SerializeToElement(new { ok = cmd == "gateway-disable" ||
                            monitoring.HasValue && cmd is "status" or "gateway-start-claude" }));
                }
            };
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start"], context) != 0 &&
                !store.Load().ManagedGatewayEnabled, "requires explicit system route selection");
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start", "--system-tun"], context) != 0 &&
                store.Load() is { ManagedGatewayEnabled: true, WfpStrictEnabled: true, WfpAllowLoopback: false },
                "failed start retains launch gate");
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-disable"], context) == 0 &&
                store.Load() is { ManagedGatewayEnabled: false, VpnAdapterPattern: "previous-vpn" },
                "CLI restores ordinary adapter selection");
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start", "--claude-only"], context) != 0 &&
                store.Load() is { IndependentGatewayEnabled: true, ManagedGatewayEnabled: false, WfpStrictEnabled: true, WfpAllowLoopback: false },
                "independent mode keeps strict gate if offline");
            monitoring = false;
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start", "--claude-only"], context) != 0 &&
                !commands.Contains("gateway-start-claude"), "legacy helper cannot start an unmonitored gateway");
            monitoring = true;
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start", "--claude-only"], context) == 0 &&
                commands[^1] == "gateway-start-claude", "CLI can start a monitored gateway");
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-start", "--system-tun"], context) != 0 &&
                store.Load().IndependentGatewayEnabled, "no cross-mode launch");
            Check(await ClaudeDamnCliRunner.RunAsync(["gateway-disable"], context) == 0 &&
                !store.Load().IndependentGatewayEnabled, "independent mode explicit disable");
        }
        finally { folder.Delete(true); }
    }

    public static async Task CheckEngineAsync(string engine)
    {
        using var file = File.OpenRead(engine);
        if (Convert.ToHexString(SHA256.HashData(file)) != ManagedGateway.EngineHash)
            throw new InvalidDataException("Wrong engine build");
        foreach (var server in new[] { "127.0.0.1", "192.168.10.1" })
        foreach (var ipv6 in new[] { false, true })
        {
            using var check = await StartAsync(engine, "check", new GatewayProfile(server, 1080, ipv6).Build());
            await check.WaitForExitAsync();
            if (check.ExitCode != 0) throw new InvalidDataException("Engine rejected profile");
        }
        Console.WriteLine("Gateway profiles accepted.");
        await CheckForwardingAsync(engine);
    }

    // Replace only the privileged TUN input and exercise the production routing and SOCKS outbound.
    private static async Task CheckForwardingAsync(string engine)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)relay.Client.LocalEndPoint!).Port;
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var destination = ((IPEndPoint)origin.LocalEndpoint).Port;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        using var dnsReservation = new TcpListener(IPAddress.Loopback, 0);
        dnsReservation.Start();
        var dnsPort = ((IPEndPoint)dnsReservation.LocalEndpoint).Port;
        dnsReservation.Stop();
        reservation.Stop();
        var gateway = new GatewayProfile("127.0.0.1", ((IPEndPoint)upstream.LocalEndpoint).Port);
        var handshake = gateway.CheckUpstreamAsync(token);
        using (var hello = await upstream.AcceptTcpClientAsync(token))
        {
            var greeting = new byte[3];
            await hello.GetStream().ReadExactlyAsync(greeting, token);
            await hello.GetStream().WriteAsync(new byte[] { 5, 0 }, token);
            await handshake;
        }
        var profile = JsonNode.Parse(gateway.Build())!;
        profile["inbounds"] = JsonSerializer.SerializeToNode(new[]
        {
            new { type = "direct", listen = "127.0.0.1", listen_port = port,
                override_address = "127.0.0.1", override_port = destination },
            new { type = "direct", listen = "127.0.0.1", listen_port = dnsPort,
                override_address = "127.0.0.1", override_port = 53 }
        });
        var (process, job) = await ManagedGateway.StartEngineAsync(engine, profile.ToJsonString(), token);
        async Task<TcpClient> AcceptAsync(int command, bool dns = false)
        {
            var peer = await upstream.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var header = new byte[3];
            await stream.ReadExactlyAsync(header, token);
            if (!header.SequenceEqual(new byte[] { 5, 1, 0 })) throw new InvalidDataException("SOCKS greeting");
            await stream.WriteAsync(new byte[] { 5, 0 }, token);
            var request = new byte[10];
            await stream.ReadExactlyAsync(request, token);
            if (command == 3 && request[3] == 4) await stream.ReadExactlyAsync(new byte[12], token);
            var expected = dns ? IPAddress.Parse("1.1.1.1") : IPAddress.Loopback;
            if (request[1] != command || request[3] is not (1 or 4) ||
                (command == 1 && (request[3] != 1 || request[8] * 256 + request[9] != (dns ? 443 : destination) ||
                    !request.AsSpan(4,4).SequenceEqual(expected.GetAddressBytes()))))
                throw new InvalidDataException("Unexpected SOCKS destination " + Convert.ToHexString(request));
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, (byte)(udpPort >> 8), (byte)udpPort }, token);
            return peer;
        }
        try
        {
            using var client = new TcpClient();
            while (!client.Connected)
            {
                if (process.HasExited) throw new InvalidDataException("Engine exited");
                try { await client.ConnectAsync(IPAddress.Loopback, port, token); }
                catch (SocketException) { await Task.Delay(100, token); }
            }
            var payload = "first packet"u8.ToArray();
            await client.GetStream().WriteAsync(payload, token);
            using var tcp = await AcceptAsync(1);
            for (var i = 0; i < 3; i++)
            {
                if (i > 0) await client.GetStream().WriteAsync(payload, token);
                var bytes = new byte[payload.Length];
                await tcp.GetStream().ReadExactlyAsync(bytes, token);
                if (!bytes.SequenceEqual(payload)) throw new InvalidDataException("TCP payload changed");
                await tcp.GetStream().WriteAsync(bytes, token);
                await client.GetStream().ReadExactlyAsync(bytes, token);
                if (!bytes.SequenceEqual(payload)) throw new InvalidDataException("TCP response changed");
            }
            Console.WriteLine("TCP first packet and repeated exchanges passed.");
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await udp.SendAsync(payload, new IPEndPoint(IPAddress.Loopback, port), token);
            using var control = await AcceptAsync(3);
            var datagram = await relay.ReceiveAsync(token);
            if (!datagram.Buffer.Skip(10).SequenceEqual(payload) ||
                datagram.Buffer[8] * 256 + datagram.Buffer[9] != destination)
                throw new InvalidDataException("UDP payload or destination changed");
            await relay.SendAsync(datagram.Buffer, datagram.RemoteEndPoint, token);
            if (!(await udp.ReceiveAsync(token)).Buffer.SequenceEqual(payload)) throw new InvalidDataException("UDP return");
            Console.WriteLine("UDP association and round trip passed.");
            var query = Convert.FromHexString("123401000001000000000000076578616D706C6503636F6D0000010001");
            await udp.SendAsync(query, new IPEndPoint(IPAddress.Loopback, dnsPort), token);
            using var dnsPeer = await AcceptAsync(1, dns: true);
            var tls = new byte[1];
            await dnsPeer.GetStream().ReadExactlyAsync(tls, token);
            if (tls[0] != 22) throw new InvalidDataException("DNS upstream did not start TLS");
            Console.WriteLine("DNS routed through SOCKS5 to DoH.");
            upstream.Stop();
            using var offline = new TcpClient();
            await offline.ConnectAsync(IPAddress.Loopback, port, token);
            try
            {
                await offline.GetStream().WriteAsync(payload, token);
                if (await offline.GetStream().ReadAsync(payload, token) != 0) throw new InvalidDataException("Unexpected reply");
            }
            catch (IOException) { }
            if (origin.Pending() || process.HasExited) throw new InvalidDataException("Unexpected direct connection or exit");
            Console.WriteLine("No direct fallback after upstream loss.");
        }
        finally
        {
            job.Dispose();
            using (process)
            {
                if (!process.WaitForExit(3000))
                {
                    process.Kill();
                    throw new InvalidDataException("Engine survived job close");
                }
            }
            Console.WriteLine("Engine exited on job close.");
        }
    }

    private static async Task<Process> StartAsync(string engine, string verb, string config)
    {
        var process = Process.Start(new ProcessStartInfo(engine, verb + " -c stdin")
        {
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false, CreateNoWindow = true
        })!;
        await process.StandardInput.WriteAsync(config);
        process.StandardInput.Close();
        return process;
    }
}
