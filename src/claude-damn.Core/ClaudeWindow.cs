using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>
/// A browser window of its own for Claude: the installed Edge or Chrome with a separate, lasting profile, where
/// every site goes through the independent gateway. Nothing about the browser is forged.
/// </summary>
public static class ClaudeWindow
{
    public const string UpdateHelper = "当前助手不支持专用窗口，请更新并重启管理员助手。";
    public static Uri Home { get; } = new("https://claude.ai/");

    /// <summary>Only the gateway answers for this address.</summary>
    public static Uri Marker { get; } = new("http://claude-damn/");

    private static string Profiles => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallationIdentity.Id, "ClaudeBrowser");

    /// <summary>
    /// The program that opens a link in this window, for tools that let the user choose a browser. Some of them read
    /// the value like a shell, where a backslash or a space changes it.
    /// </summary>
    internal static string Opener => ClaudeSsh.PlainPath(ClaudeSsh.Program) ?? ClaudeSsh.Program;

    /// <summary>Command line tools started by Claude open their pages here. The user's own choice of browser stays.</summary>
    internal static void UseForLinks(IDictionary<string, string?> env)
    {
        if (!env.TryGetValue("BROWSER", out var chosen) || string.IsNullOrWhiteSpace(chosen)) env["BROWSER"] = Opener;
    }

    // The bot check and "Continue with Google" are part of the sign-in, but not Claude's own hosts.
    private static readonly string[] SignInHosts = ["claude.ai", "challenges.cloudflare.com", "accounts.google.com"];

    /// <summary>Every public site gets the strict treatment of Claude's own. Addresses and local names are refused.</summary>
    public static BrowserHost Classify(string host) =>
        host.Length <= 253 && host.Contains('.') && Ascii.IsValid(host) && Uri.CheckHostName(host) == UriHostNameType.Dns
            ? BrowserHost.Claude : BrowserHost.Other;

    public static Uri Parse(string text) =>
        // Some tools hand over the link with its quotes.
        Uri.TryCreate(text.Trim().Trim('"'), UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp && IsThisPc(url)) &&
        url.AbsoluteUri.Length <= 8192 ? url : throw new ArgumentException("专用窗口只能打开 https:// 链接和本机网页。");

    // The browser connects to these itself, whatever its proxy is. Everything else on such a page uses the gateway.
    private static bool IsThisPc(Uri url) => url.Host is "localhost" or "127.0.0.1" or "[::1]" ||
        url.Host.EndsWith(".localhost", StringComparison.Ordinal);

    /// <summary>Why the window cannot be used now, or null.</summary>
    public static string? Issue(ClaudeDamnConfig config, GatewayFlow? flow) =>
        !config.IndependentGatewayEnabled ? "请先启用独立网关，专用窗口的所有网站都经过它。"
        : flow == null ? "未取得独立网关的状态，请检查管理员助手后重试。"
        : flow.Window == null ? UpdateHelper
        : !flow.Window.Listening ? flow.Window.Error.Length > 0 ? flow.Window.Error : "专用窗口的入口正在打开，请稍后重试。"
        : flow.DesktopBlocked ? "Claude 桌面版已阻断，专用窗口也一并断开。请先在首页检查并解除阻断。"
        : flow.Health is not { Ready: true } ? "独立网关暂停转发，专用窗口暂时打不开网页。" : null;

    public static string Describe(ClaudeDamnConfig config, GatewayFlow? flow) => Issue(config, flow) ??
        (flow!.Window!.Active > 0 ? $"{flow.Window.Active} 条连接 · 窗口内的所有网站都走独立网关"
            : "在单独的浏览器窗口登录和使用 Claude。所有网站都走独立网关，登录状态会保留。") +
        (flow.Window.Error.Length > 0 ? $"。最近一次未连通：{flow.Window.Error}" : "");

    public static GatewayRouteCheck? Guard(GatewayFlow flow) =>
        IPEndPoint.TryParse(flow.Upstream, out var upstream)
            ? ClashInspector.GatewayGuard(new GatewayUpstream(upstream.Address.ToString(), upstream.Port) { ExitOnly = flow.ExitOnly }) : null;

    /// <summary>What the user should know when the window would refuse a host the sign-in needs, or null.</summary>
    public static async Task<string?> RouteNoticeAsync(GatewayRouteCheck? check, CancellationToken token)
    {
        if (check == null) return null;
        var refused = new List<string>();
        foreach (var host in SignInHosts)
            try { await check(host, token); }
            catch (GatewayRouteException) { refused.Add(host); }
        return refused.Count == 0 ? null : $"无法确认 Clash 会让这些登录域名走代理节点：{string.Join("、", refused)}。" +
            "专用窗口会拒绝连接它们，登录可能无法完成。\n\n请把 Clash 切换到全局模式并选择代理节点。TUN 和系统代理都关闭时，这不会改变其他应用的连接。";
    }

    /// <summary>Why the entrance would refuse this site, or null. The browser itself would only show a failed connection.</summary>
    public static async Task<string?> RefusalAsync(GatewayRouteCheck? check, string url, CancellationToken token)
    {
        if (check == null || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var site)) return null;
        try { await check(site.IdnHost, token); return null; }
        catch (GatewayRouteException ex) when (ex.Fault == RouteFault.OtherNode)
        {
            return $"Clash 会让 {site.IdnHost} 走与 {GatewayDomainProbe.Host} 不同的节点，网关会拒绝连接。请把 Clash 切换到全局模式并选择代理节点";
        }
        catch (GatewayRouteException)
        {
            return $"无法确认 Clash 会让 {site.IdnHost} 走代理节点，网关会拒绝连接。请把 Clash 切换到全局模式并选择代理节点";
        }
    }

    /// <summary>Whether a sign-in can be finished in the window now.</summary>
    public static async Task<bool> CanSignInAsync(ClaudeDamnConfig config, GatewayFlow? flow,
        Func<GatewayFlow, GatewayRouteCheck?> guard, CancellationToken token) =>
        Issue(config, flow) == null && await RouteNoticeAsync(guard(flow!), token) == null;

    public static void Open(Uri url, ClaudeDamnConfig config, string? detectedLocale = null)
    {
        var browsers = SafeBrowserLauncher.InstalledBrowsers();
        // A browser installed later must not leave the saved sign-in behind.
        var browser = browsers.FirstOrDefault(path => Directory.Exists(Profile(path))) ?? browsers.FirstOrDefault()
            ?? throw new InvalidOperationException("未找到 Edge、Chrome、Brave 或 Chromium，请先安装其中一个。");
        Directory.CreateDirectory(Profile(browser));
        using var process = Process.Start(CreateStartInfo(browser, Profile(browser), url, config, detectedLocale));
    }

    private static string Profile(string browser) => Path.Combine(Profiles, Path.GetFileNameWithoutExtension(browser));

    internal static ProcessStartInfo CreateStartInfo(string browser, string profile, Uri url, ClaudeDamnConfig config,
        string? detectedLocale)
    {
        // Through the shell, so the browser does not keep the handles of a tool that waits for the opener to finish.
        var start = new ProcessStartInfo(browser) { UseShellExecute = true };
        foreach (var argument in SafeBrowserLauncher.CommandLine(profile, url, config, detectedLocale, viaGateway: true))
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>
    /// A page without content of its own that opens <paramref name="url"/> once the browser is sealed. Edge applies the
    /// WebRTC setting only a moment after its first page has started, and a policy can override the options.
    /// </summary>
    internal static string StartPage(Uri url, bool viaGateway) => "data:text/html;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $$$"""
        <!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>claude-damn</title>
        <style>body{font:16px/1.7 "Segoe UI","Microsoft YaHei UI",sans-serif;max-width:560px;margin:18vh auto;padding:0 24px;color:#3d3929;background:#faf9f5}
        button{font:inherit;padding:6px 18px}@media(prefers-color-scheme:dark){body{color:#e8e6dc;background:#262624}}</style>
        <p id="state">正在检查窗口的线路…</p><button id="retry" hidden onclick="location.reload()">重试</button>
        <script>
        const wait = ms => new Promise(done => setTimeout(done, ms));
        const routed = async () => {{{(viaGateway ? $"fetch('{Marker}', {{ cache: 'no-store' }}).then(reply => reply.status === 204, () => false)" : "true")}}};
        // A sealed browser finds no address of its own to offer.
        const exposed = async () => {
          const peer = new RTCPeerConnection();
          try {
            return await new Promise(async done => {
              setTimeout(done, 3000, true);
              peer.onicecandidate = event => done(!!(event.candidate && event.candidate.candidate));
              peer.createDataChannel('');
              await peer.setLocalDescription();
            });
          } finally { peer.close(); }
        };
        (async () => {
          let gateway = false;
          for (let tries = 0; tries < 15; tries++) {
            gateway = await routed();
            if (gateway && !await exposed()) return location.replace({{{JsonSerializer.Serialize(url.AbsoluteUri)}}});
            await wait(300);
          }
          document.getElementById('state').textContent = gateway
            ? '网页仍能通过 WebRTC 看到本机地址，为避免泄露，未打开网页。请更新浏览器后重试。'
            : '这个窗口没有连上独立网关，未打开网页。请在 claude-damn 首页确认独立网关正在运行，然后重试。';
          document.getElementById('retry').hidden = false;
        })();
        </script>
        """));
}
