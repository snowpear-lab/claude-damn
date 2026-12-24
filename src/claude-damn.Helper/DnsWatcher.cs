using ClaudeDamn.Core;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ClaudeDamn.Helper;

/// <summary>One event of the Windows DNS client. <c>Server</c> is set when the query left for that DNS server.</summary>
internal sealed record DnsEvent(int ProcessId, string Host, string? Server, DateTimeOffset At);

/// <summary>
/// Lists the names Claude asks the system DNS service for. That service sends the queries itself, so the WFP rules
/// for Claude never see them. Windows reports the asking process, and only Claude's own lookups are kept.
/// </summary>
internal sealed class DnsWatcher : IDisposable
{
    internal const int MaxLookups = 32;
    // Asked for without network access. Seeing it proves that events arrive.
    internal const string Marker = "claude-damn.invalid";
    private const string SessionName = "claude-damn-dns";
    private readonly Func<int, bool?> _isCli;
    private readonly Func<string, bool> _isClaudeHost;
    private readonly Dictionary<(string Host, bool Cli), DnsLookup> _lookups = new();
    private readonly ManualResetEventSlim _stop = new();
    private DateTimeOffset _since = DateTimeOffset.UtcNow;
    private bool _listening;
    private string _error = "";

    /// <param name="isCli">True for the standalone CLI, false for Desktop, null for any other process.</param>
    /// <param name="isClaudeHost">Names that are never dropped to make room.</param>
    internal DnsWatcher(Func<int, bool?> isCli, Func<string, bool> isClaudeHost) => (_isCli, _isClaudeHost) = (isCli, isClaudeHost);

    public static DnsWatcher Start(Func<int, bool?> isCli, Func<string, bool> isClaudeHost)
    {
        var watcher = new DnsWatcher(isCli, isClaudeHost);
        new Thread(watcher.Listen) { IsBackground = true, Name = "DNS events" }.Start();
        return watcher;
    }

    public DnsWatch Snapshot()
    {
        lock (_lookups)
            return new(_since, _listening, _lookups.Values.OrderByDescending(l => l.Last).ToArray(), _error);
    }

    private void Listen()
    {
        do
        {
            var error = "DNS 监听已中断，30 秒后重试";
            try
            {
                DnsTrace.Start(SessionName);
                if (_stop.IsSet) DnsTrace.Stop(SessionName);
                // Windows turns the events on in the background, so the first questions can be missed.
                using var ask = new Timer(_ => { if (!Snapshot().Listening) DnsTrace.Ask(Marker); }, null, 0, 1000);
                DnsTrace.Read(SessionName, file: false, Observe);
            }
            catch (Win32Exception ex) { error = $"无法监听 Windows DNS 事件（错误 {ex.NativeErrorCode}）"; }
            lock (_lookups) { _listening = false; _error = error; }
        } while (!_stop.Wait(TimeSpan.FromSeconds(30)));
    }

    internal void Observe(DnsEvent item)
    {
        if (item.ProcessId == Environment.ProcessId)
        {
            lock (_lookups)
                if (item.Host == Marker && !_listening) (_listening, _since, _error) = (true, item.At, "");
            return;
        }
        // Names without a dot, such as localhost, are not looked up on the internet.
        if (!item.Host.Contains('.') || item.Host.EndsWith(".localhost") || _isCli(item.ProcessId) is not { } cli) return;
        lock (_lookups)
        {
            var key = (item.Host, cli);
            if (!_lookups.TryGetValue(key, out var known))
            {
                if (_lookups.Count == MaxLookups)
                {
                    // Websites opened inside Claude Desktop must not crowd out Claude's own names.
                    var oldest = _lookups.Values.OrderBy(lookup => lookup.Last).FirstOrDefault(lookup => !_isClaudeHost(lookup.Host));
                    if (oldest == null) return;
                    _lookups.Remove((oldest.Host, oldest.Cli));
                }
                known = new(item.Host, cli, 0, item.At, item.At, []);
            }
            // One lookup asks for IPv4 and IPv6 addresses separately.
            var repeated = known.Count > 0 && item.At - known.Last < TimeSpan.FromMilliseconds(100);
            _lookups[key] = item.Server is not { } server ? known with { Count = known.Count + (repeated ? 0 : 1), Last = item.At }
                : known.Servers.Contains(server) ? known : known with { Servers = [.. known.Servers, server] };
        }
    }

    public void Dispose()
    {
        _stop.Set();
        DnsTrace.Stop(SessionName);
    }

    /// <summary>A session outlives a helper that was killed.</summary>
    public static void RemoveSession() => DnsTrace.Stop(SessionName);
}

/// <summary>The Microsoft-Windows-DNS-Client events of an event tracing session. Offsets are those of 64-bit Windows.</summary>
internal static class DnsTrace
{
    internal static readonly Guid Provider = new("1c95126e-7eea-49a9-a3fe-a378b03ddb4d");
    private const ulong Operational = 0x8000000000000000;
    private const int PropertiesSize = 120, NameBytes = 1024;

    public static void Start(string name)
    {
        var error = StartTraceW(out var session, name, Properties());
        if (error == 183)
        {
            Stop(name);
            error = StartTraceW(out session, name, Properties());
        }
        if (error == 0)
        {
            error = EnableTraceEx2(session, Provider, 1, 4, Operational, 0, 0, IntPtr.Zero);
            if (error != 0) Stop(name);
        }
        if (error != 0) throw new Win32Exception((int)error);
    }

    public static void Stop(string name) => ControlTraceW(0, name, Properties(), 1);

    // Real time, flushed every second, so the asking process is normally still running when its event is read.
    private static byte[] Properties()
    {
        var data = new byte[PropertiesSize + 2 * NameBytes];
        void Set(int offset, int value) => BitConverter.TryWriteBytes(data.AsSpan(offset), value);
        Set(0, data.Length);
        Set(40, 1); // QPC timestamps
        Set(44, 0x20000); // WNODE_FLAG_TRACED_GUID
        Set(48, 64); // KB for each buffer
        Set(64, 0x100); // EVENT_TRACE_REAL_TIME_MODE
        Set(68, 1);
        Set(112, PropertiesSize + NameBytes);
        Set(116, PropertiesSize);
        return data;
    }

    /// <summary>Returns when the session stops or the file ends.</summary>
    public static void Read(string source, bool file, Action<DnsEvent> observe)
    {
        EventCallback callback = record =>
        {
            // Nothing may be thrown into the tracing library.
            try { if (Parse(record) is { } item) observe(item); }
            catch (Exception) { }
        };
        var name = Marshal.StringToHGlobalUni(source);
        var log = Marshal.AllocHGlobal(448);
        try
        {
            Marshal.Copy(new byte[448], 0, log, 448);
            Marshal.WriteIntPtr(log, file ? 0 : 8, name);
            Marshal.WriteInt32(log, 28, 0x10000000 | (file ? 0 : 0x100)); // event records, real time
            Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(callback));
            var trace = OpenTraceW(log);
            if (trace == ulong.MaxValue) throw new Win32Exception();
            var error = ProcessTrace([trace], 1, IntPtr.Zero, IntPtr.Zero);
            CloseTrace(trace);
            if (error != 0) throw new Win32Exception((int)error);
        }
        finally
        {
            GC.KeepAlive(callback);
            Marshal.FreeHGlobal(log);
            Marshal.FreeHGlobal(name);
        }
    }

    private static DnsEvent? Parse(IntPtr record)
    {
        var id = Marshal.ReadInt16(record, 40);
        // 3006: a process asks for a name. 3010: the DNS service sends the query to a server on behalf of a process.
        if (id is not (3006 or 3010)) return null;
        var data = new byte[(ushort)Marshal.ReadInt16(record, 86)];
        Marshal.Copy(Marshal.ReadIntPtr(record, 96), data, 0, data.Length);
        var offset = 0;
        var host = Text(data, ref offset).TrimEnd('.').ToLowerInvariant();
        var process = Marshal.ReadInt32(record, 12);
        string? server = null;
        if (id == 3010)
        {
            offset += 4;
            server = Text(data, ref offset);
            // Older versions of the event do not name the asking process.
            if (data.Length < offset + 4) return null;
            process = BitConverter.ToInt32(data, offset);
        }
        return new(process, host, server, DateTimeOffset.FromFileTime(Marshal.ReadInt64(record, 16)));
    }

    private static string Text(byte[] data, ref int offset)
    {
        var chars = MemoryMarshal.Cast<byte, char>(data.AsSpan(offset));
        var length = chars.IndexOf('\0');
        if (length < 0) throw new InvalidDataException();
        offset += 2 * (length + 1);
        return new(chars[..length]);
    }

    /// <summary>Looks a name up in the local cache only. Nothing is sent.</summary>
    public static void Ask(string host)
    {
        const uint noWireQuery = 0x10;
        if (DnsQuery_W(host, 1, noWireQuery, IntPtr.Zero, out var records, IntPtr.Zero) == 0) DnsFree(records, 1);
    }

    private delegate void EventCallback(IntPtr record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint StartTraceW(out ulong session, string name, [In, Out] byte[] properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTraceW(ulong session, string name, [In, Out] byte[] properties, uint control);
    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong session, in Guid provider, uint control, byte level, ulong any, ulong all,
        uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern ulong OpenTraceW(IntPtr log);
    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] traces, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong trace);
    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery_W(string name, ushort type, uint options, IntPtr servers, out IntPtr records, IntPtr reserved);
    [DllImport("dnsapi.dll")]
    private static extern void DnsFree(IntPtr records, int freeType);
}
