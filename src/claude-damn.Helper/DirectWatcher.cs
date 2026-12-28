using ClaudeDamn.Core;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace ClaudeDamn.Helper;

/// <summary>An outgoing connection a WFP rule refused. <c>Program</c> is a path like \device\harddiskvolume3\app.exe.</summary>
internal sealed record RefusedConnection(DateTimeOffset At, string Program, int Protocol, IPAddress Address, int Port, bool Reauthorized = false);

/// <summary>
/// Lists the connections Claude tried to open past the gateway. Windows keeps only its latest hundred or so refusals,
/// those of every other program included, so they are collected as they happen.
/// </summary>
internal sealed class DirectWatcher : IDisposable
{
    private readonly Func<string, bool?> _isCli;
    private Func<string, bool>? _isShared;
    private readonly Dictionary<(string Program, bool Cli, int Protocol, string Address, int Port, bool Reauthorized, bool Shared), DirectAttempt> _attempts = new();
    private readonly DateTimeOffset _since = DateTimeOffset.UtcNow;
    private IDisposable? _events;
    private bool _listening;
    private string _error = "";
    internal bool Listening => _listening;
    internal GatewayAudit Audit { get; } = new();

    /// <param name="isCli">True for the standalone CLI, false for Desktop, null for any other program.</param>
    internal DirectWatcher(Func<string, bool?> isCli) => _isCli = isCli;

    /// <summary>Never fails. The gateway works without this record.</summary>
    /// <param name="subscribe">Replaced in tests.</param>
    public static DirectWatcher Start(Func<string, bool?> isCli, Func<Action<RefusedConnection>, IDisposable>? subscribe = null,
        Func<string, bool>? isShared = null)
    {
        var watcher = new DirectWatcher(isCli) { _isShared = isShared };
        try
        {
            watcher._events = (subscribe ?? (observe => new WfpEvents(observe)))(watcher.Observe);
            watcher._listening = true;
        }
        catch (Win32Exception ex) { watcher._error = $"无法监听 Windows 的拦截事件（错误 0x{ex.NativeErrorCode:X8}）"; }
        catch (InvalidOperationException ex) { watcher._error = ex.Message; }
        return watcher;
    }

    public DirectWatch Snapshot()
    {
        lock (_attempts) return new(_since, _listening, _attempts.Values.OrderByDescending(item => item.Last).ToArray(), _error);
    }

    internal void Observe(RefusedConnection item)
    {
        var address = item.Address.IsIPv4MappedToIPv6 ? item.Address.MapToIPv4() : item.Address;
        // Claude reaching for the gateway while its permit is renewed does not go past it.
        if (IPAddress.IsLoopback(address) && item.Port == ClaudeDamnConfig.IndependentPort) return;
        if (_isCli(item.Program) is not { } cli) return;
        var shared = _isShared?.Invoke(item.Program) == true;
        var key = (Path.GetFileName(item.Program), cli, item.Protocol, address.ToString(), item.Port, item.Reauthorized, shared);
        Audit.Denied(item.At, cli, key.Item1, item.Protocol, item.Port, item.Reauthorized, shared);
        lock (_attempts)
        {
            if (_attempts.TryGetValue(key, out var known))
            {
                _attempts[key] = known with { Count = known.Count + 1, Last = item.At };
                return;
            }
            // Local ports and device discovery must not crowd out the internet.
            if (_attempts.Count == DirectWatch.MaxAttempts)
                _attempts.Remove(_attempts.OrderBy(pair => pair.Value.Target == DirectTarget.Internet).ThenBy(pair => pair.Value.Last).First().Key);
            _attempts[key] = new(key.Item1, cli, item.Protocol, key.Item4, item.Port, 1, item.At, item.At)
                { Reauthorized = item.Reauthorized, Shared = shared };
        }
    }

    /// <summary>Whether <paramref name="device"/> is <paramref name="path"/> with its drive letter written as a device.</summary>
    internal static bool SameFile(string device, string path)
    {
        const string prefix = @"\device\";
        var folder = device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? device.IndexOf('\\', prefix.Length) : -1;
        return folder > 0 && path.Length > 2 && path[1] == ':' &&
            device.AsSpan(folder).Equals(path.AsSpan(2), StringComparison.OrdinalIgnoreCase);
    }

    // The same relative path can exist on two volumes. Only query the drive on a suffix match.
    internal static bool MatchesVolume(string device, string path)
    {
        if (!SameFile(device, path)) return false;
        var volume = new System.Text.StringBuilder(1024);
        return QueryDosDeviceW(path[..2], volume, volume.Capacity) != 0 &&
            device.Equals(volume.ToString() + path[2..], StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint QueryDosDeviceW(string name, System.Text.StringBuilder target, int capacity);

    public void Dispose() => _events?.Dispose();
}

/// <summary>
/// The outgoing connections that WFP rules refuse, as they happen. Needs administrator rights. The layouts are those of
/// FWPM_NET_EVENT1 and FWPM_NET_EVENT_CLASSIFY_DROP1 on 64-bit Windows.
/// </summary>
internal sealed class WfpEvents : IDisposable
{
    private const int ClassifyDrop = 3;
    private const uint RemoteAddressSet = 0x4, AppIdSet = 0x20;
    // FWPS_LAYER_ALE_AUTH_CONNECT_V4 and _V6: a program opens a connection or sends its first datagram.
    private const ushort ConnectV4 = 48, ConnectV6 = 50;
    // Windows keeps only a pointer to the callback. A static one is never collected, so an event that arrives while
    // the subscription ends finds no observer instead of crashing the gateway.
    private static readonly EventCallback Callback = OnEvent;
    private static readonly ConcurrentDictionary<nint, Action<RefusedConnection>> Observers = new();
    private static int _last;
    private readonly nint _id = Interlocked.Increment(ref _last);
    private readonly object _closing = new();
    private IntPtr _engine, _events;

    public WfpEvents(Action<RefusedConnection> observe)
    {
        Observers[_id] = observe;
        var session = new Session();
        try
        {
            Check(FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out _engine));
            // On unless another program turned it off, and that choice survives a restart of Windows.
            Check(FwpmEngineGetOption0(_engine, 0, out var option));
            var collecting = Marshal.ReadInt32(option, IntPtr.Size) != 0;
            FwpmFreeMemory0(ref option);
            if (!collecting) throw new InvalidOperationException("Windows 的 WFP 事件记录已被关闭，无法得知 Claude 有没有尝试直连。");
            var subscription = new Subscription();
            Check(FwpmNetEventSubscribe0(_engine, ref subscription, Callback, _id, out _events));
        }
        catch { Dispose(); throw; }
    }

    private static void OnEvent(nint id, IntPtr item)
    {
        // Nothing may be thrown into Windows.
        try { if (Observers.TryGetValue(id, out var observe) && Parse(item) is { } refused) observe(refused); }
        catch (Exception) { }
    }

    internal static RefusedConnection? Parse(IntPtr item)
    {
        var flags = (uint)Marshal.ReadInt32(item, 8);
        var detail = Marshal.ReadIntPtr(item, 152);
        if (Marshal.ReadInt32(item, 144) != ClassifyDrop || detail == IntPtr.Zero ||
            (flags & (RemoteAddressSet | AppIdSet)) != (RemoteAddressSet | AppIdSet) ||
            (ushort)Marshal.ReadInt16(detail, 8) is not (ConnectV4 or ConnectV6)) return null;
        var size = Marshal.ReadInt32(item, 64);
        var name = Marshal.ReadIntPtr(item, 72);
        if (name == IntPtr.Zero || size is < 2 or > 65536) return null;
        // An IPv4 address is a number, an IPv6 address the bytes as they are sent.
        var address = new byte[Marshal.ReadInt32(item, 12) == 0 ? 4 : 16];
        Marshal.Copy(item + 36, address, 0, address.Length);
        if (address.Length == 4) Array.Reverse(address);
        return new(DateTimeOffset.FromFileTime(Marshal.ReadInt64(item)), Marshal.PtrToStringUni(name, size / 2).TrimEnd('\0'),
            Marshal.ReadByte(item, 16), new IPAddress(address), (ushort)Marshal.ReadInt16(item, 54), Marshal.ReadInt32(detail, 12) != 0);
    }

    public void Dispose()
    {
        Observers.TryRemove(_id, out _);
        // Two threads can end the gateway at the same moment. The callback must never wait for this lock.
        lock (_closing)
        {
            if (_events != IntPtr.Zero) FwpmNetEventUnsubscribe0(_engine, _events);
            _events = IntPtr.Zero;
            if (_engine != IntPtr.Zero) FwpmEngineClose0(_engine);
            _engine = IntPtr.Zero;
        }
    }

    private static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception(unchecked((int)error));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallback(nint id, IntPtr item);

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public Guid Key;
        public IntPtr Name, Description;
        public uint Flags, TransactionWaitMilliseconds, ProcessId;
        public IntPtr Sid, Username;
        public int KernelMode;
    }

    // Without a template every event matches.
    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription
    {
        public IntPtr Template;
        public uint Flags;
        public Guid SessionKey;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmEngineOpen0(string? server, uint authentication, IntPtr identity, ref Session session, out IntPtr engine);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engine);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineGetOption0(IntPtr engine, int option, out IntPtr value);
    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr memory);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmNetEventSubscribe0(IntPtr engine, ref Subscription subscription, EventCallback callback,
        nint context, out IntPtr events);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmNetEventUnsubscribe0(IntPtr engine, IntPtr events);
}
