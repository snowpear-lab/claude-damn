using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ClaudeDamn.Core;

/// <summary>The current user's Windows proxy setting. <c>Manual</c> is the fixed proxy that Clash calls the system proxy.</summary>
public sealed record ProxySettings(bool AutoDetect, string? ScriptUrl, bool Manual);

public interface ISystemProxy
{
    ProxySettings Read();

    /// <summary>Switches the parts on or off. The address of a manual proxy is never touched.</summary>
    void Write(ProxySettings settings);
}

public sealed class WindowsSystemProxy : ISystemProxy
{
    // The call Chromium uses, so this sees what the browser will.
    public ProxySettings Read()
    {
        if (!WinHttpGetIEProxyConfigForCurrentUser(out var config))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorFileNotFound ? new(false, null, false) : throw new Win32Exception(error);
        }
        try
        {
            var script = Marshal.PtrToStringUni(config.AutoConfigUrl);
            return new(config.AutoDetect, string.IsNullOrWhiteSpace(script) ? null : script,
                !string.IsNullOrWhiteSpace(Marshal.PtrToStringUni(config.Proxy)));
        }
        finally
        {
            foreach (var text in new[] { config.AutoConfigUrl, config.Proxy, config.ProxyBypass })
                if (text != IntPtr.Zero) Marshal.FreeHGlobal(text);
        }
    }

    public void Write(ProxySettings settings)
    {
        var script = Marshal.StringToHGlobalUni(settings.ScriptUrl ?? "");
        var size = Marshal.SizeOf<ConnectionOption>();
        var options = Marshal.AllocHGlobal(size * 2);
        try
        {
            Marshal.StructureToPtr(new ConnectionOption
            {
                Option = OptionFlags,
                Value = 1 | (settings.Manual ? 2 : 0) | (settings.ScriptUrl != null ? 4 : 0) | (settings.AutoDetect ? 8 : 0)
            }, options, false);
            Marshal.StructureToPtr(new ConnectionOption { Option = OptionScript, Value = script }, options + size, false);
            var list = new ConnectionOptions { Size = Marshal.SizeOf<ConnectionOptions>(), Count = 2, Options = options };
            if (!InternetSetOption(IntPtr.Zero, PerConnection, ref list, list.Size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            // Running programs reload the setting.
            InternetSetOption(IntPtr.Zero, SettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, Refresh, IntPtr.Zero, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(options);
            Marshal.FreeHGlobal(script);
        }
    }

    private const int ErrorFileNotFound = 2;
    private const int Refresh = 37, SettingsChanged = 39, PerConnection = 75;
    private const int OptionFlags = 1, OptionScript = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct CurrentUserConfig
    {
        [MarshalAs(UnmanagedType.Bool)] public bool AutoDetect;
        public IntPtr AutoConfigUrl, Proxy, ProxyBypass;
    }

    // INTERNET_PER_CONN_OPTION on 64-bit Windows, the only platform this ships for.
    [StructLayout(LayoutKind.Sequential)]
    private struct ConnectionOption
    {
        public int Option;
        public nint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConnectionOptions
    {
        public int Size;
        public IntPtr Connection;
        public int Count, Error;
        public IntPtr Options;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out CurrentUserConfig config);

    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr session, int option, ref ConnectionOptions value, int size);

    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr session, int option, IntPtr value, int size);
}
