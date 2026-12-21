using ClaudeDamn.App;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>What the new Checks page lists and shows for a report.</summary>
internal static class ChecksViewTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US");
        var report = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe { ExitIp = "198.51.100.7", ExitCountry = "HK" }, new FakeInspector())
            .RunAsync(config, true, CancellationToken.None);
        var monitor = new MonitorSnapshot(report, config);

        var (all, selected, _, _) = ChecksComposer.Items(monitor, CheckFilter.All, null, "");
        if (all.Count != monitor.Rows.Count || all.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count)
            failures.Add("检查页「全部」必须列出每个检查项且只列一次");
        var groups = all.Select(item => item.Group).Distinct().ToArray();
        var catalog = CheckCatalog.Sections.Select(section => section.Title).Where(groups.Contains).ToArray();
        if (!groups.Take(catalog.Length).SequenceEqual(catalog))
            failures.Add("检查页分组顺序必须与检查目录一致，未归类项放在最后");
        if (all.Any(item => item.Group == ChecksComposer.OtherGroup) && groups[^1] != ChecksComposer.OtherGroup)
            failures.Add("未归类检查项应归入最后的「其他」分组");
        if (selected != ClaudeDamnCheckIds.EgressIp)
            failures.Add("未指定检查项时应默认选中第一个失败项");

        var (failed, _, _, _) = ChecksComposer.Items(monitor, CheckFilter.Options.First(option => option.Status == CheckStatus.Fail), null, "");
        if (failed.Count == 0 || failed.Any(item => item.Tone != Tone.Error))
            failures.Add("「失败」筛选只应列出失败项");

        var filters = ChecksComposer.Filters(monitor, CheckFilter.Issues);
        if (filters.Single(option => option.Filter == CheckFilter.All).Count != monitor.Rows.Count ||
            filters.Single(option => option.Filter == CheckFilter.Issues).Count != monitor.Rows.Count(row => row.IsIssue) ||
            filters.Count(option => option.IsSelected) != 1 || !filters.Single(option => option.IsSelected).Filter.Equals(CheckFilter.Issues))
            failures.Add("检查页筛选项计数或选中状态不正确");

        var detail = ChecksComposer.Detail(monitor, report, config, ClaudeDamnCheckIds.EgressIp);
        if (detail is not { Blocking: true, Tone: Tone.Error } || !detail.Evidence.Contains("198.51.100.7") || !detail.ClipboardText.Contains(detail.Reading))
            failures.Add("检查详情应显示失败阻断项的判定依据，并可整体复制");
        if (detail is not { HasAdvice: true } || !detail.Facts.Contains(new CheckFact("当前出口", "198.51.100.7")) ||
            !detail.Facts.Contains(new CheckFact("指定出口", "203.0.113.10")))
            failures.Add("出口异常时应并列显示实测值、目标值和处理建议");
        var stale = EvidenceFreshness.AfterTimeout(report, 45000);
        if (ChecksComposer.Detail(new MonitorSnapshot(stale, config), stale, config, ClaudeDamnCheckIds.EgressIp)
            is not { HasAdvice: true, HasFacts: false })
            failures.Add("过期出口不能作为当前读数展示");
        if (ChecksComposer.Detail(monitor, report, config, "no-such-check") is not null || ChecksComposer.Detail(null, null, config, ClaudeDamnCheckIds.EgressIp) is not null)
            failures.Add("不存在的检查项或尚无报告时不应显示详情");

        var (none, noneSelected, summary, _) = ChecksComposer.Items(null, CheckFilter.All, null, "正在执行首次检查…");
        if (none.Count != 0 || noneSelected is not null || summary != "等待首轮检查")
            failures.Add("首轮检查前检查页应为空并提示等待");
    }
}
