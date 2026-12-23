using System.IO;
using System.Net;
using System.Net.Http;
using ClaudeDamn.App;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;

internal static class IpCrossCheckTests
{
    internal static async Task RunAsync(ICollection<string> failures)
    {
        void Check(bool ok, string reason) { if (!ok) failures.Add(reason); }
        const string ip = "203.0.113.10";
        var now = DateTimeOffset.UtcNow;
        var folder = Directory.CreateTempSubdirectory("ip-cross-");
        try
        {
            var store = new ClaudeDamnConfigStore(Path.Combine(folder.FullName, "config.json"));
            File.WriteAllText(store.ConfigPath, """{"IpReputation":{"Url":"https://api.ipquery.io/{ip}","CacheDays":7}}""");
            var config = store.Load();
            var settings = config.IpReputation! with { Key = "test-primary-only", QueryDrop = false };
            Check(settings is { UseBuiltInSources: true, EffectiveCacheHours: 1 }, "旧版默认 IPQuery 配置应自动使用一小时缓存和三源查询");
            var form = new SettingsForm();
            form.Load(config, asBaseline: true);
            Check(!form.IpRepQueryIsc, "升级不能自动向 ISC 披露出口地址");
            form.IpRepQueryIsc = true;
            Check(form.IsDirty && form.Read().IpReputation!.QueryIsc, "历史报告须可显式启用");
            form.IpRepQueryIsc = false;
            Check(form.IpRepCrossValidate && form.IpRepCacheHours == "1" && !form.IsDirty, "设置应展示实际交叉验证和缓存配置");
            form.IpRepCrossValidate = false;
            form.IpRepCacheHours = "168";
            store.Save(form.Read());
            Check(store.Load().IpReputation is { UseBuiltInSources: false, EffectiveCacheHours: 168 },
                "手动指定七天及关闭交叉验证后，保存和重载不能丢失设置");

            var primary = """{"ip":"203.0.113.10","risk":{"risk_score":8,"is_proxy":false,"is_vpn":false,"is_tor":false,"is_datacenter":false}}""";
            var proxy = """{"status":"ok","203.0.113.10":{"detections":{"risk":67,"vpn":true,"proxy":false,"tor":false,"hosting":false}}}""";
            var locate = """{"ip":"203.0.113.10","privacy":{"is_vpn":false,"is_hosting":true,"is_proxy":false,"is_tor":false,"is_abuser":true}}""";
            var wrongKey = false;
            var handler = new MockHttpHandler(request =>
            {
                var host = request.RequestUri!.Host;
                wrongKey |= request.Headers.Contains("X-API-Key") != (host == "api.ipquery.io");
                var body = host switch { "api.ipquery.io" => primary, "proxycheck.io" => proxy, "iplocate.io" => locate, _ => "" };
                return body == "" ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            });
            using var http = new HttpClient(handler);
            var cache = Path.Combine(folder.FullName, "cache.json");
            var service = new IpReputationService(http, cache);
            Task<(IpReputationRecord? Record, string Error)> Lookup(int minutes) =>
                service.LookupAsync(ip, settings, now.AddMinutes(minutes), default);
            async Task<ClaudeDamnReport> Evaluate(IpReputationRecord? data) =>
                await new ClaudeDamnCheckEngine(new ExtendedFakeProbe { IpReputation = data }, new FakeInspector())
                    .RunAsync(config, true, default);
            var (first, _) = await Lookup(0);
            Check(first is { Sources.Count: 3, Score: 8, IsVpn: false, BlacklistCount: null } && !wrongKey &&
                !File.ReadAllText(cache).Contains(settings.Key), "三源应隔离主密钥，保留主分数，滥用标记不应计为黑名单");
            var report = await Evaluate(first);
            var risk = report.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore);
            var view = StatusView.Compose(report, new MonitorSnapshot(report, config), null, false, "");
            Check(view.IpQuality.Risk == "67/100" && view.IpQuality.Rows[1].Score == 0 &&
                view.IpQuality.Rows[2].Score == 0 && view.IpQuality.Rows[4].Score == 0 &&
                view.IpQuality.Confidence == "有分歧", "交叉验证时可信度和计分必须反映辅助源的风险信号");
            Check(risk is { Status: CheckStatus.Warn, Blocking: false } && risk.Evidence["ProxyCheck"].Contains("67") &&
                view.IpQuality.Description.Contains("3/3") && view.IpQuality.Description.Contains("风险阈值、VPN、机房有分歧"),
                "首页和详情应显示分歧，辅助源单独命中只提示");
            Check((await Lookup(59)).Record?.CheckedAt == now && handler.RequestCount == 3, "一小时内重复检测应复用同一组证据");
            var single = await service.LookupAsync(ip, settings with { CrossValidate = false }, now, default);
            Check(single.Record is { Sources: null, Score: 8 } && handler.RequestCount == 4, "单源缓存与多源缓存必须隔离");
            primary = primary.Replace("risk_score\":8", "risk_score\":80").Replace("is_vpn\":false", "is_vpn\":true");
            var refreshed = await Lookup(60);
            var flagged = await Evaluate(refreshed.Record);
            Check(handler.RequestCount == 7 && flagged.Checks.Any(c => c.Id == ClaudeDamnCheckIds.IpRepProxy &&
                c.Status == CheckStatus.Fail && c.Blocking), "缓存到期须刷新，辅助源不能消除主源风险");
            primary = "";
            var fallback = await Lookup(120);
            var limited = await Evaluate(fallback.Record);
            Check(fallback.Record is { Score: 67, IsVpn: null, IsHosting: null, Sources.Count: 2 } &&
                limited.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepScore) is { Status: CheckStatus.Warn, Blocking: false },
                "主源限流时只参考有效的辅助读数，冲突字段必须保持未知");
            proxy = """{"status":"denied"}""";
            locate = locate.Replace(ip, "203.0.113.20");
            var failed = await Lookup(135);
            Check(failed.Record is null && failed.Error.Contains("过期"), "来源错误或 IP 不符时不应复用过期的部分结果");
            locate = """{"ip":"203.0.113.10","privacy":{"is_hosting":true}}""";
            var alone = await Lookup(136);
            var singleReport = await Evaluate(alone.Record);
            var singleView = new StatusIpQuality(new MonitorSnapshot(singleReport, config), null);
            Check(alone.Record is { Sources.Count: 1, IsHosting: true } && singleView.Description.Contains("1/3 源返回 · 暂无可交叉验证项") &&
                singleReport.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepHosting) is { Status: CheckStatus.Warn, Blocking: false },
                "仅有一个辅助源时必须标明无法交叉验证，不得触发阻断");
            proxy = """{"status":"ok","203.0.113.10":{"detections":{"hosting":false}}}""";
            var conflict = await Lookup(151);
            var disputed = await Evaluate(conflict.Record);
            var disputedView = new StatusIpQuality(new MonitorSnapshot(disputed, config), null);
            Check(conflict.Record is { Sources.Count: 2, IsHosting: null } && disputedView.Score == 0 &&
                disputedView.Description.Contains("2/3 源返回 · 机房有分歧"), "机房标记冲突时仅首页保守计分，检查仍须说明分歧");
            var expired = new StatusIpQuality(new MonitorSnapshot(EvidenceFreshness.AfterTimeout(disputed, 45000), config), null);
            Check(!expired.Description.Contains("源返回"), "超时后首页不能继续显示旧的交叉验证结论");

            var custom = new IpReputationConfig("https://custom.test/{ip}");
            var feed = "{\"cidr\":\"203.0.113.0/24\"}\n";
            var metadata = System.Text.Json.JsonSerializer.Serialize(new { type = "metadata", records = 1,
                timestamp = now.ToUnixTimeSeconds(), copyright = "test" });
            var drop = feed + metadata;
            var isc = """{"ip":{"number":"203.0.113.10","count":7,"maxdate":"2026-01-02"}}""";
            using var feeds = new MockHttpHandler(request =>
            {
                var uri = request.RequestUri!;
                if (uri.Host != "api.ipquery.io" && request.Headers.Contains("X-API-Key")) wrongKey = true;
                if (uri.Host == "www.spamhaus.org" && uri.ToString().Contains(ip)) wrongKey = true;
                var text = uri.Host switch
                {
                    "www.spamhaus.org" => drop,
                    "isc.sans.edu" => isc,
                    "proxycheck.io" => """{"status":"ok","203.0.113.10":{"network":{"asn":"AS64500","type":"Residential"},"detections":{"compromised":false,"hosting":false}}}""",
                    "iplocate.io" => """{"ip":"203.0.113.10","asn":{"asn":64500,"type":"isp"},"privacy":{"is_hosting":false,"is_abuser":false}}""",
                    _ => """{"ip":"203.0.113.10","risk":{"risk_score":0,"is_proxy":false,"is_vpn":false,"is_tor":false,"is_datacenter":false}}"""
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
            });
            using var feedClient = new HttpClient(feeds);
            var extended = new IpReputationService(feedClient, cache);
            var enabled = settings with { QueryIsc = true, QueryDrop = true };
            var hit = await extended.LookupAsync(ip, enabled, now, default);
            var hitReport = await Evaluate(hit.Record);
            var hitView = new StatusIpQuality(new MonitorSnapshot(hitReport, config), null);
            Check(!wrongKey && hit.Record is { BlacklistCount: 1, Drop.Listed: true, Isc.Count: 7 } &&
                hitView.SourceDetails.Contains("AS64500") && hitView.SourceDetails.Contains("住宅网络标记") &&
                hitView.SourceDetails.Contains("2026-01-02") && hitView.Rows[4].Score == 50 &&
                hitReport.Checks.Single(c => c.Id == ClaudeDamnCheckIds.IpRepBlacklist) is { Blocking: false, Status: CheckStatus.Warn },
                "核对网段、报告时间和住宅分类，不外传密钥，不因新增参考项阻断");
            drop = feed;
            isc = isc.Replace(ip, "198.51.100.2");
            var broken = await extended.LookupAsync(ip, enabled, now.AddMinutes(1), default, false, true);
            Check(broken.Record is { BlacklistCount: null, Drop.Error: not null, Isc.Count: null, Isc.Error: not null },
                "残缺名单和错误 IP 不得生成命中或通过结果");
            drop = feed.Replace("203.0.113", "192.0.2") + metadata;
            var noHistory = await extended.LookupAsync(ip, enabled with { QueryIsc = false }, now.AddMinutes(2), default);
            Check(noHistory.Record is { Drop.Listed: false, BlacklistCount: 0, Isc: null } && feeds.RequestCount == 14,
                "只有完整名单才可显示未命中，关闭 ISC 后缓存隔离且不得请求历史");
            var beforeCustom = handler.RequestCount;
            await service.LookupAsync(ip, custom, now, default);
            Check(custom.EffectiveCacheHours == 168 && handler.RequestCount == beforeCustom + 1,
                "自定义数据源应保持原缓存时长，且不得向辅助源发送出口 IP");
            var payload = "";
            using var customHandler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(payload) });
            using var customHttp = new HttpClient(customHandler);
            var isolated = new IpReputationService(customHttp, Path.Combine(folder.FullName, "custom.json"));
            foreach (var invalid in new[]
            {
                """{"ip":"203.0.113.10"}""",
                """{"ip":"203.0.113.11","risk_score":0}""",
                """{"ip":null,"risk_score":0}""",
                """{"success":false,"score":0}""",
                """{"risk_score":-1,"blacklist_count":-1}""",
                """{"risk_score":101,"indicator":false,"unrelated_score":0}"""
            })
            {
                payload = invalid;
                var rejected = await isolated.LookupAsync(ip, custom, now, default);
                Check(rejected.Record == null && rejected.Error.Length > 0, "无效响应、错误 IP 和无关字段不能生成信誉缓存");
            }
            payload = """{"riskScore":"0","isProxy":0,"isVpn":1,"isTor":"no","isDatacenter":false}""";
            Check((await isolated.LookupAsync(ip, custom, now, default)).Record is
                { Score: 0, IsProxy: false, IsVpn: true, IsTor: false, IsHosting: false } && customHandler.RequestCount == 7,
                "自定义接口应识别真实零分、驼峰字段、布尔值与 0/1 标记");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await service.LookupAsync(ip, settings, now, cancelled.Token);
                failures.Add("取消信誉查询不能回传成功结果");
            }
            catch (OperationCanceledException) { }
        }
        finally { folder.Delete(true); }
    }
}
