using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using ClaudeDamn.Core;
using Microsoft.Win32;

namespace ClaudeDamn.App;

internal sealed class NetworkChanges : IDisposable
{
    private delegate void RouteChanged(IntPtr context, IntPtr row, int notification);
    [DllImport("iphlpapi.dll")]
    private static extern uint NotifyRouteChange2(ushort family, RouteChanged callback, IntPtr context,
        byte initialNotification, out IntPtr handle);
    [DllImport("iphlpapi.dll")]
    private static extern uint CancelMibChangeNotify2(IntPtr handle);

    private readonly RouteChanged _callback;
    private IntPtr _handle;
    private long _version;
    internal long Version => Interlocked.Read(ref _version);
    internal bool RouteNotificationsActive => _handle != IntPtr.Zero;
    internal bool Current(long version, long handled) => version == Version && version == handled;
    internal event Action<long, NetworkEventKind>? Changed;

    public NetworkChanges() => _callback = (_, _, _) => Invalidate(NetworkEventKind.Route);

    internal void Start()
    {
        NetworkChange.NetworkAddressChanged += AddressChanged;
        NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        try
        {
            if (NotifyRouteChange2(0, _callback, IntPtr.Zero, 0, out _handle) != 0) _handle = IntPtr.Zero;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            _handle = IntPtr.Zero;
        }
    }

    internal void Invalidate(NetworkEventKind reason)
    {
        var version = Interlocked.Increment(ref _version);
        Changed?.Invoke(version, reason);
    }
    private void AddressChanged(object? sender, EventArgs args) => Invalidate(NetworkEventKind.Address);
    private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => Invalidate(NetworkEventKind.Availability);
    private void PowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume) Invalidate(NetworkEventKind.Resume);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= AddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        if (_handle != IntPtr.Zero) CancelMibChangeNotify2(_handle);
        _handle = IntPtr.Zero;
        Changed = null;
    }
}
