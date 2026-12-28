using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

/// <summary>What cut Claude off. The event history stores these names.</summary>
public enum BlockCause { Helper, Connections, Policy, Gateway, Network, Unchecked, Other }

/// <summary>
/// The cause of one block, short enough for a list. Kept for 30 days, so it never holds an address, PID or path.
/// </summary>
public sealed record BlockReason(BlockCause Cause, string Detail = "")
{
    private static readonly Regex Source = new(@"\A(?<name>[^>]+)>(?<side>local|remote|unknown):(?<port>\d+)(?:\((?<peer>[^)]+)\))?\z");

    public string Title => Cause switch
    {
        BlockCause.Helper => "管理员助手没有响应",
        BlockCause.Connections => "已发现网关外建立的 TCP 连接",
        BlockCause.Policy => "防护规则没有生效",
        BlockCause.Gateway => "独立网关中断",
        BlockCause.Network => "代理、TUN 或出口异常",
        BlockCause.Unchecked => "检查没有完成",
        _ => "其他检查未通过"
    };

    /// <param name="trigger">Set when a check could not finish, so the rows only hold older evidence.</param>
    public static BlockReason Of(IReadOnlyList<CheckResult> failures, string? trigger, bool gateway)
    {
        if (trigger != null) return new(BlockCause.Unchecked, Clean(trigger));
        var failed = failures.Where(check => check.Status != CheckStatus.Unknown).ToArray();
        CheckResult? Find(params string[] ids) =>
            ids.Select(id => failed.FirstOrDefault(check => check.Id == id)).FirstOrDefault(check => check != null);

        // One fault fails several rows. Without the assistant nothing below can pass, so the order names the cause.
        if (Find(ClaudeDamnCheckIds.HelperService) != null) return new(BlockCause.Helper);
        if (Find(ClaudeDamnCheckIds.ActiveConnections) is { } connections)
            return connections.Evidence.GetValueOrDefault("unexpected") == "unknown"
                ? new(BlockCause.Unchecked, "没有取得 Claude 的连接信息")
                : new(BlockCause.Connections, DescribeSources(connections.Evidence.GetValueOrDefault("unexpected_sources")));
        if (Find(ClaudeDamnCheckIds.WfpPolicy, ClaudeDamnCheckIds.FirewallReadiness, ClaudeDamnCheckIds.TcpOnlyPolicy,
                ClaudeDamnCheckIds.ClaudeProcess) is { } policy)
            return new(BlockCause.Policy, policy.Detail.Length > 0 ? Clean(policy.Detail) : NotPassed([policy]));
        if (Find(ClaudeDamnCheckIds.ProxyClient, ClaudeDamnCheckIds.VpnAdapter, ClaudeDamnCheckIds.DefaultRoute,
                ClaudeDamnCheckIds.EgressIp) is { } path)
            return gateway ? new(BlockCause.Gateway, Clean(path.Detail)) : new(BlockCause.Network, NotPassed(failed));
        return failed.Length > 0 ? new(BlockCause.Other, NotPassed(failed))
            // A timed-out cycle leaves every row unverified. Naming them all says nothing.
            : new(BlockCause.Unchecked, failures.Count is 0 or > 6 ? "" : $"没有取得结果：{Names(failures)}");
    }

    private static string NotPassed(IReadOnlyList<CheckResult> checks) => $"未通过：{Names(checks)}";

    private static string Names(IReadOnlyList<CheckResult> checks) =>
        string.Join("、", checks.Take(3).Select(check => check.Title)) + (checks.Count > 3 ? $" 等 {checks.Count} 项" : "");

    // Whatever follows a colon can be the text of an exception.
    internal static string Clean(string text)
    {
        var line = ClaudeDamnStateStore.Sanitize(text.Split('\r', '\n', '：')[0]).Trim();
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>Turns "curl.exe>local:7897(verge-mihomo.exe)", the form the activity log uses, into a sentence.</summary>
    internal static string DescribeSources(string? sources)
    {
        if (string.IsNullOrEmpty(sources)) return "";
        return string.Join("；", sources.Split(',').Select(item => Source.Match(item)).Where(match => match.Success)
            .GroupBy(match => (Name: match.Groups["name"].Value, Side: match.Groups["side"].Value, Peer: match.Groups["peer"].Value))
            .Select(group =>
            {
                var ports = string.Join("、", group.Select(match => int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture))
                    .Where(port => port > 0).Distinct().Order());
                var name = group.Key.Name == "unknown" ? "未知程序" : group.Key.Name;
                return ports.Length == 0 || group.Key.Side == "unknown" ? $"{name} 的连接目标未知"
                    : group.Key.Side == "remote" ? $"{name} 已连接非本机地址的 {ports} 端口"
                    : $"{name} 连到本机 {ports} 端口" + (group.Key.Peer.Length > 0 ? $"（{group.Key.Peer}）" : "");
            }));
    }
}

/// <summary>Every time Claude was cut off, with the cause. Older events have no cause of their own, so the activity log fills it in.</summary>
public static class BlockHistory
{
    public sealed record Entry(DateTimeOffset At, bool Cli, BlockReason? Reason, DateTimeOffset? RecoveredAt);
    private sealed record Logged(DateTimeOffset At, bool Cli, BlockReason Reason);

    private static readonly Regex Line = new(@"\A(?<time>\S+) action=(?<cli>cli-)?trip-block ");
    private static readonly Regex Check = new(@" (?<id>[a-z0-9-]+)=(?<status>fail|unknown)(?= |\z)");
    private static readonly Regex Sources = new(@" tcp-source=(?<value>\S+)");

    // The activity log only has the IDs. These are the rows that can block Claude.
    private static readonly Dictionary<string, string> Titles = new()
    {
        [ClaudeDamnCheckIds.HelperService] = "管理员助手",
        [ClaudeDamnCheckIds.ActiveConnections] = "活动连接",
        [ClaudeDamnCheckIds.WfpPolicy] = "WFP 出站锁",
        [ClaudeDamnCheckIds.FirewallReadiness] = "防火墙保护",
        [ClaudeDamnCheckIds.TcpOnlyPolicy] = "Claude TCP-only",
        [ClaudeDamnCheckIds.ClaudeProcess] = "Claude 进程",
        [ClaudeDamnCheckIds.ProxyClient] = "代理客户端",
        [ClaudeDamnCheckIds.VpnAdapter] = "VPN/TUN 网卡",
        [ClaudeDamnCheckIds.DefaultRoute] = "目标最佳路由",
        [ClaudeDamnCheckIds.EgressIp] = "出口 IP",
        [ClaudeDamnCheckIds.ClaudeRouting] = "指定出口",
        [ClaudeDamnCheckIds.Ipv6] = "IPv6 出口",
        [ClaudeDamnCheckIds.WebRtc] = "WebRTC 泄露",
        [ClaudeDamnCheckIds.LiveRoutes] = "实时线路与遥测",
        [ClaudeDamnCheckIds.Dns] = "DNS 解析",
        [ClaudeDamnCheckIds.ClaudeDomains] = "Claude HTTPS"
    };

    /// <param name="events">In any order.</param>
    /// <param name="log">Block lines of the activity log.</param>
    public static IReadOnlyList<Entry> Read(IReadOnlyList<NetworkEvent> events, IEnumerable<string> log)
    {
        var logged = log.Select(Parse).OfType<Logged>().ToArray();
        var entries = new List<Entry>();
        foreach (var item in events.OrderBy(item => item.Time))
        {
            var cli = item.Kind is NetworkEventKind.CliBlocked or NetworkEventKind.CliRecovered;
            if (item.Kind is NetworkEventKind.Blocked or NetworkEventKind.CliBlocked)
                // The log line follows the event at once, but it only has whole seconds.
                entries.Add(new(item.Time, cli, item.Reason ?? logged.FirstOrDefault(line => line.Cli == cli &&
                    (line.At - item.Time).Duration() <= TimeSpan.FromSeconds(3))?.Reason, null));
            else if (item.Kind is NetworkEventKind.Recovered or NetworkEventKind.CliRecovered &&
                     entries.FindLastIndex(entry => entry.Cli == cli) is >= 0 and var last && entries[last].RecoveredAt == null)
                entries[last] = entries[last] with { RecoveredAt = item.Time };
        }
        entries.Reverse();
        return entries;
    }

    private static Logged? Parse(string line)
    {
        var head = Line.Match(line);
        if (!head.Success || !DateTimeOffset.TryParse(head.Groups["time"].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at)) return null;
        var evidence = new Dictionary<string, string>();
        if (Sources.Match(line) is { Success: true } sources) evidence["unexpected_sources"] = sources.Groups["value"].Value;
        var checks = Check.Matches(line).Where(match => Titles.ContainsKey(match.Groups["id"].Value))
            .Select(match => new CheckResult(match.Groups["id"].Value, Titles[match.Groups["id"].Value],
                match.Groups["status"].Value == "fail" ? CheckStatus.Fail : CheckStatus.Unknown, true, "", evidence)).ToArray();
        // Only the independent gateway runs without the check of the VPN adapter.
        return new(at, head.Groups["cli"].Success, BlockReason.Of(checks, null, gateway: !line.Contains(" vpn-adapter=", StringComparison.Ordinal)));
    }

    /// <param name="period">What <paramref name="entries"/> covers, for example "近 7 天".</param>
    public static string Report(IReadOnlyList<Entry> entries, string period, int limit = int.MaxValue)
    {
        var text = new StringBuilder($"# 阻断记录 {DateTime.Now:yyyy-MM-dd HH:mm:ss}").AppendLine();
        if (entries.Count == 0) return text.Append(period).Append("没有阻断记录").ToString();
        var cli = entries.Count(entry => entry.Cli);
        text.Append($"{period}共 {entries.Count} 次");
        if (cli > 0) text.Append($"：Desktop {entries.Count - cli} 次，CLI {cli} 次");
        text.AppendLine().AppendLine();
        foreach (var group in entries.GroupBy(entry => entry.Reason?.Title ?? "没有记录原因").OrderByDescending(group => group.Count()))
            text.AppendLine($"{group.Count(),4} 次  {group.Key}");

        text.AppendLine().AppendLine(entries.Count > limit ? $"最近 {limit} 次" : "每次详情");
        foreach (var entry in entries.Take(limit))
        {
            text.AppendLine().AppendLine($"{entry.At.ToLocalTime():MM-dd HH:mm:ss}  {(entry.Cli ? "CLI" : "Desktop")}  {entry.Reason?.Title ?? "没有记录原因"}");
            if (entry.Reason?.Detail is { Length: > 0 } detail) text.AppendLine("  " + detail);
            if (entry.RecoveredAt is { } at)
                text.AppendLine($"  {at.ToLocalTime().ToString(at.ToLocalTime().Date == entry.At.ToLocalTime().Date ? "HH:mm:ss" : "MM-dd HH:mm:ss")} 解除");
        }
        if (entries.Take(limit).Any(entry => entry.Reason is { Cause: BlockCause.Gateway, Detail: "" }))
            text.AppendLine().Append("较早的网关中断没有记录具体原因，新的记录会写明。");
        return text.ToString().TrimEnd();
    }
}
