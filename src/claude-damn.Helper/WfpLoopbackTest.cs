using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ClaudeDamn.Core;

namespace ClaudeDamn.Helper;

internal sealed partial class WindowsHelperSystemExecutor
{
    // Never accept paths, hosts or ports from the pipe. A dynamic session owns only these test filters.
    public async Task<string?> TestWfpLoopbackAsync()
    {
        var path = Environment.ProcessPath;
        if (!string.Equals(Path.GetFileName(path), InstallationIdentity.HelperFile, StringComparison.OrdinalIgnoreCase))
            return "未识别管理员助手进程";
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.NetworkInterfaceType == NetworkInterfaceType.Loopback && n.OperationalStatus == OperationalStatus.Up);
        if (nic is null || !Guid.TryParse(nic.Id, out var guid)) return "未找到可用的回环网卡";
        var luid = WfpNetworkPolicy.InterfaceLuid(guid);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        async Task<bool> Connect(TcpListener listener)
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using var client = new TcpClient(endpoint.AddressFamily);
            try
            {
                await client.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
            {
                return false;
            }
            using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
            return true;
        }
        var results = new List<string>();
        var failed = false;
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var listener = new TcpListener(address, 0) { ExclusiveAddressUse = true };
            listener.Start(1);
            var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            var baseline = await Connect(listener);
            var blocked = false;
            var restored = false;
            if (baseline)
            {
                using (var policy = WfpNetworkPolicy.OpenLoopbackTest(port))
                {
                    policy.Apply(null, [path!], luid);
                    if (policy.Status(null, [path!], luid) != "active") return $"{address} 临时 WFP 规则未通过回读";
                    blocked = !await Connect(listener);
                }
                restored = await Connect(listener);
            }
            failed |= !baseline || !blocked || !restored;
            results.Add($"{address} " + (!baseline ? "自测前已拒绝连接（10013），无法核实阻断与恢复"
                : !blocked ? "自测规则未阻断连接" : !restored ? "释放自测规则后仍拒绝连接" : "阻断和恢复已验证"));
        }
        return failed ? string.Join(" · ", results) : null;
    }
}
