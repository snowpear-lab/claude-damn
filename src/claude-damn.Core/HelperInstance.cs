using System.Security.Principal;

namespace ClaudeDamn.Core;

// Scheduled and on-demand helpers share the same pipe and must share one gateway.
public static class HelperInstance
{
    private static string Name
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidOperationException("无法确定助手用户身份");
            return $@"Global\claude-damn.Helper.{sid}";
        }
    }

    public static Mutex? TryRegister() => TryRegister(Name);

    internal static Mutex? TryRegister(string name)
    {
        // Keep the handle alive, without thread ownership across async continuations.
        var handle = new Mutex(initiallyOwned: false, name, out var created);
        if (created) return handle;
        handle.Dispose();
        return null;
    }

    public static bool IsRunning() => IsRunning(Name);

    internal static bool IsRunning(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var handle)) return false;
            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // A non-elevated UI may lack access to the elevated helper's handle.
            return true;
        }
    }
}
