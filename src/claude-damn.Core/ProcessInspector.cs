using System.Diagnostics;
using System.Management;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ClaudeDamn.Core;

internal readonly record struct RawProcessEntry(int ProcessId, int ParentProcessId, string Name);

public sealed class WindowsProcessInspector : IProcessInspector
{
    public IReadOnlyList<ProcessInfo> FindClaudeProcessTree() => FindTree([]);

    /// <summary>Empty when the process has ended or cannot be read.</summary>
    public static string PathOf(int processId) => ProcessSnapshot.InspectProcess(processId).Path;

    // Gateway authorization joins both groups, but only accepts explicitly covered paths. Programs opened
    // from Claude inherit the gateway address for Git, so they stay listed here.
    public IReadOnlyList<ProcessInfo> FindGatewayProcessTree(IReadOnlyList<string> cliPaths) =>
        FindTree(cliPaths, includeOpened: true);

    /// <summary>The processes whose connections are checked: Desktop, the covered CLI sessions and what they run.</summary>
    internal static IReadOnlyList<ProcessInfo> FindCheckedProcessTree(IReadOnlyList<string> cliPaths) => FindTree(cliPaths);

    public IReadOnlyList<ProcessInfo> FindCliProcessTree() => ClaudeInstallDiscovery.SelectedCliScope() switch
    {
        GatewayCliScope.T3Only => FindT3ProcessTree(),
        GatewayCliScope.All => FindTree(ClaudeCliLauncher.InstalledPaths(), cliOnly: true),
        _ => []
    };

    public IReadOnlyList<ProcessInfo> FindT3ProcessTree() =>
        FindTree([T3CodeLauncher.DedicatedExecutable], cliOnly: true, includeT3Code: false);

    private static IReadOnlyList<ProcessInfo> FindTree(IReadOnlyList<string> cliPaths, bool cliOnly = false,
        bool includeT3Code = true, bool includeOpened = false)
    {
        var rawEntries = ProcessSnapshot.ReadRawEntries();
        if (rawEntries.Count == 0)
        {
            return Array.Empty<ProcessInfo>();
        }

        var currentSid = OperatingSystem.IsWindows()
            ? WindowsIdentity.GetCurrent().User?.Value ?? string.Empty
            : string.Empty;
        var isWindowProgram = includeOpened ? null : ProcessSnapshot.CreateWindowProgramLookup();
        // Being left over is a reason to be checked, never one to be let through the gateway.
        var leftovers = includeOpened ? null : ClaudeLeftovers.Create();
        return cliOnly
            ? FilterCliTree(rawEntries, ProcessSnapshot.InspectProcess, currentSid, cliPaths, includeT3Code, isWindowProgram,
                ProcessSnapshot.ConsoleHostOf, leftovers)
            : FilterClaudeTree(rawEntries, ProcessSnapshot.InspectProcess, currentSid, cliPaths, isWindowProgram: isWindowProgram,
                consoleHost: ProcessSnapshot.ConsoleHostOf, leftovers: leftovers);
    }

    // These have no window of their own. They run scripts and MCP servers for Claude without showing a console.
    private static readonly string[] BackgroundHosts = ["conhost.exe", "javaw.exe", "pyw.exe", "uvw.exe", "wscript.exe"];

    /// <summary>
    /// WPS, a browser or an editor that Claude opened is the user's program, as if Explorer had opened it. Its connections
    /// are not Claude's, and stopping Claude must not close it. Command line programs, Claude's own files and anything
    /// that cannot be read stay with Claude.
    /// </summary>
    internal static bool IsOpenedProgram(string name, string path, Func<string, bool> isWindowProgram) =>
        !IsClaudeName(name) && !IsClaudePath(path) &&
        !name.StartsWith("pythonw", StringComparison.OrdinalIgnoreCase) &&
        !BackgroundHosts.Contains(name, StringComparer.OrdinalIgnoreCase) && isWindowProgram(path);

    // In dedicated mode the host can also contain an ordinary terminal running an unrelated CLI.
    // Only the fixed image path is then a root, even for emergency termination.
    // Whatever the Desktop tree already holds stays there, so closing one side never closes the other.
    internal static IReadOnlyList<ProcessInfo> FilterCliTree(
        IReadOnlyList<RawProcessEntry> entries,
        Func<int, (string Path, string Sid)> inspector,
        string currentSid,
        IReadOnlyList<string> cliPaths, bool includeT3Code = true, Func<string, bool>? isWindowProgram = null,
        Func<int, int>? consoleHost = null, ClaudeLeftovers? leftovers = null)
    {
        var inspected = new Dictionary<int, (string Path, string Sid)>();
        (string Path, string Sid) Inspect(int pid) =>
            inspected.TryGetValue(pid, out var known) ? known : inspected[pid] = inspector(pid);
        var hosts = new Dictionary<int, int>();
        int Host(int pid) => hosts.TryGetValue(pid, out var known) ? known : hosts[pid] = consoleHost!(pid);
        Func<int, int>? host = consoleHost == null ? null : Host;
        var desktop = FilterClaudeTree(entries, Inspect, currentSid, isWindowProgram: isWindowProgram, consoleHost: host, leftovers: leftovers)
            .Select(process => process.ProcessId).ToHashSet();
        // What Desktop left behind stays out of here, also after Desktop itself was closed.
        return FilterClaudeTree(entries, Inspect, currentSid, cliPaths, includeT3Code, dedicated: !includeT3Code, isWindowProgram, host,
                leftovers == null ? null : leftovers with { IsDesktop = _ => false })
            .Where(process => !desktop.Contains(process.ProcessId))
            .Select(process => IsClaudeName(process.Name) && !string.IsNullOrEmpty(process.Path) &&
                !cliPaths.Contains(process.Path, StringComparer.OrdinalIgnoreCase)
                    ? process with { UncoveredCli = true } : process).ToArray();
    }

    /// <summary>True when <paramref name="process"/> is a Desktop executable or runs below one.</summary>
    public static bool BelongsToDesktop(ProcessInfo process, IReadOnlyList<ProcessInfo> tree) =>
        BelongsToDesktop(process, tree, ProcessSnapshot.IsWindowProgram);

    internal static bool BelongsToDesktop(ProcessInfo process, IReadOnlyList<ProcessInfo> tree,
        Func<string, bool> isWindowProgram)
    {
        var cli = false;
        // Parent IDs can be reused and form a loop, so the walk is bounded by the tree size.
        for (var depth = 0; depth < tree.Count; depth++)
        {
            if (IsClaudeName(process.Name))
            {
                if (IsClaudePath(process.Path)) return true;
                cli = true;
            }
            if (tree.FirstOrDefault(p => p.ProcessId == process.ParentProcessId) is not { } parent) return false;
            // A CLI in the terminal of an editor opened from Desktop is a session of its own, as in FilterCliTree.
            if (cli && IsOpenedProgram(parent.Name, parent.Path, isWindowProgram)) return false;
            process = parent;
        }
        return false;
    }

    private static bool IsClaudeName(string name) =>
        name.Equals("Claude", StringComparison.OrdinalIgnoreCase) || name.Equals("Claude.exe", StringComparison.OrdinalIgnoreCase);

    // Protect the host, its other providers and the guard, even if launched by a monitored session.
    private static bool IsGuard(string name) =>
        T3CodeLauncher.IsHostName(name) ||
        name.Equals(InstallationIdentity.Id + ".App.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(InstallationIdentity.HelperFile, StringComparison.OrdinalIgnoreCase);

    // Pin the process before checking the live owner and image. Never recursively kill a host
    // (or the Desktop it opened) when the other group is blocked.
    public static bool TryTerminateOwned(ProcessInfo expected) =>
        TryStopOwned(expected, sessionId: null, force: true);

    internal static bool TryStopOwned(ProcessInfo expected, int? sessionId, bool force)
    {
        if (expected.ProcessId <= 4 || expected.ProcessId == Environment.ProcessId || IsGuard(expected.Name) ||
            string.IsNullOrWhiteSpace(expected.Path) || string.IsNullOrWhiteSpace(expected.UserSid)) return false;
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            if (current.User?.Value != expected.UserSid) return false;
            using var process = Process.GetProcessById(expected.ProcessId);
            _ = process.SafeHandle;
            if (sessionId.HasValue && process.SessionId != sessionId.Value) return false;
            if (ProcessSnapshot.InspectProcess(expected.ProcessId) != (expected.Path, expected.UserSid)) return false;
            if (!force) return process.CloseMainWindow();
            process.Kill();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }

    /// <summary>Desktop, every Claude Code session of the current user, and what they run. Not the programs they opened.</summary>
    public static IReadOnlyList<ProcessInfo> FindAllClaude() =>
        FindTree(FindCurrentUserCliProcesses().Select(process => process.Path).Where(path => path.Length > 0).ToArray());

    /// <summary>Ends everything <see cref="FindAllClaude"/> finds. Returns how many could not be ended.</summary>
    public static Task<int> StopAllClaudeAsync() => Task.Run(() => StopAllAsync(FindAllClaude, TryTerminateOwned));

    internal static async Task<int> StopAllAsync(Func<IReadOnlyList<ProcessInfo>> find, Func<ProcessInfo, bool> terminate)
    {
        // More than once, because a session can start another process while it is being ended.
        for (var pass = 0; ; pass++)
        {
            var running = find();
            if (running.Count == 0 || pass == 3) return running.Count;
            foreach (var process in running) terminate(process);
            await Task.Delay(200);
        }
    }

    // Covers "T3 Code.exe" and the channel builds such as "T3 Code (Beta).exe".
    private static bool RunsUnderT3Code(RawProcessEntry entry, IReadOnlyList<RawProcessEntry> entries)
    {
        for (var depth = 0; depth < 32; depth++)
        {
            var parent = entries.FirstOrDefault(e => e.ProcessId == entry.ParentProcessId);
            if (parent.ProcessId == 0 || parent.ProcessId == entry.ProcessId) return false;
            if (T3CodeLauncher.IsHostName(parent.Name)) return true;
            entry = parent;
        }
        return false;
    }

    internal static IReadOnlyList<ProcessInfo> FilterClaudeTree(
        IReadOnlyList<RawProcessEntry> entries,
        Func<int, (string Path, string Sid)> inspector,
        string currentSid,
        IReadOnlyList<string>? cliPaths = null,
        bool includeT3Code = false, bool dedicated = false, Func<string, bool>? isWindowProgram = null,
        Func<int, int>? consoleHost = null, ClaudeLeftovers? leftovers = null)
    {
        // An exiting process has no readable path. T3 Code starts many short CLI probes, and one
        // that is just exiting must not be reported as a running Desktop.
        bool IsRoot(RawProcessEntry entry, string path) =>
            IsClaudePath(path) && !(string.IsNullOrWhiteSpace(path) && RunsUnderT3Code(entry, entries)) ||
            cliPaths?.Contains(path, StringComparer.OrdinalIgnoreCase) == true ||
            includeT3Code && RunsUnderT3Code(entry, entries);

        // Phase 1: Pure in-memory filter on process name + parent-child graph (zero OpenProcess syscalls on unrelated PIDs)
        var candidateRoots = new List<RawProcessEntry>();
        foreach (var entry in entries)
        {
            if (IsClaudeName(entry.Name))
            {
                candidateRoots.Add(entry);
            }
        }

        if (candidateRoots.Count == 0)
        {
            return Array.Empty<ProcessInfo>();
        }

        var verifiedRootIds = new HashSet<int>();
        var inspectedCache = new Dictionary<int, (string Path, string Sid)>();
        (string Path, string Sid) Inspect(int pid) =>
            inspectedCache.TryGetValue(pid, out var known) ? known : inspectedCache[pid] = inspector(pid);
        foreach (var root in candidateRoots)
        {
            var inspected = Inspect(root.ProcessId);
            if (IsRoot(root, inspected.Path) &&
                (string.IsNullOrEmpty(inspected.Sid) ||
                 string.IsNullOrEmpty(currentSid) ||
                 string.Equals(inspected.Sid, currentSid, StringComparison.OrdinalIgnoreCase)))
            {
                verifiedRootIds.Add(root.ProcessId);
            }
        }

        if (verifiedRootIds.Count == 0)
        {
            return Array.Empty<ProcessInfo>();
        }

        var treeIds = new HashSet<int>(verifiedRootIds);
        // A shell tool can start a second Claude installation. Do not adopt
        // that installation or its descendants into the dedicated account.
        bool Belongs(RawProcessEntry entry) =>
            !IsGuard(entry.Name) &&
            !(dedicated && IsClaudeName(entry.Name) && !verifiedRootIds.Contains(entry.ProcessId)) &&
            !(isWindowProgram != null && IsOpenedProgram(entry.Name, Inspect(entry.ProcessId).Path, isWindowProgram));
        void AddChildren()
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var entry in entries)
                {
                    if (treeIds.Contains(entry.ParentProcessId) && !treeIds.Contains(entry.ProcessId) && Belongs(entry))
                    {
                        treeIds.Add(entry.ProcessId);
                        changed = true;
                    }
                }
            }
        }
        AddChildren();

        // A server that a finished command left in the background. The console host of that command is found here too,
        // and leads to the Git Bash programs, which do not show the value themselves.
        if (leftovers != null)
        {
            var running = entries.Select(entry => entry.ProcessId).ToHashSet();
            var found = entries.Where(entry => !treeIds.Contains(entry.ProcessId) && !running.Contains(entry.ParentProcessId) &&
                Belongs(entry) && leftovers.Owns(entry.ProcessId, cliPaths ?? [])).Select(entry => entry.ProcessId).ToArray();
            treeIds.UnionWith(found);
            if (found.Length > 0) AddChildren();
        }

        // The programs of Git Bash itself, its ssh.exe included, are started by a copy of the shell that ends at
        // once, so their parent is gone. They still use the hidden console that Claude's shell runs in.
        var adopted = new Dictionary<int, int>();
        if (consoleHost != null)
        {
            var consoles = entries.Where(entry => treeIds.Contains(entry.ProcessId) &&
                entry.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)).Select(entry => entry.ProcessId).ToHashSet();
            if (consoles.Count > 0)
            {
                foreach (var entry in entries)
                {
                    if (treeIds.Contains(entry.ProcessId)) continue;
                    var host = consoleHost(entry.ProcessId);
                    if (!consoles.Contains(host) || !Belongs(entry)) continue;
                    treeIds.Add(entry.ProcessId);
                    adopted[entry.ProcessId] = host;
                }
                if (adopted.Count > 0) AddChildren();
            }
        }

        // Phase 2: Inspect only the small handful of processes belonging to the verified Claude process tree
        var result = new List<ProcessInfo>(treeIds.Count);
        foreach (var entry in entries)
        {
            if (!treeIds.Contains(entry.ProcessId))
            {
                continue;
            }

            var inspected = Inspect(entry.ProcessId);
            if (string.IsNullOrEmpty(inspected.Sid) ||
                string.IsNullOrEmpty(currentSid) ||
                string.Equals(inspected.Sid, currentSid, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new ProcessInfo(entry.ProcessId, adopted.GetValueOrDefault(entry.ProcessId, entry.ParentProcessId),
                    entry.Name, inspected.Path, inspected.Sid));
            }
        }

        return result;
    }

    /// <summary>CLI sessions that have to end before Desktop's data folder can be swapped.</summary>
    internal static IReadOnlyList<ProcessInfo> FindCliBlockingSwitch() =>
        // Desktop is read second, so that a session it has just started is recognized as its own.
        BlockingSwitch(FindCurrentUserCliProcesses(), new WindowsProcessInspector().FindClaudeProcessTree());

    // The sessions Desktop started end with it. T3 Code's program has an account and a folder of its own.
    internal static IReadOnlyList<ProcessInfo> BlockingSwitch(
        IReadOnlyList<ProcessInfo> cli, IReadOnlyList<ProcessInfo> desktop) =>
        cli.Where(process => !process.Path.Equals(T3CodeLauncher.DedicatedExecutable, StringComparison.OrdinalIgnoreCase) &&
            desktop.All(member => member.ProcessId != process.ProcessId)).ToArray();

    internal static IReadOnlyList<ProcessInfo> FindCurrentUserCliProcesses()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<ProcessInfo>();
        }

        var rawEntries = ProcessSnapshot.ReadRawEntries();
        var currentSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        var result = new List<ProcessInfo>();

        foreach (var entry in rawEntries)
        {
            if (!entry.Name.Equals("claude", StringComparison.OrdinalIgnoreCase) &&
                !entry.Name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (path, sid) = ProcessSnapshot.InspectProcess(entry.ProcessId);
            if (IsDesktopElectronPath(path))
            {
                continue;
            }

            if (string.IsNullOrEmpty(sid) || string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new ProcessInfo(entry.ProcessId, entry.ParentProcessId, entry.Name, path, sid));
            }
        }

        return result;
    }

    internal static bool IsDesktopElectronPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\AnthropicClaude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\Programs\\Claude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\WindowsApps\\Claude_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClaudePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\AnthropicClaude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\Programs\\Claude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\Claude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\WindowsApps\\Claude_", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class WindowsClaudeProcessMonitor : IDisposable
{
    private ManagementEventWatcher? _startWatcher;
    private ManagementEventWatcher? _stopWatcher;

    public event EventHandler? Changed;

    public bool IsRunning { get; private set; }

    public string? StartError { get; private set; }

    public bool TryStart()
    {
        if (IsRunning)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            StartError = "当前系统不是 Windows";
            return false;
        }

        try
        {
            _startWatcher = CreateWatcher("Win32_ProcessStartTrace");
            _stopWatcher = CreateWatcher("Win32_ProcessStopTrace");
            _startWatcher.EventArrived += OnProcessEvent;
            _stopWatcher.EventArrived += OnProcessEvent;
            _startWatcher.Start();
            _stopWatcher.Start();
            IsRunning = true;
            StartError = null;
            return true;
        }
        catch (Exception exception)
        {
            StartError = exception.Message;
            DisposeWatchers();
            return false;
        }
    }

    public void Dispose()
    {
        DisposeWatchers();
        GC.SuppressFinalize(this);
    }

    private static ManagementEventWatcher CreateWatcher(string traceClass) =>
        new(new WqlEventQuery(
            $"SELECT ProcessID, ProcessName FROM {traceClass} " +
            "WHERE ProcessName = 'Claude.exe' OR " +
            "ProcessName = 'Claude' OR " +
            "ProcessName = 'Claude Desktop.exe'"));

    private void OnProcessEvent(object sender, EventArrivedEventArgs e) =>
        Changed?.Invoke(this, EventArgs.Empty);

    private void DisposeWatchers()
    {
        foreach (var watcher in new[] { _startWatcher, _stopWatcher })
        {
            if (watcher is null)
            {
                continue;
            }

            watcher.EventArrived -= OnProcessEvent;
            try
            {
                watcher.Stop();
            }
            catch
            {
            }

            watcher.Dispose();
        }

        _startWatcher = null;
        _stopWatcher = null;
        IsRunning = false;
    }
}

internal static class ProcessSnapshot
{
    public static IReadOnlyList<RawProcessEntry> ReadRawEntries()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<RawProcessEntry>();
        }

        var result = new List<RawProcessEntry>();
        using var snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.TH32CS_SNAPPROCESS,
            0);

        if (snapshot.IsInvalid)
        {
            return result;
        }

        var entry = new NativeMethods.PROCESSENTRY32
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32>()
        };

        if (!NativeMethods.Process32First(snapshot, ref entry))
        {
            return result;
        }

        do
        {
            result.Add(new RawProcessEntry(
                (int)entry.th32ProcessID,
                (int)entry.th32ParentProcessID,
                entry.szExeFile.TrimEnd('\0')));
        }
        while (NativeMethods.Process32Next(snapshot, ref entry));

        return result;
    }

    /// <summary>
    /// Opens a single PROCESS_QUERY_LIMITED_INFORMATION handle to query both the full image path
    /// (via QueryFullProcessImageNameW, avoiding MainModule/EnumProcessModulesEx overhead) and user SID.
    /// </summary>
    public static (string Path, string Sid) InspectProcess(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 4)
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            using var handle = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                (uint)processId);
            if (handle.IsInvalid)
            {
                return (string.Empty, string.Empty);
            }

            var path = QueryImagePath(handle);
            var sid = QueryProcessSid(handle);
            return (path, sid);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>The process that runs this one's console. 0 when it has none or cannot be read.</summary>
    internal static int ConsoleHostOf(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 4) return 0;
        using var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        // The two low bits are flags. A process without a console can show the value of its parent, so the caller
        // must check that the answer is a console host.
        return !handle.IsInvalid && NativeMethods.NtQueryInformationProcess(handle, NativeMethods.ProcessConsoleHostProcess,
            out IntPtr host, IntPtr.Size, out _) == 0 ? (int)(host.ToInt64() & ~3L) : 0;
    }

    // Many processes can share an image. Reuse the answer only within one snapshot,
    // since a later process may use a different executable at the same path.
    internal static Func<string, bool> CreateWindowProgramLookup()
    {
        var images = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        return path => images.TryGetValue(path, out var known) ? known : images[path] = IsWindowProgram(path);
    }

    // The PE subsystem describes the image even when it has no visible window yet.
    public static bool IsWindowProgram(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var program = new PEReader(file);
            return program.PEHeaders.PEHeader?.Subsystem == Subsystem.WindowsGui;
        }
        catch
        {
            return false;
        }
    }

    private static string QueryImagePath(SafeProcessHandle handle)
    {
        var capacity = 1024;
        var buffer = new StringBuilder(capacity);
        return NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref capacity)
            ? buffer.ToString(0, capacity)
            : string.Empty;
    }

    private static string QueryProcessSid(SafeProcessHandle handle)
    {
        if (!NativeMethods.OpenProcessToken(handle, NativeMethods.TOKEN_QUERY, out var token))
        {
            return string.Empty;
        }

        using (token)
        {
            var length = 0;
            NativeMethods.GetTokenInformation(token, 1, IntPtr.Zero, 0, out length);
            if (length <= 0)
            {
                return string.Empty;
            }

            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!NativeMethods.GetTokenInformation(token, 1, buffer, length, out _))
                {
                    return string.Empty;
                }

                var tokenUser = Marshal.PtrToStructure<NativeMethods.TOKEN_USER>(buffer);
                return new SecurityIdentifier(tokenUser.User.Sid).Value;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}

internal static class NativeMethods
{
    public const uint TH32CS_SNAPPROCESS = 0x00000002;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_VM_READ = 0x0010;
    public const uint TOKEN_QUERY = 0x0008;
    public const int ProcessConsoleHostProcess = 49;

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(
        SafeProcessHandle process,
        int informationClass,
        out IntPtr information,
        int informationLength,
        out int returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(
        SafeProcessHandle process,
        int informationClass,
        out PROCESS_BASIC_INFORMATION information,
        int informationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReadProcessMemory(
        SafeProcessHandle process,
        IntPtr address,
        ref byte buffer,
        nint size,
        out nint read);

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeSnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32First(SafeSnapshotHandle snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32Next(SafeSnapshotHandle snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeProcessHandle OpenProcess(
        uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageName(
        SafeProcessHandle process,
        uint flags,
        StringBuilder exeName,
        ref int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(
        SafeProcessHandle process,
        uint access,
        out SafeTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetTokenInformation(
        SafeTokenHandle token,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_USER
    {
        public SID_AND_ATTRIBUTES User;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }
}

internal sealed class SafeProcessHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeProcessHandle() : base(true)
    {
    }

    protected override bool ReleaseHandle() => CloseHandle(handle);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class SafeTokenHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeTokenHandle() : base(true)
    {
    }

    protected override bool ReleaseHandle() => CloseHandle(handle);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class SafeSnapshotHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeSnapshotHandle() : base(true)
    {
    }

    protected override bool ReleaseHandle() => CloseHandle(handle);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
