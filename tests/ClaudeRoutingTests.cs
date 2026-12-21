using System.Text.Json;
using System.Security.Cryptography;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using ClaudeDamn.Core;
using ClaudeDamn.App;

internal static class ClaudeRoutingTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void MeasureSimulation()
    {
        var config = new ClaudeDamnConfig(ClaudeDomains: ["*.files.example", "login.example"], ClashProxyGroup: "team");
        var input = JsonSerializer.Serialize(new
        {
            mode = "rule",
            rules = Enumerable.Range(0, 250).Select(index => new { type = "Domain", payload = $"host{index}.example", proxy = "team" })
                .Append(new { type = "Match", payload = "", proxy = "team" }),
            proxies = new { team = new { type = "WireGuard" } }
        });
        for (var warmup = 0; warmup < 20; warmup++) RoutingPresentation.Simulate(config, input);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var samples = new double[1000];
        var initial = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < samples.Length; index++)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var actual = RoutingPresentation.Simulate(config, input);
            samples[index] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(actual.Length > 0 && actual.All(row => row.Status == CheckStatus.Ok), "L 离线模拟结果一致");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - initial;
        Array.Sort(samples);
        process.Refresh();
        Console.WriteLine($"离线模拟 {samples.Length} 轮 · 251 条规则 · 中位 {samples[499]:F3} ms · P95 {samples[949]:F3} ms");
        Console.WriteLine($"CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds:F0} ms · 每轮分配 {allocated / samples.Length} B · 进程工作集 {process.WorkingSet64 / 1048576d:F1} MiB");
    }

    internal static async Task RunAsync()
    {
        var config = new ClaudeDamnConfig(ClaudeDomains: new[] { "Extra.Example.", "extra.example" }, ClashProxyGroup: "team");
        var targets = ClaudeDomainCatalog.Targets(config);
        Require(ClaudeDomainCatalog.Suffixes.All(targets.Contains) && ClaudeDomainCatalog.ProbeHosts.All(targets.Contains) &&
            targets.Count(host => host == "extra.example") == 1, "A 自定义域名合并");
        Require(ClaudeDomainCatalog.BelongsTo("a.b.claude.ai", "claude.ai") &&
            !ClaudeDomainCatalog.BelongsTo("fakeclaude.ai", "claude.ai") &&
            !ClaudeDomainCatalog.BelongsTo("claude.ai.example.org", "claude.ai"), "A 标签边界");
        using var groups = JsonDocument.Parse("""
            {"team":{"type":"Selector","all":["node"],"now":"node"},"node":{"type":"WireGuard"},
             "GLOBAL":{"type":"Selector","all":["DIRECT"],"now":"DIRECT"},
             "auto":{"type":"Fallback","all":["team","DIRECT"],"now":"team"},
             "empty":{"type":"Selector","all":[],"emptyFallback":"COMPATIBLE"},
             "loop":{"type":"Selector","all":["loop"],"now":"loop"}}
            """);
        var rules = ClaudeDomainCatalog.Suffixes.Select(domain => new ClashRuleEntry("DomainSuffix", domain, "team")).ToArray();
        ClaudeRouteRow[] Inspect(params ClashRuleEntry[] first) =>
            ClaudeRouting.Inspect(config, "rule", first.Concat(rules).ToArray(), groups.RootElement);
        var rows = Inspect(new ClashRuleEntry("Domain", "new.CLAUDE.ai.", "DIRECT"));
        Require(rows.Single(row => row.Domain == "new.claude.ai").Status == CheckStatus.Fail &&
            rows.Single(row => row.Domain == "api.anthropic.com").Node == "node" &&
            rows.Single(row => row.Domain == "extra.example").Status == CheckStatus.Unknown, "A 子域优先级");
        Require(Inspect(new ClashRuleEntry("Domain", "claude.ai", "other")).First().Status == CheckStatus.Fail,
            "A 错误代理组");
        Require(Inspect(new ClashRuleEntry("RuleSet", "unknown", "team")).All(row => row.Status == CheckStatus.Unknown),
            "A 不支持规则不能跳过");
        Require(ClaudeRouting.Inspect(config, "global", rules, groups.RootElement).All(row => row.Status == CheckStatus.Fail),
            "A 全局组选中直连");
        Require(ClaudeRouting.Inspect(config, "unknown", rules, default).All(row => row.Status == CheckStatus.Unknown),
            "A 无控制器");
        foreach (var (name, status) in new[] { ("auto", CheckStatus.Fail), ("empty", CheckStatus.Fail), ("loop", CheckStatus.Unknown) })
            Require(ClaudeRouting.Inspect(config with { ClashProxyGroup = name }, "rule",
                new[] { new ClashRuleEntry("Match", "", name) }, groups.RootElement).All(row => row.Status == status),
                "A 回退或循环 " + name);
        await VerifyEgressAsync();
        await VerifyChangesAsync();
        await VerifySettingsAsync();
        await VerifySimulationAsync();
        VerifyCatalog();
        await VerifyAcceptanceAsync();
        await VerifyHistoryAsync();
    }

    private sealed class HistoryClock : IClaudeDamnClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow.AddDays(-31);
    }

    private static async Task VerifyHistoryAsync()
    {
        var folder = Directory.CreateTempSubdirectory("claude-damn-history-");
        try
        {
            var clock = new HistoryClock();
            var logger = new ClaudeDamnLogger(Path.Combine(folder.FullName, "test.log"));
            var history = new NetworkHistory(logger, clock);
            history.Record(NetworkEventKind.Resume, true);
            clock.UtcNow = clock.UtcNow.AddDays(10);
            history.Record(NetworkEventKind.Address, true);
            clock.UtcNow = clock.UtcNow.AddDays(18);
            history.Record(NetworkEventKind.Blocked, true);
            clock.UtcNow = clock.UtcNow.AddDays(3);
            history.Record(NetworkEventKind.Recovered, true);
            await history.FlushAsync();
            var path = logger.LogPath + ".network";
            var before = File.ReadAllText(path);
            history.Record(NetworkEventKind.Route, false);
            await history.FlushAsync();
            Require(!before.Contains("Resume") && File.ReadAllText(path) == before, "K 过期清理与禁止落盘");
            File.AppendAllText(path, "bad|private.example\n" + clock.UtcNow.ToString("O") + "|10.0.0.1\n");
            var reloaded = new NetworkHistory(logger, clock);
            Require(reloaded.Recent(1).Count == 1 && reloaded.Recent(7).Count == 2 &&
                reloaded.Recent(30).Count == 3 && reloaded.Recent(30).First().Kind == NetworkEventKind.Recovered,
                "K 重载、损坏记录过滤与三个时间范围");
            var unavailable = new NetworkHistory(new ClaudeDamnLogger(Path.Combine(path, "conflict")), clock);
            unavailable.Record(NetworkEventKind.Route, true);
            await unavailable.FlushAsync();
            Require(unavailable.StorageUnavailable && unavailable.Recent(1).Count == 1, "K 存储故障保留内存");
            var burstLogger = new ClaudeDamnLogger(Path.Combine(folder.FullName, "burst.log"));
            var burst = new NetworkHistory(burstLogger, clock);
            for (var index = 0; index < 4100; index++)
                burst.Record(NetworkEventKind.Route, true);
            burst.Record(NetworkEventKind.Blocked, true);
            burst.Record(NetworkEventKind.Recovered, false);
            await burst.FlushAsync();
            var retained = new NetworkHistory(burstLogger, clock).Recent(1);
            Require(retained.Count == 4096 && retained[0].Kind == NetworkEventKind.Blocked &&
                retained.Skip(1).All(item => item.Kind == NetworkEventKind.Route), "K 连续写入保留最新事件且停用后不落盘");
            var output = new StringWriter();
            Require(await ClaudeDamnCliRunner.RunAsync(["network-history", "7"], new ClaudeDamnCliContext
                { Logger = logger, Out = output }) == 0 && output.ToString().Contains("已触发阻断"), "K CLI 历史");
            var store = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            var initial = store.CaptureFingerprint();
            Require(store.IsCurrent(initial), "G 首次运行允许使用默认设置");
            var old = new ClaudeDamnConfig(ClaudeDomains: ["old.example"], IpReputation:
                new IpReputationConfig("https://reputation.example", "sensitive-key", 20, 1));
            store.Save(old);
            var newer = old with { ClaudeDomains = ["new.example"] };
            store.Save(newer);
            var previousSnapshot = File.ReadAllText(store.ConfigPath + ".previous");
            store.Save(newer);
            store.Save(newer with { IpReputation = newer.IpReputation! with { Key = "rotated-key" } });
            Require(File.ReadAllText(store.ConfigPath + ".previous") == previousSnapshot, "K 相同设置不重复覆盖旧快照");
            var fingerprint = store.CaptureFingerprint();
            Require(!store.IsCurrent(initial) && store.IsCurrent(fingerprint) &&
                store.LoadPrevious().ClaudeDomains!.Single() == "old.example" &&
                !File.ReadAllText(store.ConfigPath + ".previous").Contains("sensitive-key") &&
                store.CaptureFingerprint() == fingerprint, "K 回退草稿不改配置，不保存 API 密钥");
            foreach (var malformed in new[] { "", "null", "{", new string(' ', 65537) })
            {
                File.WriteAllText(store.ConfigPath, malformed);
                store.Load(out var invalid);
                Require(!store.IsCurrent(invalid) && !store.IsCurrent(fingerprint) &&
                    !store.TryReloadIfChanged(ref fingerprint, out _), "G 损坏设置不能放行或替换运行时配置");
            }
            var archive = Path.Combine(folder.FullName, "report.zip");
            DiagnosticsExporter.ExportZip(archive, old, new(false, "", null, null), null, logger);
            using var zip = ZipFile.OpenRead(archive);
            using var reader = new StreamReader(zip.GetEntry("network-events.log")!.Open());
            var data = reader.ReadToEnd();
            Require(data.Contains("Blocked") && !data.Contains("private.example") && !data.Contains("10.0.0.1"),
                "K 诊断仅导出结构化事件");
            var muted = Path.Combine(folder.FullName, "muted.zip");
            DiagnosticsExporter.ExportZip(muted, old with { LoggingEnabled = false }, new(false, "", null, null), null, logger);
            using var mutedZip = ZipFile.OpenRead(muted);
            Require(mutedZip.GetEntry("network-events.log")?.Length == 0, "K 关闭日志后不导出过往网络事件");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static async Task VerifyAcceptanceAsync()
    {
        var start = DateTimeOffset.UtcNow;
        var attempts = RoutingAcceptance.Scenarios.Select(scenario => new RoutingAcceptance.Attempt(
            Guid.NewGuid().ToString("N"), scenario, scenario is "ipv6" or "udp" ? "blocked" : "A", start, start.AddSeconds(5))).ToArray();
        var events = new List<RoutingAcceptance.Observation>();
        foreach (var attempt in attempts)
        {
            events.Add(new(attempt.Id, "client", "attempt", start));
            events.Add(new(attempt.Id, "gateway", attempt.Expected, start));
            if (attempt.Expected == "A") events.Add(new(attempt.Id, "receiver", "A", start));
        }
        var run = new RoutingAcceptance.Run(true, true, true, true, true, true, attempts, events.ToArray());
        var folder = Directory.CreateTempSubdirectory("acceptance-");
        try
        {
            var path = Path.Combine(folder.FullName, "test.json");
            var output = new StringWriter();
            var context = new ClaudeDamnCliContext { Out = output };
            async Task<int> Evaluate(RoutingAcceptance.Run sample)
            {
                File.WriteAllText(path, JsonSerializer.Serialize(sample));
                return await ClaudeDamnCliRunner.RunAsync(["routing-acceptance", path], context);
            }
            Require(await Evaluate(run) == 0 && await Evaluate(run with { AlternateComplete = false }) == 2 &&
                await Evaluate(run with { Observations = events.Skip(1).ToArray() }) == 2 &&
                await Evaluate(run with { Attempts = attempts.Skip(1).ToArray() }) == 2 &&
                await Evaluate(run with { Observations = [.. events, new(attempts[0].Id, "receiver", "A", start.AddMinutes(1))] }) == 2,
                "J 完整、缺证与越界");
            Require(await Evaluate(run with { Observations = [.. events, new("", "alternate", "B", start)] }) == 1 &&
                await Evaluate(run with { Attempts = null!, Observations = [new("", "receiver", "B", start)] }) == 1 &&
                await Evaluate(run with { Observations = [.. events, new("unmatched", "alternate", "B", start)] }) == 1 &&
                await Evaluate(run with { Observations = [.. events, new(attempts[0].Id, "receiver", "B", start)] }) == 1 &&
                !output.ToString().Contains(attempts[0].Id), "J 冲突优先且不输出标识");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static void VerifyCatalog()
    {
        var config = ClaudeDamnConfigStore.SanitizeAndValidate(new ClaudeDamnConfig(ClaudeDomains:
            ["Extra.Example.", "extra.example", "*.Files.Example", "claude.ai", "bücher.example"]), true);
        var catalog = ClaudeDomainCatalog.Rules(config);
        Require(config.EffectiveClaudeDomains.Count == ClaudeDomainCatalog.ProbeHosts.Count + 2 &&
            config.EffectiveClaudeDomains.Contains("xn--bcher-kva.example") &&
            !config.EffectiveClaudeDomains.Contains("files.example") &&
            catalog.Count == ClashInspector.PinnedDomains.Count + 3, "F 规范化与后缀免探测");
        var strict = new ClaudeDamnConfig(ClaudeRoutingEnabled: true);
        var expanded = ClaudeDomainCatalog.Rules(strict);
        Require(expanded.Count(rule => rule.IsSuffix) == 16 && expanded.Count(rule => !rule.IsSuffix) == 8 &&
            ClaudeDomainCatalog.Rules(new ClaudeDamnConfig()).Count == 13 &&
            strict.EffectiveClaudeDomains.SequenceEqual(ClaudeDomainCatalog.ProbeHosts) &&
            ClaudeDomainCatalog.Targets(strict).Contains("bridge.claudeusercontent.com") &&
            !expanded.Any(rule => rule.Matches("other.googleapis.com") || rule.Matches("child.cdn.jsdelivr.net")),
            "F 扩展清单只匹配指定共享资源，不改变基础置顶或主动探测");
        var extraRoutes = RoutingPresentation.Simulate(new ClaudeDamnConfig(), """
            {"mode":"rule","rules":[{"type":"Domain","payload":"x.livepreview.claude.app","proxy":"DIRECT"},
              {"type":"Domain","payload":"widget.claudemcpcontent.com","proxy":"DIRECT"},
              {"type":"DomainSuffix","payload":"hcaptcha.com","proxy":"DIRECT"},
              {"type":"Domain","payload":"fonts.gstatic.com","proxy":"DIRECT"},
              {"type":"Domain","payload":"other.googleapis.com","proxy":"DIRECT"},
              {"type":"Match","proxy":"team"}],"proxies":{"team":{"type":"WireGuard"}}}
            """);
        Require(extraRoutes.Where(row => row.Status == CheckStatus.Fail).Select(row => row.Domain).ToHashSet()
            .SetEquals(["x.livepreview.claude.app", "widget.claudemcpcontent.com", "hcaptcha.com", "fonts.gstatic.com"]),
            "F 未启用严格模式也可预检动态子域和共享主机冲突");
        var nested = RoutingPresentation.Simulate(strict, """
            {"mode":"rule","rules":[{"type":"Domain","payload":"livepreview.claude.app","proxy":"team"},
              {"type":"DomainSuffix","payload":"livepreview.claude.app","proxy":"DIRECT"},
              {"type":"Match","proxy":"team"}],"proxies":{"team":{"type":"WireGuard"}}}
            """);
        Require(nested.Single(row => row.Domain == "livepreview.claude.app") is
            { Status: CheckStatus.Fail, Policy: "DIRECT" }, "F 精确主机不能遮蔽同名后缀子域直连");
        foreach (var invalid in new[] { "https://bad.example", "*.bad.*", "*.*.bad.example", "127.0.0.1" })
        {
            try
            {
                ClaudeDamnConfigStore.SanitizeAndValidate(config with { ClaudeDomains = [invalid] }, true);
                throw new InvalidOperationException("F 应拒绝非法输入");
            }
            catch (ArgumentException) { }
        }
        var generated = catalog.Select(entry => new ClashRuleEntry(entry.Type, entry.Host, "team"))
            .Concat(ClashInspector.PinnedPorts.Select(port => new ClashRuleEntry("DstPort", port, "team"))).ToArray();
        Require(ClashInspector.ArePinnedRulesLoaded(generated, domainRules: catalog) &&
            !ClashInspector.ArePinnedRulesLoaded(generated.Skip(1).ToArray(), domainRules: catalog), "F 动态核对");
        var result = RoutingPresentation.Simulate(config, """
            {"mode":"rule","rules":[{"type":"Domain","payload":"login.files.example","proxy":"DIRECT"},
              {"type":"Domain","payload":"files.example","proxy":"team"},{"type":"Match","proxy":"team"}],
              "proxies":{"team":{"type":"WireGuard"}}}
            """);
        Require(result.Single(row => row.Domain == "login.files.example").Status == CheckStatus.Fail &&
            result.Single(row => row.Domain == "files.example").Status == CheckStatus.Unknown, "F 后缀单项冲突");
        var folder = Directory.CreateTempSubdirectory("claude-damn-catalog-");
        try
        {
            ClashRuleFixResult Repair(ClaudeDamnConfig candidate) => ClashInspector.WriteClashVergePinnedRules(
                "team", WebRtcPolicies.Proxy, folder.FullName, ClaudeDomainCatalog.Rules(candidate));
            var path = Path.Combine(folder.FullName, "profiles", "Script.js");
            Require(Repair(config).Changed && !Repair(config).Changed, "F 二次修复幂等");
            var script = File.ReadAllText(path);
            Require(script.Contains("DOMAIN-SUFFIX,files.example,team") && script.Contains("DOMAIN,extra.example,team") &&
                Repair(new ClaudeDamnConfig()).Changed && !File.ReadAllText(path).Contains("extra.example"), "F 添加和移除");
            Require(Repair(strict).Changed && !Repair(strict).Changed &&
                File.ReadAllText(path).Contains("DOMAIN-SUFFIX,claudemcpcontent.com,team") &&
                File.ReadAllText(path).Contains("DOMAIN,cdn.jsdelivr.net,team"), "F 严格模式生成动态后缀和精确资源规则");
            var merge = Path.Combine(folder.FullName, "profiles", "Merge.yaml");
            File.WriteAllText(merge, "prepend-rules:\n  - DOMAIN-SUFFIX,claude.ai,GLOBAL\n  - DOMAIN-SUFFIX,claude.app,manual\n");
            Require(ClashInspector.CleanupLegacyMergeRules(folder.FullName).Success &&
                File.ReadAllText(merge).Contains("claude.app,manual"), "F 遗留清理保留新增后缀的手工规则");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static async Task VerifySimulationAsync()
    {
        var folder = Directory.CreateTempSubdirectory("routing-preview-");
        try
        {
            var config = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            var state = new ClaudeDamnStateStore(Path.Combine(folder.FullName, "state.json"));
            var output = new StringWriter();
            var context = new ClaudeDamnCliContext { ConfigStore = config, StateStore = state, Out = output };
            config.Save(new ClaudeDamnConfig(ClashProxyGroup: "team"));
            state.Save(new ClaudeDamnState(true, "test", DateTimeOffset.UtcNow, null));
            var before = config.CaptureFingerprint();
            var current = Path.Combine(folder.FullName, "current.json");
            var proposed = Path.Combine(folder.FullName, "proposed.json");
            const string rules = """
                {"mode":"rule","rules":[{"type":"Domain","payload":"login.claude.ai","proxy":"DIRECT","extra":{"disabled":true}},
                {"type":"Match","proxy":"team"}],"proxies":{"team":{"type":"WireGuard"}}}
                """;
            File.WriteAllText(current, rules);
            File.WriteAllText(proposed, rules.Replace("true", "false"));
            Require(await ClaudeDamnCliRunner.RunAsync(new[] { "routing-simulate", current }, context) == 0, "E 禁用规则无效");
            Require(await ClaudeDamnCliRunner.RunAsync(new[] { "routing-simulate", current, proposed }, context) == 1 &&
                output.ToString().Contains("login.claude.ai"), "E 规则变更指出错误域名");
            Require(config.CaptureFingerprint() == before && state.Load().Blocked, "E 不能修改配置或解除阻断");
            Require(RoutingPresentation.Simulate(config.Load(), """{"mode":"tunnel"}""").All(row =>
                row.Status == CheckStatus.Unknown), "E 纯隧道预览不能代替网关证明");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static async Task VerifySettingsAsync()
    {
        var cooldown = new ProbeCooldown();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 3; index++) cooldown.Record("a.example", false, now);
        Require(cooldown.IsCooling("A.example", now) && !cooldown.IsCooling("b.example", now) &&
            !cooldown.IsCooling("a.example", now.AddMinutes(1)), "D 仅冷却连续传输失败的目标");
        cooldown.Record("a.example", true, now);
        Require(!cooldown.IsCooling("a.example", now), "D 手动复检成功恢复");
        var folder = Directory.CreateTempSubdirectory("claude-damn-routing-");
        try
        {
            var store = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            var logger = new ClaudeDamnLogger(Path.Combine(folder.FullName, "test.log"));
            var output = new StringWriter();
            var context = new ClaudeDamnCliContext { ConfigStore = store, Logger = logger, Out = output };
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
            var patch = JsonSerializer.Serialize(new { claudeRoutingEnabled = true, expectedExitIp = "93.184.216.34",
                routingGatewayPublicKey = key, wfpStrictEnabled = true, claudeDomains = new[] { "*.files.example" } });
            var code = await ClaudeDamnCliRunner.RunAsync(new[] { "set-check-config", patch }, context);
            var strict = store.Load();
            Require(code == 0 && strict.ClaudeRoutingEnabled && strict.ExpectedExitIp == "93.184.216.34" &&
                strict.RoutingGatewayPublicKey == key && strict.ClaudeDomains!.Single() == "*.files.example", "D CLI 设置往返");
            var before = store.CaptureFingerprint();
            foreach (var invalid in new[] { "10.0.0.1", "100.64.0.1", "192.0.2.3", "203.0.113.10", "127.1", "1", "::1", "224.0.0.1" })
                Require(!ClaudeEgress.IsPublicTarget(invalid), "G 目标非公网");
            using var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            foreach (var invalid in new[] { strict with { ExpectedExitIp = null }, strict with { WfpStrictEnabled = false },
                strict with { WfpAllowLoopback = true }, strict with { RoutingGatewayPublicKey = "invalid" },
                strict with { RoutingGatewayPublicKey = Convert.ToBase64String(wrongCurve.ExportSubjectPublicKeyInfo()) } })
            {
                try
                {
                    store.Save(invalid);
                    throw new InvalidOperationException("G 无效设置不能写入");
                }
                catch (ArgumentException) { }
            }
            var draft = JsonSerializer.Serialize(new { proxyClientMode = ProxyClientModes.WireGuard,
                routingGatewayPublicKey = "", claudeDomains = new[] { "preview.example" } });
            var logBefore = File.ReadAllText(logger.LogPath);
            Require(await ClaudeDamnCliRunner.RunAsync(["routing-preview", draft], context) == 0 &&
                output.ToString().Contains("当前草稿") && output.ToString().Contains("preview.example") &&
                output.ToString().Contains("尚未配置网关公钥") && before == store.CaptureFingerprint() &&
                File.ReadAllText(logger.LogPath) == logBefore, "G 草稿预检不写入");
            var missing = await ClaudeEgress.QueryGatewayAsync(strict, "vpn", [], new FakeClock(), default,
                "cdg-missing-" + Guid.NewGuid().ToString("N"), []);
            Require(!missing.Enforced && missing.Error.Length > 0, "G 网关离线");
            var standard = strict with { ClaudeRoutingEnabled = false };
            var merged = ClaudeDamn.App.Runtime.SettingsService.MergeUiEditsOverLatestConfig(strict, strict with { LoggingEnabled = false }, standard);
            Require(!merged.ClaudeRoutingEnabled && !merged.LoggingEnabled, "D 保存标准模式保留外部编辑");
            var config = strict with
            {
                ClaudeDomains = ["private.example"],
                IpReputation = new IpReputationConfig("https://93.184.216.34/check", "sensitive-key", 20, 1)
            };
            var report = await new ClaudeDamnCheckEngine(new FakeProbe(), new FakeInspector()).RunAsync(config, true, default);
            var archive = Path.Combine(folder.FullName, "report.zip");
            DiagnosticsExporter.ExportZip(archive, config, new(false, "", null, null), report, logger);
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = await reader.ReadToEndAsync();
                Require(!text.Contains("private.example") && !text.Contains("93.184.216.34") &&
                    !text.Contains(key) && !text.Contains("sensitive-key"), "D 脱敏诊断 " + entry.Name);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static async Task VerifyChangesAsync()
    {
        using var changes = new NetworkChanges();
        var notifications = new List<long>();
        changes.Changed += (version, _) => notifications.Add(version);
        var running = changes.Version;
        for (var index = 0; index < 25; index++) changes.Invalidate(NetworkEventKind.Route);
        changes.Invalidate(NetworkEventKind.Resume);
        Require(changes.Version != running && notifications.Count(version => version == changes.Version) == 1,
            "C 旧检查失效，只有最新版本可复检");
        Require(!changes.Current(running, running) && !changes.Current(changes.Version, running) &&
            changes.Current(changes.Version, changes.Version) && !changes.RouteNotificationsActive,
            "I 尚未处理或迟到的事件不可放行");
        Require(ClaudeDamn.App.Runtime.SettingsService.MonitorInterval(new ClaudeDamnConfig(LightIntervalSeconds: 60, ClaudeRoutingEnabled: true)) <
            ProtectionPolicyEvaluator.RoutingValidity && ClaudeDamn.App.Runtime.SettingsService.MonitorInterval(new ClaudeDamnConfig(LightIntervalSeconds: 60))
            == TimeSpan.FromSeconds(60), "I 严格巡检需早于证明到期");
        var config = new ClaudeDamnConfig();
        var network = await new FakeProbe().CaptureNetworkAsync(config, new FakeInspector().FindClaudeProcessTree(), true, default);
        Require(ClaudeDamnCheckEngine.LocalPolicyReady(config, network), "C 本地保护正常");
        Require(!ClaudeDamnCheckEngine.ExternalPolicyReady(config with { ExpectedExitIp = "203.0.113.12" }, network) &&
            !ClaudeDamnCheckEngine.ExternalPolicyReady(config with { ClaudeRoutingEnabled = true },
                network with { HasIpv6 = true, ExitIpv6 = "2001:db8::1", ExitIpv6Country = "US" }),
            "C 同国家错误出口或严格模式 IPv6 出口应提前返回");
        Require(!ClaudeDamnCheckEngine.LocalPolicyReady(config, network with { FirewallPolicyEffective = false }) &&
            !ClaudeDamnCheckEngine.LocalPolicyReady(config, network with { DestinationRoutes = Array.Empty<DestinationRoute>() }) &&
            !ClaudeDamnCheckEngine.LocalPolicyReady(config with { WfpStrictEnabled = true }, network) &&
            !ClaudeDamnCheckEngine.LocalPolicyReady(config with { TcpOnlyEnabled = true }, network) &&
            !ClaudeDamnCheckEngine.LocalPolicyReady(config, network with { PublicIpv6Routes = new[] { "ethernet" } }),
            "C 本地硬检查失败必须先于外部检查拦截");
    }

    private static async Task VerifyEgressAsync()
    {
        var clock = new FakeClock();
        var config = new ClaudeDamnConfig(ExpectedExitIp: "93.184.216.34", ClaudeRoutingEnabled: true, WfpStrictEnabled: true,
            AllowOptionalFailures: true, DisabledOptionalChecks: new[] { "claude-routing", "clash-rules", "claude-domains" });
        var inspector = new FakeInspector();
        var probe = new FakeProbe();
        var engine = new ClaudeDamnCheckEngine(probe, inspector, clock);
        var report = await engine.RunAsync(config, true, CancellationToken.None);
        var single = await engine.RunSingleCheckAsync(report, ClaudeDamnCheckIds.ClaudeRouting, config, CancellationToken.None);
        foreach (var snapshot in new[] { report, single })
        {
            Require(snapshot.BlockingFailures.Any(item => item.Id == ClaudeDamnCheckIds.ClaudeRouting &&
                item.Status == CheckStatus.Unknown), "B 通用探针通过仍需出口证据");
            Require(!ProtectionPolicyEvaluator.EvaluateLaunchGate(snapshot, false, true).Allowed &&
                ProtectionPolicyEvaluator.Evaluate(snapshot, true, true, true).Action != ProtectionAction.ClearBlock,
                "B 证据不足禁止启动和恢复");
        }
        var legacy = await engine.RunAsync(config with { ClaudeRoutingEnabled = false }, true, CancellationToken.None);
        Require(legacy.Checks.Count == 24 && report.Checks.Count == 25, "B 兼容既有体检");
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        config = config with { RoutingGatewayPublicKey = key };
        var routes = ClaudeDomainCatalog.Targets(config).Select(host =>
            new ClaudeRouteRow(host, "domainsuffix", "team", "node", CheckStatus.Ok, "")).ToArray();
        var empty = new ClaudeEgressEvidence(routes, clock.UtcNow, Array.Empty<ClaudeFlow>());
        var reply = new ClaudeEgress.GatewayReply("challenge", "vpn", clock.UtcNow, true, true, true, true,
            config.ExpectedExitIp!, Array.Empty<ClaudeFlow>());
        ClaudeEgressEvidence Proof(ClaudeEgress.GatewayReply payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var signature = signer.SignData(bytes, HashAlgorithmName.SHA256);
            return ClaudeEgress.Verify(empty, Convert.ToBase64String(bytes) + "." + Convert.ToBase64String(signature),
                "challenge", "vpn", key, clock.UtcNow);
        }
        var local = report.Network with
        {
            WfpPolicyState = "active", AdapterGuid = "vpn", TcpEndpoints = Array.Empty<TransportEndpoint>(),
            ActiveConnections = Array.Empty<string>()
        };
        CheckStatus Evaluate(ClaudeEgressEvidence proof, ClaudeDamnConfig? settings = null) =>
            ClaudeEgress.Evaluate(settings ?? config, local with { ClaudeEgress = proof }, clock.UtcNow).Status;
        var valid = Proof(reply);
        var tcp = new TransportEndpoint(10, "TCP", "198.18.1.2", 31234, "198.18.1.4", 443);
        var connected = local with { TcpEndpoints = new[] { tcp }, ClaudeEgress = valid };
        Require(ClaudeEgress.Evaluate(config, connected, clock.UtcNow).Status == CheckStatus.Unknown,
            "B 缺少本机已建立连接的网关记录不得通过");
        var flow = new ClaudeFlow("one", "claude.ai", "TCP", reply.FixedIp, 10,
            tcp.LocalAddress, tcp.LocalPort, tcp.RemoteAddress, tcp.RemotePort);
        var correlated = connected with { ClaudeEgress = Proof(reply with { Flows = new[] { flow } }) };
        var result = ClaudeEgress.Evaluate(config, correlated, clock.UtcNow);
        Require(result.Passed, "B 进程与连接端点一致");
        var launching = report with { Network = correlated, Checks = new[] { result } };
        var changed = ClaudeEgress.CompareRoutes(correlated, routes.Select(row => row with { Node = "new" }).ToArray());
        Require(changed.ContextChanged && changed.ClaudeEgress is { Enforced: false, Flows.Count: 0 } &&
            ClaudeEgress.Evaluate(config, changed, clock.UtcNow).Status == CheckStatus.Unknown &&
            ReferenceEquals(ClaudeEgress.CompareRoutes(correlated, routes), correlated) &&
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(config, launching, clock.UtcNow.AddSeconds(30)),
            "I 同网卡切组或达到有效期不能复用旧结果");
        var tree = launching with { ProtectedProcesses = [new(10, 1, "Claude", "", ""), new(11, 10, "child", "", "")] };
        var scope = RoutingPresentation.Coverage(config, tree, clock.UtcNow);
        Require(scope.Contains("已核验 1 条") && scope.Contains("根进程 1 个，子进程 1 个") &&
            scope.Contains("本机保护范围之外") && scope.Contains("未单独验证"), "H 独立组件不继承主进程结论");
        using var nextSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rekeyed = config with { RoutingGatewayPublicKey = Convert.ToBase64String(nextSigner.ExportSubjectPublicKeyInfo()) };
        var moved = launching with { Network = correlated with { AdapterGuid = "other" } };
        Require(!ProtectionPolicyEvaluator.RoutingEvidenceCurrent(rekeyed, launching, clock.UtcNow) &&
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(config, moved, clock.UtcNow) &&
            RoutingPresentation.Coverage(rekeyed, launching, clock.UtcNow).Contains("公钥已变化") &&
            !RoutingPresentation.Coverage(config, moved, clock.UtcNow).Contains("已核验固定出口约束"),
            "H 切换公钥或网卡后不复用旧的验证结论");
        Require(RoutingPresentation.Coverage(config, launching with
            { Network = local with { ClaudeEgress = valid }, ProtectedProcesses = [] }, clock.UtcNow).Contains("仅核验策略") &&
            RoutingPresentation.Coverage(config, launching, clock.UtcNow.AddSeconds(31)).Contains("证据已失效") &&
            RoutingPresentation.Coverage(config, EvidenceFreshness.AfterTimeout(launching, 45000), clock.UtcNow)
                .Contains("证据已失效") &&
            RoutingPresentation.Coverage(config with { ClaudeRoutingEnabled = false }, legacy, clock.UtcNow)
                .Contains("指定出口未启用"), "H 零连接、过期与默认模式");
        var noGateway = local with { ClaudeEgress = empty };
        Require(RoutingPresentation.Coverage(config, report with
            { Network = noGateway, Checks = [ClaudeEgress.Evaluate(config, noGateway, clock.UtcNow)] }, clock.UtcNow)
            .Contains("分流规则已核对 · 出口未验证"), "H 无证明仅显示规则层结论");
        Require(ProtectionPolicyEvaluator.RoutingEvidenceCurrent(config, launching, clock.UtcNow) &&
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(config, launching, clock.UtcNow.AddSeconds(31)),
            "B 启动前重新核对证明时效");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipeName = "cdg-routing-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var capture = ClaudeEgress.CaptureAsync(config with
            { ProxyClientMode = ProxyClientModes.WireGuard, RoutingGatewayPublicKey = key },
            "vpn", inspector.FindClaudeProcessTree(), clock, timeout.Token, pipeName);
        await pipe.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(pipe);
        using var request = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
        var nonce = request.RootElement.GetProperty("Nonce").GetString()!;
        var packet = JsonSerializer.SerializeToUtf8Bytes(reply with
        {
            Nonce = nonce, Flows = new[] { new ClaudeFlow("test", "", "UDP", reply.FixedIp, 10) }
        });
        var encoded = Convert.ToBase64String(packet) + "." +
            Convert.ToBase64String(signer.SignData(packet, HashAlgorithmName.SHA256)) + "\n";
        await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(encoded), timeout.Token);
        var observed = await capture;
        Require(Evaluate(observed) == CheckStatus.Ok && observed.Flows.Single().ProcessId == 10, "E 本机隔离管道签名应答");
        Require(Evaluate(valid) == CheckStatus.Ok && valid.Flows.Count == 0, "B 未启动时核验策略，不能伪造实际连接");
        Require(Evaluate(valid, config with { ExpectedExitIp = null }) == CheckStatus.Unknown &&
            Evaluate(valid, config with { WfpAllowLoopback = true }) == CheckStatus.Unknown, "B 目标缺失或回环开放");
        foreach (var invalid in new[] { reply with { Nonce = "replay" }, reply with { Adapter = "another" },
            reply with { ObservedAt = clock.UtcNow.AddSeconds(-31) }, reply with { Ipv6Blocked = false },
            reply with { DnsProtected = false }, reply with { NoBypass = false } })
            Require(Evaluate(Proof(invalid)) == CheckStatus.Unknown, "B 缺失约束、过期或错误绑定");
        foreach (var actual in new[] { "203.0.113.11", "2001:db8::1" })
        {
            var wrong = Proof(reply with { Flows = new[] { new ClaudeFlow("connection", "a.claude.ai", "TCP", actual, 10) } });
            Require(Evaluate(wrong) == CheckStatus.Fail, "B 单条连接偏离目标必须失败");
        }
    }
}
