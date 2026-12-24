using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

// The ordinary Helper pipe never accepts a destination. A separate, short-lived
// elevated process can write only the fixed local SOCKS5 profile.
internal interface IGatewaySetup
{
    GatewayUpstream? Read();
    Task<GatewayUpstream?> DetectAsync(ClaudeDamnConfig config, CancellationToken token);
    Task InstallAsync(GatewayUpstream profile, GatewayUpstream? previous);
}

internal sealed class GatewaySetup : IGatewaySetup
{
    internal const string Configure = "--configure-local-gateway";
    private const string ClashUpstream = "clash", OtherUpstream = "exit-only";

    internal static GatewayUpstream Local(string port, bool exitOnly = false)
    {
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException("请填写本机 SOCKS5 端口（1–65535）。");
        var result = new GatewayUpstream("127.0.0.1", value) { ExitOnly = exitOnly };
        result.ValidateIndependent();
        return result;
    }

    public Task<GatewayUpstream?> DetectAsync(ClaudeDamnConfig config, CancellationToken token) =>
        Task.Run(() => ClashInspector.DetectGatewayAsync(config, token), token);

    public GatewayUpstream? Read() => ReadProfile(GatewayUpstream.ProfilePath);

    internal static GatewayUpstream? ReadProfile(string path)
    {
        try
        {
            var upstream = JsonSerializer.Deserialize<GatewayUpstream>(File.ReadAllText(path))
                ?? throw new InvalidDataException("网关配置为空，请重新配置。");
            upstream.ValidateIndependent();
            return upstream;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("gateway.json 格式有误，请先修复上游配置。", ex); }
    }

    // UAC can remain open while another administrator changes the shared TUN profile.
    internal static string Fingerprint(GatewayUpstream? profile) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile)));

    internal static int ConfigureElevated(string[] args)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (args.Length != 4 || args[2] is not (ClashUpstream or OtherUpstream) || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            var profile = Local(args[1], args[2] == OtherUpstream);
            var target = GatewayUpstream.ProfilePath;
            var folder = Path.GetDirectoryName(target)!;
            foreach (var path in new[] { Path.GetDirectoryName(folder)!, folder })
                if ((Directory.CreateDirectory(path).Attributes & FileAttributes.ReparsePoint) != 0) return 1;
            WriteAtomic(target, profile, args[3]);
            return 0;
        }
        catch (InvalidOperationException) { return 2; }
        catch (Exception) { return 1; }
    }

    internal static void WriteAtomic(string target, GatewayUpstream profile, string expected)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, profile);
            var previous = ReadProfile(target);
            if (Fingerprint(previous) != expected)
                throw new InvalidOperationException("上游配置已变化，请重新确认。");
            File.Move(temp, target, overwrite: previous != null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task InstallAsync(GatewayUpstream profile, GatewayUpstream? previous)
    {
        if (profile != Local(profile.Port.ToString(CultureInfo.InvariantCulture), profile.ExitOnly))
            throw new InvalidOperationException("图形配置仅支持本机免认证 SOCKS5。");
        var app = Path.Combine(AppContext.BaseDirectory, InstallationIdentity.Id + ".App.exe");
        var start = new ProcessStartInfo(app)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList =
            {
                Configure, profile.Port.ToString(CultureInfo.InvariantCulture),
                profile.ExitOnly ? OtherUpstream : ClashUpstream, Fingerprint(previous)
            }
        };
        using var child = Process.Start(start) ?? throw new IOException("未能启动网关配置程序。");
        await child.WaitForExitAsync();
        if (child.ExitCode == 2) throw new InvalidOperationException("上游配置已变化，请重新确认。");
        if (child.ExitCode != 0) throw new IOException("未能写入网关配置，请检查管理员权限。");
    }
}
