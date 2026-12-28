using System.Net;
using System.Text;

namespace ClaudeDamn.Core;

/// <summary>
/// Connections Claude tried to open past the gateway since <c>Since</c>. The WFP rules refused them all. An empty list
/// proves nothing unless <c>Listening</c> is set. Shown on screen, never logged.
/// </summary>
public sealed record DirectWatch(DateTimeOffset Since, bool Listening, IReadOnlyList<DirectAttempt> Attempts, string Error = "")
{
    public const int MaxAttempts = 32;

    /// <summary>The record of the running gateway, with the names of the local services Claude was after.</summary>
    public static string RunReport(GatewayFlow? flow)
    {
        var local = (flow?.Direct?.Attempts ?? []).Where(item => item is { Target: DirectTarget.Local, Protocol: 6 })
            .Select(item => new TransportEndpoint(0, "TCP", "", 0, item.Address, item.Port)).Distinct().ToArray();
        var owners = local.Length == 0 ? null : new NativeNetworkEvidence().FindLoopbackPeers(local)
            .ToDictionary(pair => (pair.Key.RemoteAddress, pair.Key.RemotePort),
                pair => Path.GetFileName(WindowsProcessInspector.PathOf(pair.Value)));
        return Report(flow, item => owners?.GetValueOrDefault((item.Address, item.Port)));
    }

    /// <param name="service">The program that offers a local service now, or null.</param>
    internal static string Report(GatewayFlow? flow, Func<DirectAttempt, string?> service)
    {
        var text = new StringBuilder($"# 直连拦截记录 {DateTime.Now:yyyy-MM-dd HH:mm:ss}").AppendLine();
        if (flow == null) return text.Append("独立网关没有运行。记录从网关启动时开始，网关停止后清空。").ToString();
        if (flow.Direct is not { } watch) return text.Append("当前助手不支持直连拦截记录，请更新并重启管理员助手。").ToString();
        if (!watch.Listening)
            return text.Append(watch.Error.Length > 0 ? watch.Error : "正在开始监听，请稍后再查看。").ToString();

        var since = $"{watch.Since.ToLocalTime():MM-dd HH:mm} 开始监听，";
        text.AppendLine("这里只列出 WFP 拒绝事件。巡检发现的已建立 TCP 连接请查看阻断记录。");
        if (watch.Attempts.Count == 0) return text.Append(since).Append("未收到 WFP 拦截事件。").ToString();
        text.AppendLine($"{since}WFP 共记录 {watch.Attempts.Count} 组拦截事件" +
            (watch.Attempts.Count == MaxAttempts ? $"。只保留 {MaxAttempts} 个目标" : ""));
        static string Stage(DirectAttempt item) => item.Reauthorized switch
        {
            true => "重新授权时拒绝",
            false => item.Protocol == 6 ? "建立连接前拒绝" : "发送时拒绝",
            null => "拦截阶段未知"
        };
        foreach (var group in watch.Attempts.GroupBy(item => item.Target).OrderBy(group => group.Key))
        {
            text.AppendLine().AppendLine(group.Key switch
            {
                DirectTarget.Internet => "外网。这些请求已被拒绝，不能据此判断其他连接的出口。",
                DirectTarget.Local => "本机服务。多半是 MCP 或代理工具，独立网关模式下 Claude 只能连接网关的端口",
                _ => "局域网。多半是设备发现，不影响使用"
            });
            foreach (var item in group.OrderByDescending(item => item.Last))
                text.AppendLine($"  {(item.Shared ? "共享工具" : item.Cli ? "CLI" : "Desktop")} · {item.Program} → {item.Describe()}" +
                    (service(item) is { Length: > 0 } owner ? $"（{owner}）" : "") +
                    $"，{item.Count} 次，最近 {item.Last.ToLocalTime():MM-dd HH:mm:ss} · {Stage(item)}");
        }
        return text.ToString().TrimEnd();
    }
}

/// <summary>Where a refused connection was going, the most telling first.</summary>
public enum DirectTarget { Internet, Local, Lan }

/// <summary><c>Program</c> is a file name. <c>Protocol</c> is the IP protocol number.</summary>
public sealed record DirectAttempt(string Program, bool Cli, int Protocol, string Address, int Port, long Count,
    DateTimeOffset First, DateTimeOffset Last)
{
    public bool? Reauthorized { get; init; }
    public bool Shared { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DirectTarget Target => !IPAddress.TryParse(Address, out var address) ? DirectTarget.Internet
        : IPAddress.IsLoopback(address) ? DirectTarget.Local
        : WindowsEnvironmentProbe.ShouldRequireTunRoute(address) ? DirectTarget.Internet : DirectTarget.Lan;

    internal string Describe() => Protocol switch
    {
        6 => $"{Address} TCP {Port}",
        17 => $"{Address} UDP {Port}",
        _ => $"{Address} 协议 {Protocol}"
    };
}
