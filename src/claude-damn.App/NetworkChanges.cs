using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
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

public partial class MainWindow
{
    private readonly NetworkChanges _networkChanges = new();
    private readonly DispatcherTimer _networkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _proofTimer = new(DispatcherPriority.Send);
    private CancellationTokenSource _networkCycle = new();
    private long _handledVersion;

    private void StartNetworkEvents()
    {
        _proofTimer.Tick += (_, _) =>
        {
            _proofTimer.Stop();
            if (_config.ClaudeRoutingEnabled && !_exiting && !_allowExit)
                _networkChanges.Invalidate(NetworkEventKind.Expired);
        };
        _networkTimer.Tick += async (_, _) =>
        {
            _networkTimer.Stop();
            if (!_exiting && !_allowExit && _fullCheckPending) await RunCheckAsync(true);
        };
        _networkChanges.Changed += (version, reason) =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (_exiting || _allowExit || version != _networkChanges.Version) return;
                _handledVersion = version;
                RecordNetworkEvent(reason);
                _networkCycle.Cancel();
                _networkCycle.Dispose();
                _networkCycle = new();
                _fullCheckPending = true;
                DraftResultBox.Visibility = System.Windows.Visibility.Collapsed;
                if (_lastReport is not null)
                {
                    _lastReport = EvidenceFreshness.AfterFailedCheck(_lastReport, 0, false);
                    Render(_lastReport);
                }
                LastCheckText.Text = $"{new NetworkEvent(DateTimeOffset.UtcNow, reason).Description}，上轮结果已失效，等待重新检查";
                _networkTimer.Stop();
                _networkTimer.Start();
                if (_config.ClaudeRoutingEnabled && !_blocked && _lastReport is not null)
                    _ = ProtectDuringChangeAsync(version, _lastReport, reason);
            }, DispatcherPriority.Send);
        };
        _networkChanges.Start();
        if (!_networkChanges.RouteNotificationsActive)
            RecordNetworkEvent(NetworkEventKind.ListenerUnavailable);
    }

    private async Task ProtectDuringChangeAsync(long version, ClaudeDamnReport stale, NetworkEventKind reason)
    {
        if (!await EnterCheckAsync()) return;
        try
        {
            if (_blocked || !NetworkCurrent(version) || !ReferenceEquals(stale, _lastReport)) return;
            var processes = await Task.Run(new WindowsProcessInspector().FindClaudeProcessTree);
            if (processes.Count > 0 && NetworkCurrent(version) && !_exiting && _config.ClaudeRoutingEnabled)
                await ApplyProtectionDecisionAsync(stale with { ProtectedProcesses = processes },
                    trigger: $"{new NetworkEvent(DateTimeOffset.UtcNow, reason).Description}，无法继续确认 Claude 使用指定出口");
        }
        catch (Exception)
        {
            RecordNetworkEvent(NetworkEventKind.BlockUnconfirmed);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private void ScheduleProofExpiry(ClaudeDamnReport report)
    {
        _proofTimer.Stop();
        if (!_config.ClaudeRoutingEnabled || report.Network.ClaudeEgress is not { } proof ||
            !report.Checks.Any(check => check.Id == ClaudeDamnCheckIds.ClaudeRouting && check.Status == CheckStatus.Ok))
            return;
        var remaining = ProtectionPolicyEvaluator.RoutingValidity - (DateTimeOffset.UtcNow - proof.ObservedAt);
        _proofTimer.Interval = remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
        _proofTimer.Start();
    }

    private bool NetworkCurrent(long version) => _networkChanges.Current(version, Interlocked.Read(ref _handledVersion));

    internal static TimeSpan MonitorInterval(ClaudeDamnConfig config) =>
        TimeSpan.FromSeconds(config.ClaudeRoutingEnabled ? Math.Min(config.LightIntervalSeconds, 10) : config.LightIntervalSeconds);
}
