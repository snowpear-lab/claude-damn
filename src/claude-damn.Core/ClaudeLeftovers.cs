using System.Runtime.InteropServices;

namespace ClaudeDamn.Core;

/// <summary>
/// Finds programs that a finished command of Claude left running, such as a development server started in the
/// background. Their parent is gone, so the process list alone cannot tell who started them. Claude Code gives every
/// command the path of its own program, and that value stays with the process.
/// </summary>
/// <param name="StartedBy">Path of the Claude Code that started a process. Empty when there is none.</param>
/// <param name="IsDesktop">Whether that path is the Claude Code inside Desktop.</param>
internal sealed record ClaudeLeftovers(Func<int, string> StartedBy, Func<string, bool> IsDesktop)
{
    private const string Mark = "CLAUDE_CODE_EXECPATH=";
    private const int MaxEnvironment = 1024 * 1024;

    public static ClaudeLeftovers Create()
    {
        var known = new Dictionary<int, string>();
        var folders = new Lazy<string[]>(() => ClaudeInstallDiscovery.Discover().DataPaths
            .Select(path => Path.Combine(path, "claude-code") + Path.DirectorySeparatorChar).ToArray());
        return new(id => known.TryGetValue(id, out var path) ? path : known[id] = StarterOf(id),
            path => folders.Value.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)));
    }

    public bool Owns(int processId, IReadOnlyList<string> cliPaths) => StartedBy(processId) is { Length: > 0 } path &&
        (IsDesktop(path) || cliPaths.Contains(path, StringComparer.OrdinalIgnoreCase));

    /// <summary>Reads this one variable from another process. Nothing else in its environment is kept.</summary>
    internal static string StarterOf(int processId)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || processId <= 4) return "";
        using var handle = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_INFORMATION | NativeMethods.PROCESS_VM_READ, false, (uint)processId);
        if (handle.IsInvalid) return "";

        bool Read(long address, Span<byte> into) => address != 0 &&
            NativeMethods.ReadProcessMemory(handle, (IntPtr)address, ref MemoryMarshal.GetReference(into), into.Length, out var read) &&
            read == into.Length;
        long Pointer(long address)
        {
            Span<byte> value = stackalloc byte[8];
            return Read(address, value) ? MemoryMarshal.Read<long>(value) : 0;
        }

        // PEB, its process parameters, and there the environment block with its size.
        if (NativeMethods.NtQueryInformationProcess(handle, 0, out NativeMethods.PROCESS_BASIC_INFORMATION basic,
                Marshal.SizeOf<NativeMethods.PROCESS_BASIC_INFORMATION>(), out _) != 0) return "";
        var parameters = Pointer(basic.PebBaseAddress.ToInt64() + 0x20);
        if (parameters == 0) return "";
        var size = Pointer(parameters + 0x3F0);
        if (size is < 2 or > MaxEnvironment) return "";
        var block = new byte[size & ~1L];
        try { return Read(Pointer(parameters + 0x80), block) ? Find(MemoryMarshal.Cast<byte, char>(block)) : ""; }
        finally { Array.Clear(block); }
    }

    internal static string Find(ReadOnlySpan<char> block)
    {
        while (block.Length > 0)
        {
            var end = block.IndexOf('\0');
            var entry = end < 0 ? block : block[..end];
            if (entry.StartsWith(Mark, StringComparison.OrdinalIgnoreCase)) return entry[Mark.Length..].ToString();
            if (end <= 0) break;
            block = block[(end + 1)..];
        }
        return "";
    }
}
