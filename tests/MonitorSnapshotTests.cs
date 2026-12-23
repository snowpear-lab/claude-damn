using ClaudeDamn.App;
using ClaudeDamn.Core;

/// <summary>The readings, counts and filters the pages show for a report.</summary>
internal static class MonitorSnapshotTests
{
    internal static void Run(ClaudeDamnReport report, List<string> failures)
    {
        var config = ClaudeDamnConfig.CreateDefault();
        var checks = report.Checks.Select(check => check with
        {
            Evidence = new Dictionary<string, string> { ["collection_state"] = "collected" },
            ObservedAt = report.ObservedAt,
            Status = check.Id == ClaudeDamnCheckIds.IpConsistency ? CheckStatus.Ok : check.Status
        }).ToArray();
        var sample = report with
        {
            Checks = checks,
            Network = report.Network with
            {
                IpDriftCount48h = 1,
                LastCycleDurationMs = 1230,
                UdpEndpoints = null,
                StunResults = new[]
                {
                    new StunResult("example", 3478, "ok", "203.0.113.10", ""),
                    new StunResult("example", 19302, "unknown", "", "")
                }
            }
        };
        var metrics = new MonitorSnapshot(sample, config);
        var telemetry = sample with
        {
            Checks = [checks[0] with { Id = ClaudeDamnCheckIds.LiveRoutes, Status = CheckStatus.Ok, IsCached = false }],
            Network = sample.Network with { LiveRoutes = new(0, 0, 0, 0, 0, 0, 0, true, TelemetryEnabled: true) { ControllerMode = "rule" } }
        };
        if (ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(telemetry)?.MatchesTelemetrySetting(true) != true ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(EvidenceFreshness.AfterTimeout(telemetry, 45000)) is not null ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(EvidenceFreshness.AfterSingleCheckFailure(telemetry, ClaudeDamnCheckIds.LiveRoutes, 25000, true)) is not null ||
            ClaudeDamn.App.Runtime.SettingsService.CurrentTelemetryAudit(telemetry with { Checks = [] }) is not null)
            failures.Add("复检失败或缺少检查记录时不能展示旧的遥测核验结果");
        if (metrics.TcpCount != 0 || metrics.UdpCount is not null || metrics.UniqueIps != 1 || metrics.StunRate != "50%")
            failures.Add("监控应区分零连接和未知 UDP 端点，按不同 IP 数和 STUN 结果统计");
        var expired = new MonitorSnapshot(EvidenceFreshness.AfterTimeout(sample, 45000), config);
        if (expired.TcpCount is not null || expired.UniqueIps is not null || expired.StunRate != "—")
            failures.Add("超时后不得继续展示旧连接、出口数量和 STUN 比例");
        var mixed = Enum.GetValues<CheckStatus>().Select((status, index) => checks[index] with { Status = status }).ToArray();
        var summary = new MonitorSnapshot(sample with { Checks = mixed }, config);
        if (summary.PassRate != "25%" || summary.Included != 4 || summary.Rows.Count(row => row.IsIssue) != 3)
            failures.Add("通过率应排除跳过项，异常筛选应保留未验证、警告和失败");
        var issues = summary.SelectRows(CheckFilter.Issues, null);
        if (issues.Rows.Count != 3 || issues.Selected?.Check.Status != CheckStatus.Fail ||
            summary.Rows.Any(row => summary.SelectRows(CheckFilter.All, row.Check.Id).Selected != row))
            failures.Add("查看异常应优先定位失败项，直接进入检测项应准确选中对应记录");
        foreach (var filter in CheckFilter.Options.Where(option => option.Status.HasValue))
        {
            var filtered = summary.SelectRows(filter, mixed[0].Id);
            if (filtered.Rows.Count != 1 || filtered.Selected?.Check.Status != filter.Status ||
                !filtered.Summary.Contains("1 / 5"))
                failures.Add($"{filter.Title} 筛选应只展示对应状态并更新计数和选中项");
        }
        var disabled = new MonitorSnapshot(sample with { Checks = checks.Select(check => check with { Status = CheckStatus.Skip }).ToArray() }, config);
        if (disabled.PassRate != "—" || disabled.StunRate != "—" || disabled.UniqueIps.HasValue)
            failures.Add("全部跳过时不应显示通过率或推断数值");
        var empty = disabled.SelectRows(CheckFilter.Issues, mixed[0].Id);
        if (empty.Selected is not null || empty.Rows.Count != 0 || !empty.EmptyMessage.Contains("没有警告"))
            failures.Add("异常已消除时应清空选中项并显示提示");
        var readingSnapshot = new MonitorSnapshot(sample with
        {
            Network = sample.Network with
            {
                CurrentWindowsTimezone = "UTC",
                ExitWindowsTimezone = "India Standard Time",
                IpReputation = new IpReputationRecord(report.ObservedAt, Score: 0, IsHosting: false, BlacklistCount: 0)
            }
        }, config);
        var readings = readingSnapshot.Rows.ToDictionary(row => row.Check.Id);
        if (readings[ClaudeDamnCheckIds.Timezone].Value != $"相差 {5.5:0.##} h" ||
            readings[ClaudeDamnCheckIds.IpRepScore].Value != "0 分" ||
            readings[ClaudeDamnCheckIds.IpRepHosting].Value != "否" ||
            readings[ClaudeDamnCheckIds.IpRepBlacklist].Value != "0 项")
            failures.Add("时差应保留半小时偏移，零风险分、零命中与否定标记应正常显示");
        if (!readingSnapshot.IpQuality.HasResult || readingSnapshot.IpQuality.Risk != "0/100" ||
            readingSnapshot.IpQuality.Hosting != "否" || readingSnapshot.IpQuality.Blacklist != "0 项" ||
            !MonitorSnapshot.Metrics(readingSnapshot).Any(metric => metric.Title == "IP 质量"))
            failures.Add("首页网络指标应汇总出口 IP 的风险分、机房属性和黑名单结果");
        var cached = new MonitorSnapshot(sample with
        {
            Checks = checks.Select(check => check.Id == ClaudeDamnCheckIds.WebRtc ? check with { IsCached = true } : check).ToArray()
        }, config);
        if (cached.Cached != 1 || !cached.Caption(ClaudeDamnCheckIds.WebRtc, "1/2").Contains("缓存") ||
            !cached.Rows.Single(row => row.Check.Id == ClaudeDamnCheckIds.WebRtc).Source.Contains("缓存"))
            failures.Add("缓存的 STUN 结果必须在摘要与检查行标明来源");
        var partial = new MonitorSnapshot(EvidenceFreshness.AfterSingleCheckFailure(sample, ClaudeDamnCheckIds.ActiveConnections, 800, false), config);
        if (partial.TcpCount.HasValue || partial.StunRate != "50%")
            failures.Add("单项复检失败只影响对应读数");
    }
}
