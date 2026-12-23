using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClaudeDamn.Core;

/// <summary>
/// Task Scheduler starts programs with low CPU, disk and memory priority by default. On a busy PC the
/// helper then answers seconds late, counts as offline, and a healthy Claude is ended.
/// </summary>
public static class ProcessPriority
{
    internal const int Io = 33, Memory = 39;

    public static void UseNormal()
    {
        using var current = Process.GetCurrentProcess();
        current.PriorityClass = ProcessPriorityClass.Normal;
        // The class leaves these two low, and Windows has no documented call for the disk priority.
        NtSetInformationProcess(current.Handle, Io, 2, sizeof(int));
        NtSetInformationProcess(current.Handle, Memory, 5, sizeof(int));
    }

    [DllImport("ntdll.dll")]
    internal static extern int NtSetInformationProcess(IntPtr process, int kind, in int value, int size);
}
