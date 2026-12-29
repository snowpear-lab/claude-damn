using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

// Verge reads the core port from config.yaml. An explicit UI override in verge.yaml
// must agree with it. Never edit the generated runtime file or a subscription.
internal sealed class ClashVergePort
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Setting(string Path, string Original, string Updated, string Value);
    private readonly Setting[] _settings;
    public string Folder { get; }
    public string Previous => _settings[0].Value;
    public int Port { get; }

    public static int Suggest()
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            int port = Random.Shared.Next(20000, 49152);
            if (!ClaudeDamnConfig.IsGatewayPort(port) && Available(port)) return port;
        }
        throw new InvalidOperationException("没有找到可用端口，请手动填写。");
    }

    private static bool Available(int port)
    {
        try
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
            var endpoint = new IPEndPoint(IPAddress.Any, port);
            tcp.Bind(endpoint);
            udp.Bind(endpoint);
            if (Socket.OSSupportsIPv6)
            {
                using var tcp6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = false, ExclusiveAddressUse = true };
                using var udp6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = false, ExclusiveAddressUse = true };
                var endpoint6 = new IPEndPoint(IPAddress.IPv6Any, port);
                tcp6.Bind(endpoint6);
                udp6.Bind(endpoint6);
            }
            return true;
        }
        catch (SocketException) { return false; }
    }

    public ClashVergePort(string folder, string input)
    {
        Port = GatewaySetup.Local(input.Trim()).Port;
        Folder = Path.GetFullPath(folder);
        if (!Directory.Exists(Folder) || File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("请检查 Clash Verge 配置目录。");
        _settings = [Read("config.yaml", "mixed-port"), Read("verge.yaml", "verge_mixed_port")];
        if (_settings.All(s => s.Original == s.Updated))
            throw new InvalidOperationException("Clash Verge 已配置此端口。");
        CheckAvailable();
    }

    private Setting Read(string file, string key)
    {
        var path = Path.Combine(Folder, file);
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > 4 * 1024 * 1024)
            throw new InvalidOperationException("请检查 Clash Verge 配置目录。");
        // Decode the BOM as text so that replacing just the value preserves every other byte.
        var text = Utf8.GetString(File.ReadAllBytes(path));
        var matches = Regex.Matches(text, $@"(?m)^\uFEFF?{key}[ \t]*:[ \t]*(?<port>[^ \t\r\n#]*)[ \t]*(?:#[^\r\n]*)?\r?$");
        if (matches.Count != 1 || Regex.Matches(text, $@"(?m)^\uFEFF?['""]?{key}['""]?[ \t]*:").Count != 1)
            throw new InvalidOperationException("无法识别混合端口，请在 Clash Verge 中设置。");
        var value = matches[0].Groups["port"];
        // Null means the UI follows the core. Keep that preference.
        if (key == "verge_mixed_port" && value.Value == "null") return new(path, text, text, value.Value);
        if (!ushort.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException("无法识别混合端口，请在 Clash Verge 中设置。");
        var updated = text[..value.Index] + Port.ToString(CultureInfo.InvariantCulture) + text[(value.Index + value.Length)..];
        return new(path, text, updated, value.Value);
    }

    private void CheckAvailable()
    {
        if (!Available(Port)) throw new InvalidOperationException($"端口 {Port} 已被占用或不可用，请换一个。");
    }

    public void Save()
    {
        CheckAvailable();
        foreach (var item in _settings) Verify(item, item.Original);
        var written = new Stack<Setting>();
        var suffix = ".claude-damn-" + Guid.NewGuid().ToString("N") + ".bak";
        try
        {
            foreach (var item in _settings.Where(s => s.Original != s.Updated))
            {
                var temp = item.Path + suffix + ".tmp";
                try
                {
                    using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        stream.Write(Utf8.GetBytes(item.Updated));
                    Verify(item, item.Original);
                    File.Replace(temp, item.Path, item.Path + suffix);
                    written.Push(item);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        catch
        {
            foreach (var item in written)
            {
                Verify(item, item.Updated);
                File.Replace(item.Path + suffix, item.Path, null);
            }
            throw;
        }
    }

    private static void Verify(Setting item, string expected)
    {
        if (File.GetAttributes(item.Path).HasFlag(FileAttributes.ReparsePoint) ||
            Utf8.GetString(File.ReadAllBytes(item.Path)) != expected)
            throw new InvalidOperationException("Clash Verge 配置已变化，请重新确认。");
    }
}
