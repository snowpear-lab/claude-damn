using ClaudeDamn.Core;

namespace ClaudeDamn.App;

/// <summary>How the checks are grouped on screen, with a short title for each. Shared by the old and the new UI.</summary>
internal static class CheckCatalog
{
    public static readonly (string Title, string Icon, (string Id, string Title)[] Checks)[] Sections =
    [
        ("网络连接", "\uE774",
        [
            (ClaudeDamnCheckIds.ProxyClient, "代理客户端"),
            (ClaudeDamnCheckIds.VpnAdapter, "VPN / TUN 网卡"),
            (ClaudeDamnCheckIds.DefaultRoute, "默认路由"),
            (ClaudeDamnCheckIds.EgressIp, "出口 IP"),
            (ClaudeDamnCheckIds.Dns, "DNS 隧道"),
            (ClaudeDamnCheckIds.DnsLeak, "DNS 泄露"),
            (ClaudeDamnCheckIds.Ipv6, "IPv6 出口"),
            (ClaudeDamnCheckIds.WebRtc, "WebRTC 检测"),
            (ClaudeDamnCheckIds.ClaudeDomains, "Claude HTTPS")
        ]),
        ("应用与防护", "\uEA18",
        [
            (ClaudeDamnCheckIds.ClaudeProcess, "Claude 进程"),
            (ClaudeDamnCheckIds.ActiveConnections, "活动连接"),
            (ClaudeDamnCheckIds.HelperService, "管理员助手"),
            (ClaudeDamnCheckIds.WfpPolicy, "WFP 出站锁"),
            (ClaudeDamnCheckIds.FirewallReadiness, "防火墙"),
            (ClaudeDamnCheckIds.TcpOnlyPolicy, "Claude UDP 阻断"),
            (ClaudeDamnCheckIds.ClashRules, "Clash 规则"),
            (ClaudeDamnCheckIds.ClientLanguage, "客户端语言")
        ]),
        ("出口与地区", "\uE707",
        [
            (ClaudeDamnCheckIds.IpConsistency, "48h 出口 IP"),
            (ClaudeDamnCheckIds.Timezone, "时区一致性"),
            (ClaudeDamnCheckIds.Locale, "系统地区"),
            (ClaudeDamnCheckIds.Asn, "ASN 网络类型"),
            (ClaudeDamnCheckIds.IpRepScore, "IP 风险分"),
            (ClaudeDamnCheckIds.IpRepProxy, "代理标记"),
            (ClaudeDamnCheckIds.IpRepHosting, "机房属性"),
            (ClaudeDamnCheckIds.IpRepBlacklist, "黑名单")
        ])
    ];
}
