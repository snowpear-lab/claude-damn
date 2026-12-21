using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClaudeDamn.Core;
using Microsoft.Win32.SafeHandles;

namespace ClaudeDamn.Helper;

// Only the administrator-installed profile is trusted. No executable, arguments,
// routing rules or upstream addresses are accepted over the user pipe.
internal sealed record GatewayProfile(string Server, int Port, bool ForwardIpv6 = false)
{
    internal async Task CheckUpstreamAsync(CancellationToken token)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Parse(Server), Port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token);
        if (reply is not [5, 0]) throw new IOException("上游未接受免认证 SOCKS5 握手");
    }

    internal string Build()
    {
        Validate();
        var ip = IPAddress.Parse(Server);
        return BuildTun(ip);
    }

    internal void Validate()
    {
        if (!IPAddress.TryParse(Server, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != Server || Port is < 1 or > 65535 ||
            ip.GetAddressBytes() is not ([10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] or [127, 0, 0, 1]))
            throw new ArgumentException("网关上游必须是可信内网 IPv4 或 127.0.0.1 和有效的 SOCKS5 端口");

    }

    private string BuildTun(IPAddress ip)
    {
        // No direct outbound. DNS uses the same upstream, even during bootstrap.
        var addresses = new List<string> { "172.31.253.1/30" };
        var rules = new List<object>();
        if (ForwardIpv6) addresses.Add("fd6e:cdad:253::1/126");
        else rules.Add(new { ip_version = 6, action = "reject" });
        rules.Add(new { port = 53, action = "hijack-dns" });
        if (IPAddress.IsLoopback(ip))
        {
            // A local upstream must bind its own egress to the physical NIC.
            // If it routes back here, reject instead of creating another association.
            rules.Insert(0, new
            {
                process_name = new[] { "mihomo.exe", "verge-mihomo.exe", "clash.exe", "sing-box.exe" },
                action = "reject"
            });
        }
        return JsonSerializer.Serialize(new
        {
            log = new { disabled = true },
            dns = new
            {
                servers = new[] { new { type = "https", tag = "remote", server = "1.1.1.1", detour = "upstream" } },
                final = "remote", strategy = ForwardIpv6 ? "prefer_ipv4" : "ipv4_only"
            },
            inbounds = new[] { new
            {
                type = "tun", interface_name = ClaudeDamnConfig.GatewayAdapter,
                address = addresses, mtu = 1500, stack = "gvisor",
                auto_route = true, strict_route = true, dns_mode = "hijack"
            } },
            outbounds = new[] { new { type = "socks", tag = "upstream", version = "5", server = Server, server_port = Port } },
            route = new { auto_detect_interface = !IPAddress.IsLoopback(ip), rules, final = "upstream" }
        });
    }
}

internal interface IManagedGateway : IDisposable
{
    bool IndependentRequested => false;
    IndependentGateway? Independent => null;
    Task StartIndependentAsync() => throw new NotSupportedException();
    bool Requested { get; }
    bool HasSession { get; }
    Guid? Adapter { get; }
    bool Matches(string? id, bool loopback);
    Task<Guid> StartAsync();
}

internal sealed class ManagedGateway : IManagedGateway
{
    public bool IndependentRequested => new ClaudeDamnConfigStore().Load().IndependentGatewayEnabled;
    private volatile IndependentGateway? _independent;
    public IndependentGateway? Independent => _independent;
    internal static GatewayProfile ReadProfile() =>
        JsonSerializer.Deserialize<GatewayProfile>(File.ReadAllText(Path.Combine(Folder, "gateway.json")))
        ?? throw new InvalidDataException("网关配置为空");

    public async Task StartIndependentAsync()
    {
        if (_session != null || Requested) throw new InvalidOperationException("请先停用系统 TUN");
        _independent = await IndependentGateway.OpenAsync();
    }
    public bool Requested => new ClaudeDamnConfigStore().Load().ManagedGatewayEnabled;
    internal const string EngineHash = "60B7336156E510111D69EBE58A82D3CEF4F96450EE1C4AA65927BD2C4BF4F663";
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "claude-damn", "Gateway");
    private sealed record Session(Process Engine, SafeFileHandle Job, Guid Adapter, ulong Luid, bool ForwardIpv6);
    private volatile Session? _session;

    public bool HasSession => _session is not null || Independent is not null;
    public Guid? Adapter => _session?.Adapter;

    private static NetworkInterface? FindAdapter() => NetworkInterface.GetAllNetworkInterfaces()
        .SingleOrDefault(n => n.Name.Equals(ClaudeDamnConfig.GatewayAdapter, StringComparison.OrdinalIgnoreCase));

    private static bool Online(NetworkInterface nic, bool ipv6)
    {
        var properties = nic.GetIPProperties();
        return nic.OperationalStatus == OperationalStatus.Up &&
            properties.UnicastAddresses.Any(a => a.Address.ToString() == "172.31.253.1") &&
            properties.DnsAddresses.Any(a => a.ToString() == "172.31.253.2") &&
            (!ipv6 || (properties.UnicastAddresses.Any(a => a.Address.ToString() == "fd6e:cdad:253::1") &&
                properties.DnsAddresses.Any(a => a.ToString() == "fd6e:cdad:253::2")));
    }

    public bool Matches(string? id, bool loopback)
    {
        var session = _session;
        if (loopback || session is null || !Guid.TryParse(id, out var guid) || guid != session.Adapter)
            return false;
        try
        {
            return !session.Engine.HasExited && FindAdapter() is { } nic && Online(nic, session.ForwardIpv6) &&
                (!session.ForwardIpv6 || !new ClaudeDamnConfigStore().Load().ClaudeRoutingEnabled) &&
                Guid.Parse(nic.Id) == guid && WfpNetworkPolicy.InterfaceLuid(guid) == session.Luid;
        }
        catch (Exception) { return false; } // Concurrent shutdown or interface removal.
    }

    public async Task<Guid> StartAsync()
    {
        if (Matches(Adapter?.ToString(), false)) return Adapter!.Value;
        Dispose();
        if (FindAdapter() is not null) throw new InvalidOperationException("存在同名 TUN，拒绝接管未知网卡");
        var profile = ReadProfile();
        if (profile.ForwardIpv6 && new ClaudeDamnConfigStore().Load().ClaudeRoutingEnabled)
            throw new InvalidOperationException("指定 IPv4 出口验证要求关闭网关 ForwardIpv6");
        var config = profile.Build();
        var exe = Path.Combine(Folder, "sing-box.exe");
        using var file = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(file)) != EngineHash)
            throw new InvalidDataException("转发内核校验失败，需要 sing-box 1.14.10 Windows amd64 官方版本");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await profile.CheckUpstreamAsync(timeout.Token);
        var (process, job) = await StartEngineAsync(exe, config, timeout.Token);
        try
        {
            while (!process.HasExited)
            {
                if (FindAdapter() is { } nic && Online(nic, profile.ForwardIpv6))
                {
                    var id = Guid.Parse(nic.Id);
                    _session = new(process, job, id, WfpNetworkPolicy.InterfaceLuid(id), profile.ForwardIpv6);
                    return id;
                }
                await Task.Delay(150, timeout.Token);
            }
            throw new InvalidOperationException($"转发内核退出（{process.ExitCode}），请检查权限、网卡与内核版本");
        }
        catch
        {
            job.Dispose();
            process.Dispose();
            throw;
        }
    }

    internal static async Task<(Process Engine, SafeFileHandle Job)> StartEngineAsync(string exe, string config, CancellationToken token)
    {
        var job = CreateKillJob();
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, "run -c stdin")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
                RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false)
            }
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("无法启动转发内核");
            // The child waits for EOF on stdin. It cannot install routes before job ownership.
            if (!AssignProcessToJobObject(job, process.SafeHandle))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            await process.StandardInput.WriteAsync(config.AsMemory(), token);
            process.StandardInput.Close();
            return (process, job);
        }
        catch
        {
            job.Dispose();
            process.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _independent?.Dispose();
        _independent = null;
        var session = _session;
        _session = null;
        if (session is null) return;
        session.Job.Dispose();
        using var process = session.Engine;
        if (!process.WaitForExit(3000)) throw new InvalidOperationException("未确认转发内核退出，保留 WFP");
    }

    private static SafeFileHandle CreateKillJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, Windows x64. BasicLimitInformation.LimitFlags.
        var limits = new byte[144];
        BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000u); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!job.IsInvalid && SetInformationJobObject(job, 9, limits, limits.Length)) return job;
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        throw new System.ComponentModel.Win32Exception(error);
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, byte[] info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
