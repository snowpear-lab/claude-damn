using System.ComponentModel;
using System.Text;

namespace ClaudeDamn.Core;

public enum BrowserHost { Other, Shared, Claude }

/// <summary>Which hosts a browser hands to the gateway, and the proxy script that tells it so.</summary>
public static class BrowserScript
{
    private const string UrlStart = "data:application/x-ns-proxy-autoconfig;base64,";
    // The first bytes identify the script and remember whether Windows detected proxies automatically before.
    // 18 bytes, so each one is a whole Base64 prefix.
    private const string WithDetection = "/*claude-damn:d1*/";
    private const string WithoutDetection = "/*claude-damn:d0*/";

    // Short links and published artifacts. Claude itself never connects there.
    private static readonly string[] ClaudeSites = ["claude.site", "clau.de"];

    // "Continue with Google" on the sign-in page.
    private static readonly string[] SignInHosts =
        ["accounts.google.com", "accounts.youtube.com", "apis.google.com", "ssl.gstatic.com", "www.gstatic.com"];

    private static IEnumerable<ClaudeDomainCatalog.DomainRule> Rules(ClaudeDamnConfig config, bool shared) =>
        ClaudeDomainCatalog.Rules(config, preview: true)
            .Concat(ClaudeSites.Select(host => new ClaudeDomainCatalog.DomainRule(host, true)))
            .Concat(SignInHosts.Append(LiveRouteAudit.DesktopIngest).Select(host => new ClaudeDomainCatalog.DomainRule(host, false)))
            .Distinct()
            .Where(rule => (ClaudeDomainCatalog.IsThirdParty(rule.Host) || SignInHosts.Contains(rule.Host)) == shared);

    /// <summary>Shared hosts also serve other websites, so they never depend on the gateway alone.</summary>
    public static BrowserHost Classify(ClaudeDamnConfig config, string host)
    {
        var name = ClaudeDomainCatalog.Normalize(host);
        return Rules(config, shared: true).Any(rule => rule.Matches(name)) ? BrowserHost.Shared
            : Rules(config, shared: false).Any(rule => rule.Matches(name)) ? BrowserHost.Claude : BrowserHost.Other;
    }

    internal static string Text(ClaudeDamnConfig config, bool detection)
    {
        // A leading dot marks a suffix. The script looks up the host itself and then every parent.
        string List(bool shared) => string.Concat(Rules(config, shared).Select(rule => (rule.IsSuffix ? "." : "") + rule.Host + " "));
        return (detection ? WithDetection : WithoutDetection) +
            "function FindProxyForURL(u,h){" +
            $"var g=\"PROXY 127.0.0.1:{ClaudeDamnConfig.BrowserPort}\",n=\".\"+h.toLowerCase().replace(/\\.$/,\"\");" +
            "function m(l){if(l.indexOf(\" \"+n.slice(1)+\" \")>=0)return true;" +
            "for(var d=n,i=0;i>=0;d=d.slice(i)){if(l.indexOf(\" \"+d+\" \")>=0)return true;i=d.indexOf(\".\",1);if(i<0)return false}}" +
            $"if(/^(https|wss):/i.test(u)&&m(\" {List(shared: true)}\"))return g+\"; DIRECT\";" +
            $"return m(\" {List(shared: false)}\")?g:\"DIRECT\"}}";
    }

    // Carried in the setting itself. A script on a local web server would vanish with the assistant,
    // and browsers connect directly when they cannot load one.
    internal static string Url(ClaudeDamnConfig config, bool detection) =>
        UrlStart + Convert.ToBase64String(Encoding.ASCII.GetBytes(Text(config, detection)));

    private static bool StartsWith(string? url, string marker) =>
        url?.StartsWith(UrlStart + Convert.ToBase64String(Encoding.ASCII.GetBytes(marker)), StringComparison.Ordinal) == true;

    public static bool IsOurs(string? url) => StartsWith(url, WithDetection) || StartsWith(url, WithoutDetection);

    internal static bool HadDetection(string? url) => StartsWith(url, WithDetection);
}

public enum BrowserRouteState { Off, Waiting, SystemProxy, OtherScript, Rejected, Applied }

/// <summary>Points the user's browsers at the gateway through the Windows proxy script setting, and takes it back.</summary>
public sealed class BrowserRoute(ISystemProxy system)
{
    private string? _rejected;

    /// <summary>
    /// Another proxy or script always wins. Once applied, the script stays while the gateway is down,
    /// so Claude pages fail to open instead of connecting directly.
    /// </summary>
    public BrowserRouteState Sync(ClaudeDamnConfig config, GatewayFlow? flow)
    {
        try { return Apply(config, flow); }
        catch (Win32Exception) { return BrowserRouteState.Rejected; }
    }

    private BrowserRouteState Apply(ClaudeDamnConfig config, GatewayFlow? flow)
    {
        var current = system.Read();
        var ours = BrowserScript.IsOurs(current.ScriptUrl);
        if (config is not { IndependentGatewayEnabled: true, GatewayBrowserEnabled: true })
        {
            _rejected = null;
            Remove(current);
            return BrowserRouteState.Off;
        }
        if (current.Manual)
        {
            Remove(current);
            return BrowserRouteState.SystemProxy;
        }
        if (current.ScriptUrl != null && !ours) return BrowserRouteState.OtherScript;
        if (!ours && flow?.Browser is not { Listening: true }) return BrowserRouteState.Waiting;
        var url = BrowserScript.Url(config, ours ? BrowserScript.HadDetection(current.ScriptUrl) : current.AutoDetect);
        if (current.ScriptUrl == url) return BrowserRouteState.Applied;
        if (_rejected == url) return BrowserRouteState.Rejected;
        // Chromium looks for a network-provided script first while detection is on.
        system.Write(new(false, url, false));
        if (system.Read().ScriptUrl == url) return BrowserRouteState.Applied;
        // A policy or a dial-up profile with its own settings can override the user's setting.
        _rejected = url;
        system.Write(current);
        return BrowserRouteState.Rejected;
    }

    public void Remove() => Remove(system.Read());

    private void Remove(ProxySettings current)
    {
        if (BrowserScript.IsOurs(current.ScriptUrl))
            system.Write(new(BrowserScript.HadDetection(current.ScriptUrl), null, current.Manual));
    }

    public const string UpdateHelper = "当前助手不支持浏览器接入，请更新并重启管理员助手。";

    /// <summary>What the browser gets now. The counters come from the gateway, the setting from Windows.</summary>
    public static string Describe(BrowserRouteState state, GatewayFlow? flow) => state switch
    {
        BrowserRouteState.Off => "浏览器访问 Claude 时不经过独立网关。",
        BrowserRouteState.SystemProxy => "系统代理已开启，浏览器仍走系统代理。关闭后自动接入。",
        BrowserRouteState.OtherScript => "Windows 已设置其他代理脚本，未作更改。移除后自动接入。",
        BrowserRouteState.Rejected => "Windows 未接受代理设置，请检查系统策略或 Windows 自带的 VPN 连接。",
        _ when flow == null => state == BrowserRouteState.Applied
            ? "独立网关未运行，浏览器暂时打不开 Claude 网页。" : "独立网关启动后自动接入。",
        _ when flow.Browser == null => UpdateHelper,
        _ when !flow.Browser.Listening => flow.Browser.Error.Length > 0 ? flow.Browser.Error : "正在打开浏览器入口…",
        _ when flow.DesktopBlocked => "Claude 桌面版已阻断，浏览器也一并断开 Claude 网页。解除阻断后恢复。",
        _ when flow.Health is not { Ready: true } => "网关暂停转发，浏览器暂时打不开 Claude 网页。",
        BrowserRouteState.Waiting => "正在写入 Windows 代理脚本…",
        _ => $"{flow.Browser.Active} 条连接 · 只转发 Claude 相关域名，其他网站照常访问" +
            (flow.Browser.Error.Length > 0 ? $"。最近一次未连通：{flow.Browser.Error}" : "")
    };
}
