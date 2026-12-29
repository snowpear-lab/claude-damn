using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

/// <summary>Pure settings helpers shared by every settings UI.</summary>
internal static class SettingsService
{
    internal static string[] ParseExitIps(string text) =>
        text.Split(new[] { ' ', '\r', '\n', '\t', ',', '，', ';', '；', '、' }, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();

    internal static ClaudeDamnConfig MergeUiEditsOverLatestConfig(
        ClaudeDamnConfig uiBaseline,
        ClaudeDamnConfig latestDisk,
        ClaudeDamnConfig uiCandidate)
    {
        var baseline = ClaudeDamnConfigStore.SanitizeAndValidate(uiBaseline, throwOnError: false);
        var disk = ClaudeDamnConfigStore.SanitizeAndValidate(latestDisk, throwOnError: false);
        var candidate = ClaudeDamnConfigStore.SanitizeAndValidate(uiCandidate, throwOnError: true);

        var baselineDisabled = new HashSet<string>(
            baseline.DisabledOptionalChecks ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var candidateDisabled = new HashSet<string>(
            candidate.DisabledOptionalChecks ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var disabledChanged = !baselineDisabled.SetEquals(candidateDisabled);

        return disk with
        {
            ProxyClientMode = !string.Equals(candidate.ProxyClientMode, baseline.ProxyClientMode, StringComparison.OrdinalIgnoreCase)
                ? candidate.ProxyClientMode
                : disk.ProxyClientMode,
            WebRtcPolicy = !string.Equals(candidate.WebRtcPolicy, baseline.WebRtcPolicy, StringComparison.OrdinalIgnoreCase)
                ? candidate.WebRtcPolicy
                : disk.WebRtcPolicy,
            ExpectedExitCountry = !string.Equals(candidate.ExpectedExitCountry, baseline.ExpectedExitCountry, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedExitCountry
                : disk.ExpectedExitCountry,
            ExpectedExitIp = !string.Equals(candidate.ExpectedExitIp, baseline.ExpectedExitIp, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedExitIp
                : disk.ExpectedExitIp,
            ExitIpAllowlistEnabled = candidate.ExitIpAllowlistEnabled != baseline.ExitIpAllowlistEnabled
                ? candidate.ExitIpAllowlistEnabled : disk.ExitIpAllowlistEnabled,
            ExitIpAllowlist = !(candidate.ExitIpAllowlist ?? []).SequenceEqual(baseline.ExitIpAllowlist ?? [])
                ? candidate.ExitIpAllowlist : disk.ExitIpAllowlist,
            GatewayToolPaths = !(candidate.GatewayToolPaths ?? []).SequenceEqual(baseline.GatewayToolPaths ?? [], StringComparer.OrdinalIgnoreCase)
                ? candidate.GatewayToolPaths : disk.GatewayToolPaths,
            GatewayTimezoneSyncEnabled = candidate.GatewayTimezoneSyncEnabled != baseline.GatewayTimezoneSyncEnabled
                ? candidate.GatewayTimezoneSyncEnabled : disk.GatewayTimezoneSyncEnabled,
            ExpectedLocale = !string.Equals(candidate.ExpectedLocale, baseline.ExpectedLocale, StringComparison.OrdinalIgnoreCase)
                ? candidate.ExpectedLocale
                : disk.ExpectedLocale,
            VpnAdapterPattern = !string.Equals(candidate.VpnAdapterPattern, baseline.VpnAdapterPattern, StringComparison.Ordinal)
                ? candidate.VpnAdapterPattern
                : disk.VpnAdapterPattern,
            FlClashController = !string.Equals(candidate.FlClashController, baseline.FlClashController, StringComparison.OrdinalIgnoreCase)
                ? candidate.FlClashController
                : disk.FlClashController,
            ClashFolder = !string.Equals(candidate.ClashFolder, baseline.ClashFolder, StringComparison.OrdinalIgnoreCase)
                ? candidate.ClashFolder : disk.ClashFolder,
            ClashProxyGroup = !string.Equals(candidate.ClashProxyGroup, baseline.ClashProxyGroup, StringComparison.Ordinal)
                ? candidate.ClashProxyGroup
                : disk.ClashProxyGroup,
            LightIntervalSeconds = candidate.LightIntervalSeconds != baseline.LightIntervalSeconds
                ? candidate.LightIntervalSeconds
                : disk.LightIntervalSeconds,
            FullIntervalMinutes = candidate.FullIntervalMinutes != baseline.FullIntervalMinutes
                ? candidate.FullIntervalMinutes
                : disk.FullIntervalMinutes,
            ClaudeDomains = !(candidate.ClaudeDomains ?? []).SequenceEqual(baseline.ClaudeDomains ?? [])
                ? candidate.ClaudeDomains
                : disk.ClaudeDomains,
            WfpStrictEnabled = candidate.WfpStrictEnabled != baseline.WfpStrictEnabled
                ? candidate.WfpStrictEnabled
                : disk.WfpStrictEnabled,
            WfpAllowLoopback = candidate.WfpAllowLoopback != baseline.WfpAllowLoopback
                ? candidate.WfpAllowLoopback
                : disk.WfpAllowLoopback,
            BlockGatewayAnalytics = candidate.BlockGatewayAnalytics != baseline.BlockGatewayAnalytics
                ? candidate.BlockGatewayAnalytics : disk.BlockGatewayAnalytics,
            DisableCliTelemetry = candidate.DisableCliTelemetry != baseline.DisableCliTelemetry
                ? candidate.DisableCliTelemetry : disk.DisableCliTelemetry,
            BlockDesktopTelemetry = candidate.BlockDesktopTelemetry != baseline.BlockDesktopTelemetry
                ? candidate.BlockDesktopTelemetry : disk.BlockDesktopTelemetry,
            TcpOnlyEnabled = candidate.TcpOnlyEnabled != baseline.TcpOnlyEnabled
                ? candidate.TcpOnlyEnabled
                : disk.TcpOnlyEnabled,
            ClaudeRoutingEnabled = candidate.ClaudeRoutingEnabled != baseline.ClaudeRoutingEnabled
                ? candidate.ClaudeRoutingEnabled : disk.ClaudeRoutingEnabled,
            RoutingGatewayPublicKey = (candidate.RoutingGatewayPublicKey ?? "") != (baseline.RoutingGatewayPublicKey ?? "")
                ? candidate.RoutingGatewayPublicKey : disk.RoutingGatewayPublicKey,
            AllowOptionalFailures = candidate.AllowOptionalFailures != baseline.AllowOptionalFailures
                ? candidate.AllowOptionalFailures
                : disk.AllowOptionalFailures,
            LoggingEnabled = candidate.LoggingEnabled != baseline.LoggingEnabled
                ? candidate.LoggingEnabled
                : disk.LoggingEnabled,
            DisabledOptionalChecks = disabledChanged
                ? candidate.DisabledOptionalChecks
                : disk.DisabledOptionalChecks,
            IpReputation = IpReputationChangedInUi(baseline.IpReputation, candidate.IpReputation)
                ? candidate.IpReputation
                : disk.IpReputation
        };
    }

    internal static string[]? ParseClaudeDomainsInput(string value)
    {
        var domains = value
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return domains.Length == 0 ? null : domains;
    }

    private static bool IpReputationChangedInUi(IpReputationConfig? baseline, IpReputationConfig? candidate)
    {
        if (baseline is null && candidate is null)
        {
            return false;
        }

        if (baseline is null || candidate is null)
        {
            return true;
        }

        return !string.Equals(baseline.Url, candidate.Url, StringComparison.Ordinal) ||
               !string.IsNullOrEmpty(candidate.Key) ||
               Math.Abs(baseline.Threshold - candidate.Threshold) > 1e-9 ||
               baseline.EffectiveCacheHours != candidate.EffectiveCacheHours ||
               baseline.CrossValidate != candidate.CrossValidate || baseline.QueryIsc != candidate.QueryIsc;
    }

    internal static async Task<(ClaudeDamnConfig SavedConfig, string TcpOnlyNotice)> SaveConfigWithTcpOnlyTransitionAsync(
        ClaudeDamnConfig previousConfig,
        ClaudeDamnConfig candidateConfig,
        ClaudeDamnConfigStore configStore,
        Func<string, Task<HelperCallResult>> sendHelperAsync)
    {
        var validated = ClaudeDamnConfigStore.SanitizeAndValidate(candidateConfig, throwOnError: true);

        if (previousConfig.TcpOnlyEnabled && !validated.TcpOnlyEnabled)
        {
            var disableRes = await sendHelperAsync("tcp-only-disable");
            if (!disableRes.Success)
            {
                throw new InvalidOperationException(
                    $"TCP-only 托管规则未确认清理，已保留启用状态（{disableRes.Detail}）；请启动或重连管理员助手后重试");
            }

            var disabledSaved = configStore.Save(validated, preserveExistingApiKeyIfEmpty: true);
            return (disabledSaved, "；TCP-only 规则已清理");
        }

        var saved = configStore.Save(validated, preserveExistingApiKeyIfEmpty: true);
        if (!previousConfig.TcpOnlyEnabled && saved.TcpOnlyEnabled)
        {
            var enableRes = await sendHelperAsync("tcp-only-enable");
            var notice = enableRes.Success
                ? "；TCP-only 规则已应用"
                : $"；TCP-only 未确认（{enableRes.Detail}）";
            return (saved, notice);
        }

        return (saved, string.Empty);
    }

    internal static bool MatchesTelemetryMode(this LiveRouteAudit audit, ClaudeDamnConfig config) =>
        audit.TelemetryEnabled == config.BlockDesktopTelemetry &&
        (audit.ControllerMode == "gateway") == config.IndependentGatewayEnabled &&
        (!config.IndependentGatewayEnabled || audit.AnalyticsEnabled == config.BlockGatewayAnalytics);

    internal static LiveRouteAudit? CurrentTelemetryAudit(ClaudeDamnReport? report)
    {
        var check = report?.Checks.FirstOrDefault(item => item.Id == ClaudeDamnCheckIds.LiveRoutes);
        if (check is null || check.IsCached || check.Evidence.GetValueOrDefault("stale") == "true")
            return null;
        return report?.Network.LiveRoutes;
    }

    internal static TimeSpan MonitorInterval(ClaudeDamnConfig config) =>
        TimeSpan.FromSeconds(config.ClaudeRoutingEnabled ? Math.Min(config.LightIntervalSeconds, 10) : config.LightIntervalSeconds);

    /// <summary>Text shown after a telemetry setting change is saved and re-checked.</summary>
    internal static (string Text, bool Verified) DescribeTelemetryResult(
        TelemetryChangePlan telemetry,
        ClashRuleFixResult? repair,
        ClaudeDamnConfig savedConfig,
        ClaudeDamnReport? fresh)
    {
        var audit = CurrentTelemetryAudit(fresh);
        if (savedConfig.IndependentGatewayEnabled)
        {
            var gateway = audit?.MatchesTelemetryMode(savedConfig) == true ? audit : null;
            return (gateway?.Summary ?? "未取得独立网关遥测结果，请执行完整检查。",
                gateway?.MatchesTelemetrySetting(savedConfig.BlockDesktopTelemetry) == true);
        }
        var verified = repair?.Success != false && audit?.MatchesTelemetrySetting(savedConfig.BlockDesktopTelemetry) == true &&
            (!telemetry.RepairVerge || audit.ControllerMode == (telemetry.Global ? "global" : "rule"));
        var result = verified
            ? telemetry.Global
                ? savedConfig.BlockDesktopTelemetry ? audit!.TelemetryState + "。" : "已关闭，已移除托管 DNS 配置。"
                : savedConfig.BlockDesktopTelemetry ? "已核验首条拒绝规则，本次未发现该域名的上报连接。" : "已关闭，当前规则列表中没有该域名的精确拒绝规则。"
            : repair is { Success: false } ? "规则更新失败。" + repair.Message + " 请在诊断工具中修复 Clash 置顶规则后复检。"
            : telemetry.Message.Length > 0 ? telemetry.Message
            : audit is { GlobalProxyConflict: true } or { ConnectVerified: false } ? audit.TelemetryState
            : audit?.RejectPresent == true && !savedConfig.BlockDesktopTelemetry ? "仍有该域名的拒绝规则，请检查代理配置中的自定义规则并复检。"
            : audit?.DesktopIngestCount > 0 && savedConfig.BlockDesktopTelemetry ? "仍有上报连接，请退出 Claude 后复检。"
            : "尚未核验遥测规则。请在首页点击「复检遥测」，若仍未生效，请在诊断工具中修复 Clash 置顶规则。";
        return (result, verified);
    }
}
