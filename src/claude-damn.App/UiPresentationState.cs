using ClaudeDamn.Core;

namespace ClaudeDamn.App;

internal sealed record ProtectionBadgeState(
    string Label,
    string BackgroundResourceKey,
    string ForegroundResourceKey);

// Keep the cause of the interruption independent of subsequent check results.
internal sealed record BlockNotice(string Reason, DateTimeOffset? At, bool Unconfirmed = false)
{
    public string Heading => At is { } time ? $"Claude 保护 · {time.ToLocalTime():MM-dd HH:mm:ss}" : "Claude 保护";
    public string Summary { get; } = Reason.Split('\n', 2)[0].Trim();

    // Desktop notifications can appear on the lock screen. Keep raw probe and exception details in the app.
    public static string Notification(IReadOnlyList<CheckResult> failures, string? trigger)
    {
        var summary = failures.Count == 0 ? "后台检查失败" : trigger ??
            string.Join("、", failures.Take(3).Select(c => $"{c.Title}（{c.StatusLabel}）"));
        if (trigger is null && failures.Count > 3) summary += $"等 {failures.Count} 项";
        return $"{summary}。点击查看完整原因。";
    }

    public static BlockNotice? Restore(ClaudeDamnState state) => !state.Blocked ? null :
        new(string.IsNullOrWhiteSpace(state.TripReason) || state.TripReason == "暂无"
            ? "上次运行已阻断，未记录具体原因" : state.TripReason, state.BlockedAt, state.BlockUnconfirmed);

    public static BlockNotice? RestoreCli(ClaudeDamnState state) => !state.CliBlocked ? null :
        new(string.IsNullOrWhiteSpace(state.CliTripReason) ? "上次运行已阻断 Claude CLI" : state.CliTripReason,
            state.CliBlockedAt, state.CliBlockUnconfirmed);

    public ClaudeDamnState ApplyCliTo(ClaudeDamnState state) => state with
    {
        CliBlocked = true, CliTripReason = Reason, CliBlockedAt = At, CliBlockUnconfirmed = Unconfirmed
    };

    public static BlockNotice Create(IReadOnlyList<CheckResult> failures, string? trigger,
        string? firewallError, DateTimeOffset at)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(trigger)) lines.Add(trigger);
        foreach (var check in failures)
        {
            // Stale details describe a previous observation, not the current interruption.
            if (check.Evidence.GetValueOrDefault("stale") == "true")
            {
                if (trigger is null)
                    lines.Add($"{check.Title}：{(check.Evidence.GetValueOrDefault("collection_state") == "timeout" ? "检查超时" : "采集失败")}，上次结果已失效");
                continue;
            }
            lines.Add($"{check.Title}（{check.StatusLabel}）：{check.Detail}");
        }
        if (lines.Count == 0) lines.Add("无法确认当前网络环境，请重新检查");
        return new BlockNotice(string.Join("\n", lines), at).WithFirewall(firewallError);
    }

    /// <summary>The same interruption after another attempt to block. Only the result of the firewall changes.</summary>
    public BlockNotice WithFirewall(string? error)
    {
        const string failed = "\n未能确认防火墙阻断：";
        var cause = Reason.Split(failed, 2)[0];
        return new(error is null ? cause : cause + failed + error, At, error is not null);
    }

    public ClaudeDamnState ApplyTo(ClaudeDamnState state) =>
        state with { Blocked = true, TripReason = Reason, BlockedAt = At, BlockUnconfirmed = Unconfirmed };
}

/// <summary>
/// Pure, UI-thread-independent presentation of a report: the overall badge and the text of one check.
/// </summary>
internal static class UiPresentationState
{
    public static ProtectionBadgeState ComputeBadge(
        ClaudeDamnReport? report,
        bool blocked,
        bool ignoreWebRtc)
    {
        if (blocked)
        {
            return new ProtectionBadgeState("已阻断", "StatusWarnBackgroundBrush", "StatusWarnBrush");
        }

        if (report is null)
        {
            return new ProtectionBadgeState("检查中", "StatusUnknownBackgroundBrush", "StatusUnknownBrush");
        }

        if (ProtectionPolicyEvaluator.HasEffectiveUiStatus(report, CheckStatus.Fail, ignoreWebRtc))
        {
            return new ProtectionBadgeState("异常", "StatusErrorBackgroundBrush", "StatusErrorBrush");
        }

        if (ProtectionPolicyEvaluator.HasEffectiveUiStatus(report, CheckStatus.Warn, ignoreWebRtc))
        {
            return new ProtectionBadgeState("注意", "StatusWarnBackgroundBrush", "StatusWarnBrush");
        }

        if (ProtectionPolicyEvaluator.HasEffectiveUiStatus(report, CheckStatus.Unknown, ignoreWebRtc))
        {
            return new ProtectionBadgeState("未验证", "StatusUnknownBackgroundBrush", "StatusUnknownBrush");
        }

        return new ProtectionBadgeState("正常", "StatusOkBackgroundBrush", "StatusOkBrush");
    }

    public static string FormatCheckEvidence(CheckResult? check)
    {
        if (check is null)
        {
            return "点击左侧检查矩阵任意一行，查看完整详情与结构化 Evidence。";
        }

        if (check.Id == ClaudeDamnCheckIds.ClaudeDomains)
        {
            var details = new List<string>
            {
                check.Detail,
                $"{check.StatusLabel} · {(check.Blocking && !check.Passed ? "本项阻断启动" : "本项不阻断启动")}"
            };
            if (check.HttpsResults is { } results)
            {
                if (check.Evidence.GetValueOrDefault("stale") == "true") details.Add("以下为上次结果，已过期");
                else if (check.IsCached) details.Add("以下为缓存结果");
                var sample = check.Evidence.GetValueOrDefault("stale") == "true"
                    ? null : check.Evidence.GetValueOrDefault("route_sample");
                details.AddRange(ClaudeHttpsResult.DetailLines(results, sample));
            }
            details.Add("可达表示收到 HTTP 响应。仅 api.anthropic.com 的 401 符合预期。IPv4 回显和 Claude 线路分别采样，不能证明客户端实际出口。未测试登录、发消息。");
            return string.Join(Environment.NewLine, details);
        }

        var lines = new List<string>
        {
            $"检查项：{check.Title} ({check.Id})",
            $"状态：{check.StatusLabel}（{(check.Blocking ? "阻断项" : "非阻断项")}）",
            $"详情：{check.Detail}"
        };

        if (check.Evidence is { Count: > 0 })
        {
            lines.Add("结构化 Evidence：");
            foreach (var kv in check.Evidence.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                var value = string.IsNullOrWhiteSpace(kv.Value) ? "(空)" : kv.Value;
                lines.Add($"  {kv.Key} = {value}");
            }
        }
        else
        {
            lines.Add("结构化 Evidence：无");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
