using System.Net.Sockets;
using System.Security.Authentication;

namespace ClaudeDesktopGuardian.Core;

public sealed record ClaudeHttpsResult(string Domain, string Code, CheckStatus Status, string Meaning)
{
    public bool Responded => HasResponse(Code);
    public string? ExitIp { get; init; }
    public bool? ExitMatches { get; init; }
    public bool ExitChecked { get; init; }
    public string Display => (HasResponse(Code) ? $"{Domain} {Code}（{Meaning}）" : $"{Domain} {Meaning}") +
        (!ExitChecked ? "" : ExitMatches switch
        {
            true => $" · {ExitIp} 一致",
            false => $" · {ExitIp} 出口异常",
            _ => ExitIp is null ? " · 出口未验证" : $" · {ExitIp} 缺少出口基准"
        });

    internal ClaudeHttpsResult WithExit(DomainExitEvidence? evidence)
    {
        if (evidence is null) return this;
        var ip = evidence.Addresses.GetValueOrDefault(Domain);
        return this with
        {
            ExitChecked = true, ExitIp = ip,
            ExitMatches = ip is not null && System.Net.IPAddress.TryParse(evidence.Baseline, out _)
                ? ip == evidence.Baseline : null
        };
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
