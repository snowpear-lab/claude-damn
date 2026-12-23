using ClaudeDamn.App;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

/// <summary>What the new Status page concludes from a report.</summary>
internal static class StatusViewTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        var config = new ClaudeDamnConfig(ExpectedExitIp: "203.0.113.10", ExpectedExitCountry: "US");
        var ok = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe(), new FakeInspector()).RunAsync(config, true, CancellationToken.None);
        var bad = await new ClaudeDamnCheckEngine(new ExtendedFakeProbe { ExitIp = "198.51.100.7", ExitCountry = "HK" }, new FakeInspector())
            .RunAsync(config, true, CancellationToken.None);

        var waiting = StatusView.Compose(null, null, null, false, "正在执行完整检查…");
        if (waiting.Tone != Tone.Neutral || waiting.Action != StatusAction.Check || waiting.Detail != "正在执行完整检查…")
            failures.Add("首次检查前状态页应显示检查中，主按钮为完整检查");
        if (waiting.IpQuality.HasResult || waiting.IpQuality.Status != "待检测")
            failures.Add("首次检查前状态页应展示待检测的 IP 质量模块");

        var launch = StatusView.Compose(ok, new MonitorSnapshot(ok, config), null, false, "");
        if (launch.IpQuality.Score is not null || launch.IpQuality.HasTrend || waiting.IpQuality.Score is not null)
            failures.Add("未配置数据源或尚未检查时不得推算 IP 质量分");
        if (SampleChart.NearestIndex(-0.05, 8) != 0 || SampleChart.NearestIndex(1.1, 8) != 7 ||
            SampleChart.NearestIndex(0.39, 8) != 3)
            failures.Add("图表悬停应吸附到最接近的真实采样点");
        await CheckScoresAsync(config, failures);
        if (ProtectionPolicyEvaluator.EvaluateLaunchGate(ok, false, false).Allowed !=
            (launch.Action == StatusAction.Launch && launch.Tone == Tone.Ok))
            failures.Add("阻断项全部通过时状态页结论与安全启动门禁必须一致");
        if (launch.ExitIp != "203.0.113.10" || launch.ExitCountry != "US")
            failures.Add("状态页应显示出口 IP 与国家");
        if (!launch.IpQuality.HasResult || !launch.IpQuality.Address.Contains("203.0.113.10", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(launch.IpQuality.Risk))
            failures.Add("检查完成后状态页应显示独立的 IP 质量卡片及风险分");

        var risky = StatusView.Compose(bad, new MonitorSnapshot(bad, config), null, false, "");
        if (risky.Action != StatusAction.Check || risky.Tone != Tone.Error || risky.ShowFullCheck)
            failures.Add("存在阻断失败但未阻断时，主按钮应为完整检查且结论为红色");
        if (risky.Issues.FirstOrDefault() is not { Blocking: true, Tone: Tone.Error })
            failures.Add("需要处理列表应把失败的阻断项排在最前");
        if (risky.Issues.Any(issue => issue.Tone == Tone.Ok))
            failures.Add("需要处理列表只列失败、警告和未验证项");

        var trip = BlockNotice.Create(ProtectionPolicyEvaluator.GetEffectiveBlockingFailures(bad), null, null, DateTimeOffset.UtcNow);
        var blocked = StatusView.Compose(bad, new MonitorSnapshot(bad, config), trip, false, "");
        if (blocked.Action != StatusAction.Recover || blocked.Title != "已阻断" || blocked.Tone != Tone.Warn || blocked.TripReason != trip.Reason)
            failures.Add("已阻断时状态页应显示阻断原因，主按钮为检查并解除阻断");

        var unconfirmed = trip with { Unconfirmed = true };
        var unconfirmedView = StatusView.Compose(bad, new MonitorSnapshot(bad, config), unconfirmed, false, "");
        if (unconfirmedView.Title != "阻断未确认" || unconfirmedView.Tone != Tone.Error)
            failures.Add("防火墙阻断未确认时状态页应以红色显示「阻断未确认」");

        if (Tones.FromKey("StatusOkBrush") != Tone.Ok || Tones.FromKey("StatusErrorBackgroundBrush") != Tone.Error ||
            Tones.FromKey("StatusUnknownBrush") != Tone.Neutral || Tones.FromKey("TextBrush") != Tone.Default)
            failures.Add("旧状态色键必须映射到新界面的四种状态色");
    }

    private static async Task CheckScoresAsync(ClaudeDamnConfig config, ICollection<string> failures)
    {
        config = config with { IpReputation = new IpReputationConfig("https://rep.test/{ip}") };
        var reputation = new IpReputationRecord(DateTimeOffset.UtcNow, 12, IsProxy: false, IsVpn: false,
            IsTor: false, IsHosting: false, BlacklistCount: 0);
        var probe = new ExtendedFakeProbe { IpReputation = reputation };
        var report = await new ClaudeDamnCheckEngine(probe, new FakeInspector()).RunAsync(config, true, default);
        MonitorSnapshot Sample(IpReputationRecord record) =>
            new(report with { Network = report.Network with { IpReputation = record } }, config);
        var state = new AppState();
        var first = Sample(reputation);
        var verified = reputation with { Score = 0,
            Sources = [new("ProxyCheck", 0, false, false, false, false, NetworkType: "Residential", Abuse: false),
                new("IPLocate", null, false, false, false, false, NetworkType: "isp", Abuse: false)] };
        var stable = report with
        {
            Network = report.Network with { IpReputation = verified, IpDriftCount48h = 1, PreviousExitIp = report.Network.ExitIp,
                ExitSampleSpan = TimeSpan.FromHours(24) },
            Checks = report.Checks.Select(c => c.Id == ClaudeDamnCheckIds.IpConsistency
                ? c with { Status = CheckStatus.Ok, Evidence = new Dictionary<string, string>() } : c).ToArray()
        };
        if (new MonitorSnapshot(stable, config).IpQuality.QualityScore != 100 ||
            new MonitorSnapshot(stable with { Network = stable.Network with { PreviousExitIp = "" } }, config).IpQuality.QualityScore != 90)
            failures.Add("六项均通过才可满分，只有一次出口采样时稳定性保留待核实");
        IpQualitySnapshot Rate(IpReputationRecord record, int hours = 24) => new MonitorSnapshot(stable with
            { Network = stable.Network with { IpReputation = record, ExitSampleSpan = TimeSpan.FromHours(hours) } }, config).IpQuality;
        IpReputationRecord Second(Func<IpSourceReading, IpSourceReading> change) =>
            verified with { Sources = [verified.Sources![0], change(verified.Sources[1])] };
        if (Rate(verified) is not { CapNotice: "", Status: "未发现风险" } ||
            Rate(verified, 23) is not { QualityScore: 90, StabilityQuality: null, Stability: "23/24 小时", Status: "部分验证" })
            failures.Add("只用一个出口时，采样跨度满 24 小时才能得到稳定性分");
        foreach (var (record, limit, total, reason) in new (IpReputationRecord, int, int, string)[]
        {
            (Second(s => s with { NetworkType = "business" }), 80, 100, "住宅属性未确认"),
            (Second(s => s with { NetworkType = "hosting" }), 50, 90, "有机房标记"),
            (Second(s => s with { Hosting = true }), 50, 90, "有机房标记"),
            (Second(s => s with { Vpn = true, Hosting = true }), 20, 70, "命中风险项（VPN）"),
            (Second(s => s with { Tor = true, Abuse = true }), 20, 65, "命中风险项（Tor、失陷或滥用标记）"),
            (verified with { BlacklistCount = 1 }, 20, 85, "命中风险项（黑名单）")
        })
            if (Rate(record) is var rated && (rated.QualityScore != limit ||
                rated.CapNotice != $"{reason}，最高 {limit} 分（分项合计 {total}）" ||
                rated.Status != (limit == 80 ? "未发现风险" : "需要关注")))
                failures.Add($"{reason}时应封顶 {limit} 分并说明原因，实际 {rated.QualityScore} 分，{rated.Status}，{rated.CapNotice}");
        state.RecordIpQualityScore(first);
        var view = StatusView.Compose(report, first, null, false, "", state.IpQualityHistory).IpQuality;
        if (view.Score != 71.4 || view.Risk != "12/100" || view.HasTrend ||
            !view.Rows.Select(row => row.Score).SequenceEqual(new double?[] { 88, 100, 100, 100, null, null }))
            failures.Add("IP 质量应反向换算风险分，按各项权重累计已核实得分，首次采集不绘制趋势线");
        if (Sample(reputation with { Score = 0 }).IpQuality.QualityScore != 75 ||
            Sample(reputation with { Score = 100, IsProxy = true, IsHosting = true, BlacklistCount = 1 }).IpQuality.QualityScore != 0)
            failures.Add("IP 质量图应区分已核实得分、零分和未知");
        var partial = Sample(reputation with { IsTor = null, BlacklistCount = null });
        if (partial.IpQuality.QualityScore != 36.4 || partial.IpQuality.ProxyQuality is not null ||
            !new StatusIpQuality(partial, null).Caption.Contains("2/6"))
            failures.Add("缺失的代理标记和黑名单不得视为通过，参考分应显示覆盖项数");
        if (Sample(reputation with { Score = double.NaN, BlacklistCount = -1, IsVpn = true, IsTor = null })
            .IpQuality is not { ReputationQuality: null, BlacklistQuality: null, ProxyQuality: 0 })
            failures.Add("无效读数不计分，已命中的代理标记仍应得零分");
        var stale = new MonitorSnapshot(EvidenceFreshness.AfterTimeout(report, 45000), config);
        var skipped = new MonitorSnapshot(report with { Checks = report.Checks.Select(c =>
            c.Id == ClaudeDamnCheckIds.IpRepScore ? c with { Status = CheckStatus.Skip } : c).ToArray() }, config);
        if (stale.IpQualityPoint is not null || stale.IpQuality.QualityScore is not null ||
            skipped.IpQuality.ReputationQuality is not null || skipped.IpQuality.Risk != "已跳过" ||
            new StatusIpQuality(skipped, null).DetailCheckId != ClaudeDamnCheckIds.IpRepProxy)
            failures.Add("过期和跳过的检测项不得继续显示旧分数");
        state.RecordIpQualityScore(stale);
        state.RecordIpQualityScore(new MonitorSnapshot(report with { ObservedAt = report.ObservedAt.AddMinutes(2) }, config));
        if (state.IpQualityHistory.Count != 1 || new StatusIpQuality(stale, state.IpQualityHistory).History.Count != 0)
            failures.Add("旧信誉数据不能生成重复采样点，超时后应隐藏趋势");
        for (var index = 1; index <= 13; index++)
            state.RecordIpQualityScore(Sample(reputation with { CheckedAt = reputation.CheckedAt.AddMinutes(index), Score = index * 4 }));
        if (state.IpQualityHistory.Count != 12 || state.IpQualityHistory[0].Score != 72.6 || state.IpQualityHistory[^1].Score != 59.4)
            failures.Add("趋势应仅保留最近 12 次独立采样");
        var latest = Sample(reputation with { CheckedAt = reputation.CheckedAt.AddMinutes(13), Score = 52 });
        if (new StatusIpQuality(latest, state.IpQualityHistory) is not { HasTrend: true, Delta: "-1.2 分" })
            failures.Add("趋势变化量应与最近两次采样一致");
        state.RecordIpQualityScore(Sample(reputation with { CheckedAt = reputation.CheckedAt.AddMinutes(14), IsTor = null }));
        if (state.IpQualityHistory.Count != 1)
            failures.Add("评分依据变化后应重新绘制趋势");
        state.RecordIpQualityScore(new MonitorSnapshot(report with { Network = report.Network with
        {
            ExitIp = "198.51.100.7", IpReputation = reputation with { CheckedAt = reputation.CheckedAt.AddMinutes(15), IsTor = null }
        } }, config));
        if (state.IpQualityHistory.Count != 1 || state.IpQualityHistory[0].Address != "198.51.100.7")
            failures.Add("不同出口 IP 的分数不得连线");
    }
}
