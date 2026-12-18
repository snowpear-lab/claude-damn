using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ClaudeDamn.Core;

namespace ClaudeDamn.Helper;

internal sealed partial class WindowsHelperSystemExecutor
{
    // Never accept paths, hosts or ports from the pipe. A dynamic session owns only these test filters.
    public async Task<bool> TestWfpLoopbackAsync()
    {
        var path = Environment.ProcessPath;
        if (!string.Equals(Path.GetFileName(path), InstallationIdentity.HelperFile, StringComparison.OrdinalIgnoreCase))
            return false;
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.NetworkInterfaceType == NetworkInterfaceType.Loopback && n.OperationalStatus == OperationalStatus.Up);
        if (nic is null || !Guid.TryParse(nic.Id, out var guid)) return false;
        var luid = WfpNetworkPolicy.InterfaceLuid(guid);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        async Task<bool> Connect(IPAddress address, bool expectDenied)
        {
            using var listener = new TcpListener(address, 0);
            listener.Start(1);
            using var client = new TcpClient(address.AddressFamily);
            try
            {
                await client.ConnectAsync(address, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
                return !expectDenied;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
            {
                return expectDenied;
            }
        }
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            if (!await Connect(address, false)) return false;
            using (var policy = WfpNetworkPolicy.OpenTemporary())
            {
                policy.Apply(null, [path!], luid);
                if (policy.Status(null, [path!], luid) != "active" || !await Connect(address, true)) return false;
            }
            if (!await Connect(address, false)) return false;
        }
        return true;
    }
}
