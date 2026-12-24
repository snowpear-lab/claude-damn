using System.ComponentModel;
using System.Diagnostics;

namespace ClaudeDamn.Helper;

/// <summary>
/// Runs <paramref name="closed"/> once the app is gone, however it ended. Every request of the app names its process,
/// so a restarted helper follows it again.
/// </summary>
internal sealed class AppExitWatch(string processName, Func<Task> closed)
{
    private readonly object _gate = new();
    private int _followed;

    public void Follow(int processId)
    {
        lock (_gate)
        {
            if (_followed == processId) return;
            Process? app = null;
            try
            {
                app = Process.GetProcessById(processId);
                // Only the app itself. Claude must not end because some other program did.
                if (!app.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)) { app.Dispose(); return; }
                _ = app.SafeHandle;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                app?.Dispose();
                return;
            }
            _followed = processId;
            _ = WaitAsync(app, processId);
        }
    }

    private async Task WaitAsync(Process app, int processId)
    {
        using (app) await app.WaitForExitAsync();
        lock (_gate) if (_followed == processId) _followed = 0;
        await closed();
    }
}
