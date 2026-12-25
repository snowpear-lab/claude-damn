using System.Diagnostics;

namespace ClaudeDamn.Core;

/// <summary>
/// Guards a local proxy whose rules cannot be read. Many clients restart their core to change the node or the rules,
/// so an exit is only trusted for the program that was listening when it was verified.
/// </summary>
public sealed class LocalProxyGuard
{
    private readonly Func<string?> _listener;
    private string? _trusted;

    public LocalProxyGuard(int port) : this(() => Listener(port)) { }
    internal LocalProxyGuard(Func<string?> listener) => _listener = listener;

    /// <summary>Call only while nothing is forwarded, right before the exit is verified.</summary>
    public void Trust() => Volatile.Write(ref _trusted, _listener());

    public Task CheckAsync(string host, CancellationToken token, int port = 443)
    {
        token.ThrowIfCancellationRequested();
        return Volatile.Read(ref _trusted) is { } trusted && _listener() == trusted ? Task.CompletedTask
            : throw new GatewayRouteException("本机代理已重启或更换，需要重新核验出口，已暂停转发", RouteFault.Moved);
    }

    private static string? Listener(int port)
    {
        try
        {
            var owners = new NativeNetworkEvidence().LoopbackListeners(port).Select(id =>
            {
                using var process = Process.GetProcessById(id);
                // Process IDs are reused.
                return $"{id}:{process.StartTime.ToFileTimeUtc()}";
            }).ToArray();
            return owners.Length == 0 ? null : string.Join(',', owners);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
