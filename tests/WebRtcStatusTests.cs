using ClaudeDamn.App;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

internal static class WebRtcStatusTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        const string exitIp = "203.0.113.10";
        const string otherIp = "198.51.100.99";
        const string exitIpv6 = "2001:db8::10";
        const string lookupError = "STUN host lookup received error.";
        var config = new ClaudeDamnConfig(ExpectedExitIp: exitIp, ExpectedExitCountry: "US");
        var servers = new[]
        {
            (Host: "stun.cloudflare.com", Port: 3478),
            (Host: "stun.l.google.com", Port: 19302),
            (Host: "stun.miwifi.com", Port: 3478),
            (Host: "stun.chat.bilibili.com", Port: 3478)
        };
        var nativeResults = servers.Select(server =>
            new StunResult(server.Host, server.Port, "ok", exitIp, "IPv4 收到 STUN 映射地址")).ToArray();
        var errors = servers.Select(server =>
            new WebRtcIceError($"stun:{server.Host}:{server.Port}", 701, lookupError)).ToArray();
        var browser = new WebRtcBrowserResult(
            true,
            "complete",
            true,
            new[]
            {
                new WebRtcCandidate("probe.local", "mdns", "mDNS"),
                new WebRtcCandidate(exitIp, "public", "IPv4")
            },
            "ICE 候选收集完成",
            Errors: errors);
        var network = await new ExtendedFakeProbe().CaptureNetworkAsync(
            config, Array.Empty<ProcessInfo>(), true, CancellationToken.None);
        network = network with
        {
            StunResults = nativeResults,
            Observations = new Dictionary<string, CollectionObservation>(network.Observations!)
            {
                [ClaudeDamnCheckIds.TcpOnlyPolicy] = new(true, DateTimeOffset.UtcNow),
                [ClaudeDamnCheckIds.WebRtc] = new(true, DateTimeOffset.UtcNow)
            }
        };

        var protectedConfig = config with { TcpOnlyEnabled = true };
        var timeoutReport = await EvaluateAsync(network with
        {
            TcpOnlyState = "active",
            StunResults = nativeResults.Select(r => r with
            {
                Status = "unknown", Address = "", Detail = "IPv4 STUN 超时"
            }).ToArray()
        }, browser with
        {
            Complete = false, Status = "incomplete", Detail = "ICE 候选收集在超时前未完成",
            Candidates = [browser.Candidates[0]], Errors = []
        }, protectedConfig);
        var monitor = new MonitorSnapshot(timeoutReport, protectedConfig);
        var webRow = monitor.Rows.Single(row => row.Check.Id == ClaudeDamnCheckIds.WebRtc);
        Assert(monitor.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy) == ("规则已核验", "StatusOkBrush") &&
               monitor.ProtectionStatus(ClaudeDamnCheckIds.WebRtc) == ("未验证", "StatusUnknownBrush") &&
               webRow.Value == "STUN 0/4" && monitor.WebRtcSummary.Contains("全部超时") &&
               monitor.WebRtcSummary.Contains("ICE 超时") && monitor.WebRtcSummary.Contains("公网候选 0") &&
               !UiPresentationState.FormatCheckEvidence(webRow.Check).Contains("UDP 阻断"),
            "Claude UDP 规则已核验时，STUN 和 ICE 超时仍应单独显示未验证", failures);
        Assert(monitor.WebRtcSummary.Contains("UDP 转发") && webRow.Check.Detail.Contains("超时无法证明安全"),
            "原生超时应给出下一步检查，不应把 TCP-only 当作 WebRTC 通过", failures);
        var rejectConfig = protectedConfig with { WebRtcPolicy = WebRtcPolicies.Reject };
        var invalid = await EvaluateAsync(network with
        {
            ClashRulesLoaded = true,
            StunResults = [new StunResult("stun.test", 3478, "unknown", "", "IPv4 响应未包含有效映射地址")]
        }, browser with { Errors = [], Candidates = [] }, rejectConfig);
        Assert(invalid.Checks.Any(c => c.Id == ClaudeDamnCheckIds.WebRtc && c.Status == CheckStatus.Unknown &&
            c.Detail.Contains("响应无效")), "错误 STUN 报文不能当成已按规则拒绝", failures);
        var failedIce = await EvaluateAsync(timeoutReport.Network with { ClashRulesLoaded = true },
            browser with { Candidates = [] }, rejectConfig);
        Assert(failedIce.Checks.Any(c => c.Id == ClaudeDamnCheckIds.WebRtc && c.Status == CheckStatus.Unknown &&
            c.Detail.Contains("701 主机解析失败")), "ICE 解析失败必须和正常拒绝区分", failures);
        var staleWeb = new MonitorSnapshot(EvidenceFreshness.AfterSingleCheckFailure(
            timeoutReport, ClaudeDamnCheckIds.WebRtc, 5000, true), protectedConfig);
        Assert(!staleWeb.HasWebRtcData && staleWeb.ProtectionStatus(ClaudeDamnCheckIds.WebRtc).Text == "已过期" &&
               staleWeb.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy).Text == "规则已核验",
            "WebRTC 过期应隐藏旧候选，保留独立核验的 UDP 规则状态", failures);
        var staleUdp = new MonitorSnapshot(EvidenceFreshness.AfterSingleCheckFailure(
            timeoutReport, ClaudeDamnCheckIds.TcpOnlyPolicy, 5000, true), protectedConfig);
        Assert(staleUdp.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy).Text == "已过期" &&
               staleUdp.WebRtcSummary == monitor.WebRtcSummary,
            "UDP 核验过期不得继续显示已核验或影响 WebRTC 读数", failures);

        var cases = new (string Name, NetworkSnapshot Network, WebRtcBrowserResult Browser, CheckStatus Status)[]
        {
            ("完整 ICE 与原生 STUN 均匹配出口时，701 解析错误仅警告", network, browser, CheckStatus.Warn),
            ("没有 ICE 错误时仍通过", network, browser with { Errors = null }, CheckStatus.Ok),
            ("不支持 WebRTC 时仍未验证", network, browser with { Supported = false }, CheckStatus.Unknown),
            ("ICE 未完成时仍未验证", network, browser with { Complete = false }, CheckStatus.Unknown),
            ("ICE 状态不完整时仍未验证", network, browser with { Status = "incomplete" }, CheckStatus.Unknown),
            ("缺少 HTTP 出口基准时仍未验证", network with { ExitIp = string.Empty }, browser, CheckStatus.Unknown),
            ("原生 STUN 为空时仍未验证", network with { StunResults = Array.Empty<StunResult>() }, browser, CheckStatus.Unknown),
            ("原生 STUN 全部超时时仍未验证", network with
            {
                StunResults = nativeResults.Select(result => result with
                {
                    Status = "unknown", Address = string.Empty, Detail = "IPv4 STUN 超时"
                }).ToArray()
            }, browser, CheckStatus.Unknown),
            ("原生 STUN 部分超时时仍未验证", network with
            {
                StunResults = nativeResults.Select((result, index) => index == 0
                    ? result with { Status = "unknown", Address = string.Empty, Detail = "IPv4 STUN 超时" }
                    : result).ToArray()
            }, browser, CheckStatus.Unknown),
            ("原生 STUN 成功但缺地址时仍未验证", network with
            {
                StunResults = nativeResults.Select((result, index) => index == 0
                    ? result with { Address = string.Empty }
                    : result).ToArray()
            }, browser, CheckStatus.Unknown),
            ("只有 mDNS 候选时仍未验证", network, browser with
            {
                Candidates = new[] { new WebRtcCandidate("probe.local", "mdns", "mDNS") }
            }, CheckStatus.Unknown),
            ("其他 ICE 错误码仍未验证", network, browser with
            {
                Errors = new[] { errors[0] with { Code = 500 } }
            }, CheckStatus.Unknown),
            ("其他 701 错误仍未验证", network, browser with
            {
                Errors = new[] { errors[0] with { Text = "STUN server could not be reached" } }
            }, CheckStatus.Unknown),
            ("混合 ICE 错误仍未验证", network, browser with
            {
                Errors = errors.Append(errors[0] with { Code = 500 }).ToArray()
            }, CheckStatus.Unknown),
            ("错误对应的 STUN 服务未经原生验证时仍未验证", network, browser with
            {
                Errors = new[] { errors[0] with { Url = "stun:unverified.example:3478" } }
            }, CheckStatus.Unknown),
            ("原生 STUN 出口不一致优先判泄漏", network with
            {
                StunResults = nativeResults.Select((result, index) => index == 0
                    ? result with { Address = otherIp }
                    : result).ToArray()
            }, browser, CheckStatus.Fail),
            ("浏览器 IPv4 出口不一致优先判泄漏", network, browser with
            {
                Candidates = browser.Candidates.Append(new WebRtcCandidate(otherIp, "public", "IPv4")).ToArray()
            }, CheckStatus.Fail),
            ("浏览器 IPv6 出口不一致优先判泄漏", network, browser with
            {
                Candidates = browser.Candidates.Append(new WebRtcCandidate("2001:db8::99", "public", "IPv6")).ToArray()
            }, CheckStatus.Fail),
            ("IPv6 候选与原生 STUN 均匹配出口时也保留解析告警", network with
            {
                HasIpv6 = true,
                ExitIpv6 = exitIpv6,
                ExitIpv6Country = "US",
                StunResults = nativeResults.Select(result => result with { Address = exitIpv6 }).ToArray()
            }, browser with
            {
                Candidates = new[] { new WebRtcCandidate(exitIpv6, "public", "IPv6") }
            }, CheckStatus.Warn)
        };

        foreach (var testCase in cases)
        {
            var report = await EvaluateAsync(testCase.Network, testCase.Browser, config);
            var check = report.Checks.Single(result => result.Id == ClaudeDamnCheckIds.WebRtc);
            Assert(check.Status == testCase.Status, testCase.Name, failures);
            if (testCase.Status == CheckStatus.Warn)
            {
                Assert(!check.Blocking && check.Passed, testCase.Name + "，警告不得充当阻断失败", failures);
                Assert(!report.BlockingFailures.Any(result => result.Id == ClaudeDamnCheckIds.WebRtc),
                    testCase.Name + "，报告不得将其列为阻断失败", failures);
                Assert(check.Detail.Contains("出口一致", StringComparison.Ordinal) &&
                       check.Detail.Contains("解析告警", StringComparison.Ordinal),
                    testCase.Name + "，详情必须说明已验证部分和剩余告警", failures);
                foreach (var error in errors)
                {
                    Assert(check.Detail.Contains(error.Url, StringComparison.Ordinal),
                        testCase.Name + "，必须保留每个 STUN 服务的错误证据", failures);
                }
                var evidence = UiPresentationState.FormatCheckEvidence(check);
                Assert(evidence.Contains("警告", StringComparison.Ordinal) &&
                       evidence.Contains("非阻断项", StringComparison.Ordinal) &&
                       evidence.Contains("code=701", StringComparison.Ordinal) &&
                       evidence.Contains(lookupError, StringComparison.Ordinal),
                    testCase.Name + "，界面必须保留警告状态与原始错误", failures);
                Assert(ProtectionPolicyEvaluator.EvaluateLaunchGate(report, false, false).Allowed,
                    testCase.Name + "，健康环境不应被解析告警阻止启动", failures);
                Assert(report.CanRecover, testCase.Name + "，健康环境应允许显式恢复", failures);
            }
            else if (testCase.Status == CheckStatus.Fail)
            {
                var failed = new MonitorSnapshot(report, config);
                Assert(failed.ProtectionStatus(ClaudeDamnCheckIds.WebRtc) == ("确认泄露", "StatusErrorBrush") &&
                       failed.ProtectionStatus(ClaudeDamnCheckIds.TcpOnlyPolicy).Text == "未开启",
                    "UDP 防护关闭时仍应独立显示确认泄露", failures);
                var optionalReport = await EvaluateAsync(
                    testCase.Network, testCase.Browser, config with { AllowOptionalFailures = true });
                Assert(check.Blocking && report.HasConfirmedWebRtcLeak &&
                       !ProtectionPolicyEvaluator.EvaluateLaunchGate(report, false, true).Allowed &&
                       optionalReport.HasConfirmedWebRtcLeak,
                    testCase.Name + "，忽略设置和非关键降级均不得放行真实泄漏", failures);
            }
        }

        var egressMismatch = await EvaluateAsync(network, browser, config with { ExpectedExitIp = otherIp });
        Assert(egressMismatch.Checks.Single(check => check.Id == ClaudeDamnCheckIds.WebRtc).Status == CheckStatus.Warn &&
               !ProtectionPolicyEvaluator.EvaluateLaunchGate(egressMismatch, false, false).Allowed &&
               egressMismatch.BlockingFailures.Any(check => check.Id == ClaudeDamnCheckIds.EgressIp),
            "WebRTC 解析告警不得绕过独立的期望出口检查", failures);
        await VerifyGatewayAsync(failures);
    }

    // Independent mode never probes STUN/ICE: the WFP readback decides.
    private static async Task VerifyGatewayAsync(ICollection<string> failures)
    {
        const string id = ClaudeDamnCheckIds.WebRtc;
        var now = new FakeClock().UtcNow;
        var policy = new CollectionObservation(true, now.AddSeconds(-2));
        var observations = new Dictionary<string, CollectionObservation>
        {
            [ClaudeDamnCheckIds.ActiveConnections] = policy, [ClaudeDamnCheckIds.WfpPolicy] = policy, [id] = policy
        };
        var config = new ClaudeDamnConfig(IndependentGatewayEnabled: true, WfpStrictEnabled: true);
        var active = new NetworkSnapshot("", "", "127.0.0.1", "", "1.1.1.1", "US", "", "", [], [], [],
            false, new Dictionary<string, string>(), FirewallPolicyEffective: true, WfpPolicyState: "active",
            TcpEndpoints: [], Observations: observations,
            IndependentGateway: new(true, "ok", "1.1.1.1", "US", Guid.NewGuid(), CheckedAt: now));
        // A browser result that would count as a leak if this mode ever used it.
        var foreign = new WebRtcBrowserResult(true, "complete", true,
            [new WebRtcCandidate("198.51.100.99", "public", "IPv4")], "synthetic");
        CheckResult Web(ClaudeDamnReport report) => report.Checks.Single(check => check.Id == id);

        foreach (var tcpOnly in new[] { false, true })
        {
            var current = config with { TcpOnlyEnabled = tcpOnly };
            var report = await EvaluateAsync(active with { TcpOnlyState = tcpOnly ? "active" : "off" }, foreign, current);
            var monitor = new MonitorSnapshot(report, current);
            var row = monitor.Rows.Single(item => item.Check.Id == id);
            Assert(row.Check is { Status: CheckStatus.Ok, Blocking: false } && row.Check.ObservedAt == policy.ObservedAt &&
                   row.Value == "已阻断" && monitor.ProtectionStatus(id) == ("已由网关阻断", "StatusOkBrush"),
                "独立网关规则核验通过后，WebRTC 应显示已由网关阻断", failures);
            Assert(monitor.WebRtcSummary.Contains("仅核验规则") && monitor.WebRtcSummary.Contains("不包括外部浏览器") &&
                   !monitor.HasWebRtcData && !row.Check.Evidence.ContainsKey("udp_ice") &&
                   MonitorSnapshot.Metrics(monitor).Single(metric => metric.Title == "STUN 可达率").Caption == "网关模式不探测",
                "按规则判断时应写明核验范围，不显示未运行的 STUN 和 ICE 读数", failures);
            Assert(ChecksComposer.Detail(monitor, report, current, id)!.Facts.Any(fact => fact.Value.Contains("WFP")),
                "WebRTC 详情应写明核验来源", failures);
            var stale = new MonitorSnapshot(EvidenceFreshness.AfterSingleCheckFailure(
                report, ClaudeDamnCheckIds.WfpPolicy, 5000, true), current);
            Assert(stale.ProtectionStatus(id).Text == "已过期" && stale.WebRtcSummary.Contains("请复检"),
                "WFP 复检失败后，依赖它的 WebRTC 结果应一并过期", failures);
        }

        foreach (var (sample, reason) in new[]
        {
            (active with { HelperAlive = false }, "管理员助手离线"),
            (active with { WfpPolicyState = "stale" }, "WFP 出站锁未生效"),
            (active with { IndependentGateway = null }, "独立网关未就绪"),
            (active with { IndependentGateway = active.IndependentGateway! with { CheckedAt = now.AddSeconds(-46) } }, "独立网关未就绪"),
            (active with { Observations = new Dictionary<string, CollectionObservation>(observations)
                { [ClaudeDamnCheckIds.WfpPolicy] = policy with { ObservedAt = now.AddSeconds(-46) } } }, "已过期"),
            (active with { FirewallPolicyEffective = false }, "防火墙规则核验结果")
        })
        {
            var report = await EvaluateAsync(sample, foreign, config);
            var check = Web(report);
            Assert(check is { Status: CheckStatus.Unknown, Blocking: false } && check.Detail.Contains(reason) &&
                   !check.Detail.Contains("STUN") && check.Evidence["next_step"].Contains("WFP") &&
                   new MonitorSnapshot(report, config).WebRtcSummary == check.Detail,
                $"规则未核验时 WebRTC 应保持未验证并说明原因：{reason}", failures);
        }

        var disabled = config with { DisabledOptionalChecks = [id] };
        Assert(Web(await EvaluateAsync(active, foreign, disabled)).Status == CheckStatus.Skip,
            "独立网关模式也应遵守 WebRTC 检查开关", failures);
    }

    private static Task<ClaudeDamnReport> EvaluateAsync(
        NetworkSnapshot network,
        WebRtcBrowserResult browser,
        ClaudeDamnConfig config) =>
        new ClaudeDamnCheckEngine(new SnapshotProbe(network), new FakeInspector(),
            new FakeBrowserProbe(browser), new FakeClock()).RunAsync(config, true, CancellationToken.None);

    private static void Assert(bool condition, string message, ICollection<string> failures)
    {
        if (!condition)
        {
            failures.Add(message);
        }
    }

    private sealed class SnapshotProbe(NetworkSnapshot network) : IEnvironmentProbe
    {
        public Task<NetworkSnapshot> CaptureNetworkAsync(
            ClaudeDamnConfig config,
            IReadOnlyList<ProcessInfo> protectedProcesses,
            bool full,
            CancellationToken cancellationToken) => Task.FromResult(network);
    }
}
