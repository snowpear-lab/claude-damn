using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace ClaudeDamn.Core;

/// <summary>
/// ssh has no proxy setting in its environment. A block in the user's ssh configuration asks this program whether
/// Claude started the connection, and only then sends it through the independent gateway.
/// </summary>
public static class ClaudeSsh
{
    internal static string Program => Path.Combine(AppContext.BaseDirectory, "claude-damn.Cli.exe");

    /// <summary>
    /// Goes at the end of ~/.ssh/config: ssh keeps the first value it finds, so a jump host stays in use and is
    /// itself reached through the gateway.
    /// </summary>
    public static string Config(string program) => Config(program, ShortPath);

    // Git's ssh hands these lines to sh and the one in Windows to cmd. No quoting works in both, and a line that
    // cannot be read makes ssh refuse the whole file. So only a path that needs no quotes is used.
    internal static string Config(string program, Func<string, string> shorten)
    {
        var path = PlainPath(program, shorten) ??
            throw new InvalidOperationException("claude-damn 的安装路径含有空格、中文或特殊字符，ssh 无法使用。请安装到只含英文字母和数字的文件夹。");
        return $"""
            # claude-damn: ssh started by Claude goes through the independent gateway
            Match exec "{path} ssh-check"
                ProxyCommand {path} ssh-tunnel %h %p
            """;
    }

    /// <summary>The path in a form that needs no quotes in any shell, or null.</summary>
    internal static string? PlainPath(string program, Func<string, string>? shorten = null)
    {
        static bool Plain(string path) => path.Length > 0 && path.All(c => char.IsAsciiLetterOrDigit(c) || ":\\/._-~".Contains(c));
        var path = Plain(program) ? program : (shorten ?? ShortPath)(program);
        return Plain(path) ? path.Replace('\\', '/') : null;
    }

    private static string ShortPath(string path)
    {
        var buffer = new StringBuilder(1024);
        return GetShortPathName(path, buffer, buffer.Capacity) is > 0 and < 1024 ? buffer.ToString() : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetShortPathName(string path, StringBuilder shortPath, int size);

    /// <summary>The gateway accepts only this installation's own tunnel, and only below a covered Claude.</summary>
    public static bool IsTunnel(ProcessInfo process, IReadOnlyList<ProcessInfo> tree, IReadOnlyList<string> roots) =>
        process.Path.Equals(Program, StringComparison.OrdinalIgnoreCase) && ClaudeGit.HasClaudeAncestor(process, tree, roots);

    // The same tree the connection check uses, so exactly the ssh that would be cut is sent to the gateway.
    // A program left in the background has no Claude above it any more. The gateway then refuses it, which is still
    // better than a direct connection.
    internal static bool StartedByClaude()
    {
        var install = ClaudeInstallDiscovery.Discover();
        var tree = WindowsProcessInspector.FindCheckedProcessTree(install.GatewayCliPaths);
        return tree.FirstOrDefault(process => process.ProcessId == Environment.ProcessId) is { } self &&
            (ClaudeGit.HasClaudeAncestor(self, tree, [.. install.ExecutablePaths, .. install.GatewayCliPaths]) ||
             ClaudeLeftovers.Create().Owns(self.ProcessId, install.GatewayCliPaths));
    }

    internal static async Task<int> RunAsync(string command, string[] args, ClaudeDamnCliContext ctx, CancellationToken token)
    {
        switch (command)
        {
            case "ssh-config":
                try { ctx.Out.WriteLine(Config(Program)); }
                catch (InvalidOperationException ex) { ctx.Error.WriteLine(ex.Message); return 2; }
                return 0;
            case "ssh-check":
                return ctx.ConfigStore.Load().IndependentGatewayEnabled && StartedByClaude() ? 0 : 1;
            default:
                if (args is not [var host, var text] ||
                    !ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
                {
                    ctx.Error.WriteLine("用法: ssh-tunnel <主机> <端口>");
                    return 2;
                }
                using (var input = Console.OpenStandardInput())
                using (var output = Console.OpenStandardOutput())
                    return await TunnelAsync(host, port, input, output, ctx.Error, ClaudeDamnConfig.IndependentPort, token);
        }
    }

    // There is no direct connection to fall back to: whatever fails here ends the ssh connection.
    internal static async Task<int> TunnelAsync(string host, int port, Stream input, Stream output, TextWriter error,
        int gateway, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, gateway, token);
            var stream = client.GetStream();
            var target = $"{(host.Contains(':') ? $"[{host}]" : host)}:{port}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n"), token);
            var reply = await ReadHeadAsync(stream, token);
            if (!reply.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal))
            {
                error.WriteLine(reply.Length == 0
                    ? "claude-damn：独立网关拒绝了这次 ssh 连接，请在首页检查保护状态。"
                    : $"claude-damn：代理线路未能连接目标的 {port} 端口，节点可能不放行 ssh。没有改为直连。");
                return 1;
            }
            var send = Task.Run(async () =>
            {
                await input.CopyToAsync(stream, token);
                client.Client.Shutdown(SocketShutdown.Send);
            }, token);
            // The server decides when the session is over. Reading standard input cannot be cancelled.
            await stream.CopyToAsync(output, token);
            await output.FlushAsync(token);
            _ = send.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return 0;
        }
        catch (Exception ex) when (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            error.WriteLine("claude-damn：独立网关未运行，已停止这次 ssh 连接，没有改为直连。");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            error.WriteLine("claude-damn：ssh 连接已中断。");
            return 1;
        }
    }

    // One byte at a time, because the server may send its greeting right behind the reply.
    private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken token)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (head.Length < 4096)
        {
            if (await stream.ReadAsync(one, token) == 0) return "";
            head.Append((char)one[0]);
            if (one[0] == '\n' && head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) return head.ToString();
        }
        return "";
    }
}
