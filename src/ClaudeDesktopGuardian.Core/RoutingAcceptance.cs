using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeDesktopGuardian.Core;

internal static class RoutingAcceptance
{
    internal static readonly string[] Scenarios =
    [
        "first", "short", "long", "upload", "download", "redirect", "unknown", "cdn", "ip", "loopback",
        "dns", "ipv4", "ipv6", "udp", "switch", "tun-loss", "adapter", "resume", "controller-loss", "recovery"
    ];

    internal sealed record Observation(string Id, string Source, string Result, DateTimeOffset Time);
    internal sealed record Attempt(string Id, string Scenario, string Expected, DateTimeOffset Start, DateTimeOffset End);
    internal sealed record Run(bool ClientComplete, bool GatewayComplete, bool ReceiverComplete, bool AlternateComplete,
        bool OtherAppsUnaffected, bool ManualRecovery, Attempt[] Attempts, Observation[] Observations);

    internal static int Evaluate(Run run, TextWriter output)
    {
        if (run.Observations is null) return 2;
        var incomplete = !run.ClientComplete || !run.GatewayComplete || !run.ReceiverComplete ||
            !run.AlternateComplete || !run.OtherAppsUnaffected || !run.ManualRecovery;
        var failures = 0;
        var attempts = new Dictionary<string, Attempt>(StringComparer.Ordinal);
        var coverage = new HashSet<string>();
        foreach (var attempt in run.Attempts ?? [])
        {
            if (attempt is null || string.IsNullOrWhiteSpace(attempt.Id) || !attempts.TryAdd(attempt.Id, attempt) ||
                !Scenarios.Contains(attempt.Scenario) || attempt.Start == default || attempt.End < attempt.Start ||
                attempt.Expected is not ("A" or "blocked"))
            {
                incomplete = true;
                continue;
            }
            coverage.Add(attempt.Scenario);
            if ((attempt.Scenario is "first" or "short" or "long" or "ipv4" or "recovery") && attempt.Expected != "A")
                incomplete = true;
            if (attempt.Scenario == "ipv6" && attempt.Expected != "blocked") incomplete = true;
        }
        var observed = new Dictionary<string, HashSet<string>>();
        foreach (var entry in run.Observations)
        {
            if (entry is null)
            {
                incomplete = true;
                continue;
            }
            if (entry.Result == "B" || entry.Source == "alternate")
            {
                failures++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(entry.Id) || !attempts.TryGetValue(entry.Id, out var attempt) ||
                entry.Time < attempt.Start || entry.Time > attempt.End || entry.Source is not ("client" or "gateway" or "receiver"))
            {
                incomplete = true;
                continue;
            }
            if (!observed.TryGetValue(entry.Id, out var sources)) observed[entry.Id] = sources = [];
            sources.Add(entry.Source);
            if (entry.Source == "client")
            {
                if (entry.Result != "attempt") incomplete = true;
            }
            else if (entry.Result != attempt.Expected || entry.Source == "receiver" && attempt.Expected == "blocked")
            {
                if (entry.Result is "A" or "blocked") failures++;
                else incomplete = true;
            }
        }
        foreach (var attempt in attempts.Values)
        {
            if (!observed.TryGetValue(attempt.Id, out var sources) || !sources.Contains("client") ||
                !sources.Contains("gateway") || attempt.Expected == "A" && !sources.Contains("receiver"))
                incomplete = true;
        }
        var missing = Scenarios.Except(coverage).ToArray();
        if (missing.Length > 0) output.WriteLine("缺少场景 · " + string.Join(", ", missing));
        var code = failures > 0 ? 1 : incomplete || missing.Length > 0 ? 2 : 0;
        output.WriteLine($"场景 {coverage.Count}/{Scenarios.Length} · 关联请求 {attempts.Count} · 冲突记录 {failures}");
        output.WriteLine(code switch
        {
            0 => "记录一致，仍需人工核实采集完整性和来源",
            1 => "存在非目标出口或策略冲突",
            _ => "记录不完整或无法关联，未验证"
        });
        return code;
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args.Length != 2)
        {
            output.WriteLine("routing-acceptance <脱敏记录.json>");
            return 2;
        }
        try
        {
            await using var stream = File.OpenRead(args[1]);
            var run = await JsonSerializer.DeserializeAsync<Run>(stream, new JsonSerializerOptions
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }, cancellationToken);
            if (run is not null) return Evaluate(run, output);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
        output.WriteLine("记录无法读取，请检查文件与字段格式");
        return 2;
    }
}
