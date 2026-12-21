using System.Windows.Media;
using ClaudeDamn.Core;
using Brush = System.Windows.Media.Brush;

namespace ClaudeDamn.App;

internal sealed class DashboardView
{
    internal sealed record Counter(CheckFilter Filter, int? Count, Brush Tone)
    {
        public string Value => Count?.ToString() ?? "—";
        public bool HasResult => Count > 0;
        public string Description => Count.HasValue ? $"查看{Filter.Title}项，共 {Count} 项" : $"{Filter.Title}，等待检测";
    }
    internal sealed record Item(string Id, string Title, string Value, string Status, Brush Tone, string Description, CheckStatus? Result)
    {
        public bool HasResult => Result.HasValue;
    }

    internal sealed record Group(string Title, string Icon, Item[] Items)
    {
        public string Summary
        {
            get
            {
                var missing = Items.Count(item => !item.HasResult);
                if (missing > 0) return $"{Items.Length - missing}/{Items.Length} 已检测";
                var included = Items.Count(item => item.Result != CheckStatus.Skip);
                return included == 0 ? "全部跳过" : $"通过 {Items.Count(item => item.Result == CheckStatus.Ok)}/{included}";
            }
        }
    }

    internal sealed record Metric(MonitorMetric Reading, Brush Tone, bool HasResult)
    {
        public string Description => $"{Reading.Title}，{Reading.Value}，{Reading.Caption}。{Reading.Description}";
    }

    private static readonly (string Title, string Icon, (string Id, string Title)[] Checks)[] Sections =
    [
        ("网络连接", "\uE774",
        [
            (ClaudeDamnCheckIds.ProxyClient, "代理客户端"),
            (ClaudeDamnCheckIds.VpnAdapter, "VPN / TUN 网卡"),
            (ClaudeDamnCheckIds.DefaultRoute, "默认路由"),
            (ClaudeDamnCheckIds.EgressIp, "出口 IP"),
            (ClaudeDamnCheckIds.Dns, "DNS 隧道"),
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

    public string PassRate { get; }
    public DoubleCollection Ring { get; }
    public string Summary { get; }
    public string Total { get; }
    public Counter[] Counts { get; }
    public Group[] Groups { get; }
    public Metric[] Metrics { get; }

    public DashboardView(MonitorSnapshot? snapshot, int blockingCount, Func<string, Brush> brush)
    {
        Counts = CheckFilter.Options.Where(filter => filter.Status.HasValue)
            .Select(filter => new Counter(filter, snapshot?.Rows.Count(filter.Matches), brush(filter.ToneKey))).ToArray();
        var states = Counts.ToDictionary(counter => counter.Filter.Status!.Value);
        PassRate = snapshot?.PassRate ?? "—";
        var fraction = snapshot is { Included: > 0 } ? (double)snapshot.Passed / snapshot.Included : 0;
        Ring = new DoubleCollection { Math.PI * (104 - 8) / 8 * fraction, 100 };
        Summary = snapshot is null ? "等待首轮检测"
            : $"{(snapshot.TimedOut ? "超时" : "耗时")} {snapshot.Duration}  ·  阻断 {blockingCount} 项  ·  缓存 {snapshot.Cached} 项"
              + (snapshot.Expired > 0 ? $"  ·  过期 {snapshot.Expired} 项" : "");
        var rows = snapshot?.Rows.ToDictionary(row => row.Check.Id, StringComparer.OrdinalIgnoreCase) ?? new();
        Metrics = MonitorSnapshot.Metrics(snapshot).Select(metric =>
            new Metric(metric, brush(metric.ToneKey), metric.Id == ClaudeDamnCheckIds.IpRepScore
                ? snapshot?.IpQuality.HasResult == true
                : rows.ContainsKey(metric.Id))).ToArray();
        Item CreateItem(string id, string title)
        {
            if (!rows.Remove(id, out var row))
                return new(id, title, "", snapshot is null ? "待检测" : "无结果", brush("StatusSkipBrush"), title, null);
            var status = states[row.Check.Status];
            return new(id, title, row.Value, status.Filter.Title, status.Tone, row.ToString(), row.Check.Status);
        }
        Groups = Sections.Select(section =>
        {
            var items = section.Checks.Select(check => CreateItem(check.Id, check.Title)).ToArray();
            return new Group(section.Title, section.Icon, items);
        }).ToArray();
        if (rows.Count > 0)
        {
            var extra = rows.Values.ToArray().Select(row => CreateItem(row.Check.Id,
                row.Check.Id == ClaudeDamnCheckIds.ClaudeRouting ? "指定出口" : row.Check.Title));
            Groups[^1] = Groups[^1] with { Items = Groups[^1].Items.Concat(extra).ToArray() };
        }
        var total = Groups.Sum(group => group.Items.Length);
        Total = snapshot is null ? $"{total} 项" : snapshot.Rows.Count == total
            ? $"{total} 项" : $"{total} 项 · {total - snapshot.Rows.Count} 项无结果";
    }
}
