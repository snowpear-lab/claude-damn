using System.Net.Sockets;
using System.Security.Authentication;

namespace ClaudeDamn.Core;

public sealed record ClaudeHttpsResult(string Domain, string Code, CheckStatus Status, string Meaning)
{
    public bool Responded => HasResponse(Code);
    public string? ExitIp { get; init; }
    public bool? ExitMatches { get; init; }
    public bool ExitChecked { get; init; }
    public bool IsCore { get; init; } = ClaudeDomainCatalog.ProbeHosts.Contains(Domain, StringComparer.OrdinalIgnoreCase);
    public string Group => IsCore ? "核心与自定义" : ClaudeDomainCatalog.IsThirdParty(Domain) ? "第三方资源" : "扩展服务";
    public string? ExitReason { get; init; }
    public ClientRoute Route { get; init; }
    public string RouteLabel => Route switch
    {
        ClientRoute.None => "",
        ClientRoute.Proxy => "代理",
        ClientRoute.Rejected => "拒绝",
        ClientRoute.Unknown => "未核实",
        _ when Route.HasFlag(ClientRoute.Direct) => "DIRECT 直连",
        _ => "多条线路，未完全核实"
    };

    public string HttpDisplay => HasResponse(Code) ? $"{Domain} {Code}（{Meaning}）" : $"{Domain} {Meaning}";
    public string Display => HttpDisplay + (!ExitChecked ? "" : ExitMatches switch
    {
        true => " · 出口一致",
        false => $" · 出口异常 {ExitIp}",
        _ when ExitIp is not null => " · 缺少出口基准",
        _ => " · " + (ExitReason ?? "出口未验证")
    });

    internal ClaudeHttpsResult WithEvidence(bool core, DomainExitEvidence? evidence, ClientRoute route)
    {
        var ip = evidence?.Addresses.GetValueOrDefault(Domain);
        return this with
        {
            IsCore = core, Route = route, ExitChecked = evidence is not null, ExitIp = ip,
            ExitReason = evidence?.MissingReasons?.GetValueOrDefault(Domain),
            ExitMatches = ip is not null && System.Net.IPAddress.TryParse(evidence?.Baseline, out var baseline) &&
                baseline.AddressFamily == AddressFamily.InterNetwork ? ip == baseline.ToString() : null
        };
    }

    public static IEnumerable<string> DetailLines(IReadOnlyList<ClaudeHttpsResult> rows, string? sample)
    {
        var unverified = rows.Where(r => r.ExitChecked && r.ExitMatches is null).ToArray();
        if (unverified.Length > 0)
        {
            var tls = unverified.Count(r => r.Code == "tls");
            var answered = unverified.Count(r => r.Responded);
            var remaining = unverified.Length - tls - answered;
            yield return $"出口未验证 {unverified.Length} · 收到 HTTP 响应 {answered} · TLS 失败 {tls}" +
                (remaining > 0 ? $" · 其他未响应 {remaining}" : "");
        }
        if (!string.IsNullOrEmpty(sample))
        {
            var covered = unverified.Count(r => r.Route == ClientRoute.Proxy);
            yield return $"Mihomo 线路采样 {sample} · 仅标注与 Claude 唯一匹配的 TCP 连接" +
                (unverified.Length == 0 ? "" : $"，出口未验证的域名中有 {covered} 个走代理，未计入出口一致");
        }
        if (rows.Any(r => r.Code == "403"))
            yield return "403 表示探测请求被拒绝，无法判断账户状态。";
        if (rows.Any(r => r.Code is "404" or "426"))
            yield return "404 只针对探测路径，426 表示需要升级协议。两者均已收到 HTTP 响应。";
        foreach (var group in rows.GroupBy(r => r.Group))
        {
            yield return "";
            yield return $"【{group.Key}】HTTP 响应 {group.Count(r => r.Responded)}/{group.Count()}" +
                (group.First().IsCore ? "" : " · 不计入核心通过率");
            foreach (var row in group.OrderByDescending(r => r.Route.HasFlag(ClientRoute.Direct))
                .ThenByDescending(r => r.ExitMatches == false).ThenByDescending(r => !r.Responded)
                .ThenByDescending(r => r.Status))
            {
                var label = !string.IsNullOrEmpty(sample) && row.Route != ClientRoute.None
                    ? $" · Claude TCP {row.RouteLabel}" : "";
                yield return row.Display + label;
            }
        }
    }

    internal static bool HasResponse(string? value) =>
        value is [>= '1' and <= '5', >= '0' and <= '9', >= '0' and <= '9'];

    internal static ClaudeHttpsResult Classify(string domain, string? value)
    {
        if (HasResponse(value))
        {
            var expectedAuth = value == "401" && domain.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase);
            var status = expectedAuth || value![0] is '2' or '3' ? CheckStatus.Ok : CheckStatus.Warn;
            var meaning = value switch
            {
                "401" when expectedAuth => "API 需要认证，符合预期",
                "401" => "需要认证",
                "403" => "拒绝访问",
                "404" => domain == "api.anthropic.com" ? "模型列表路径不存在" : "根路径未找到",
                "426" => "服务要求升级协议",
                "429" => "请求过于频繁",
                _ when value![0] == '2' => "可达",
                _ when value![0] == '3' => "重定向",
                _ when value![0] == '5' => "服务端错误",
                _ => "非预期响应"
            };
            return new(domain, value!, status, meaning);
        }

        var (code, reason) = value switch
        {
            null or "" => ("missing", "缺少结果"),
            "timeout" => ("timeout", "请求超时"),
            "cooldown" => ("cooldown", "连续失败，冷却中，可单项复检"),
            "route" => ("route", "目标路由未通过，已拒绝连接"),
            "dns" => ("dns", "域名解析失败"),
            "tls" => ("tls", "TLS 握手失败"),
            "proxy" => ("proxy", "代理隧道建立失败"),
            "connect" => ("connect", "连接失败"),
            "transport" or "HttpRequestException" => ("transport", "传输失败"),
            _ => ("invalid", "未取得有效状态码")
        };
        return new(domain, code, CheckStatus.Unknown, reason);
    }

    internal static string FailureCode(Exception exception)
    {
        var fallback = "transport";
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case ProbeRouteException: return "route";
                case OperationCanceledException or TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return "timeout";
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }: return "dns";
                case AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                    return "tls";
                case HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError }: return "proxy";
                case SocketException or HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }:
                    fallback = "connect";
                    break;
            }
        }
        return fallback;
    }
}

internal sealed class ProbeRouteException(string message) : HttpRequestException(message) { }
