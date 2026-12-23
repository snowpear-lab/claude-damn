using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed partial class IpReputationService
{
    private static long _iscRetryAfter;

    // The client is bound to the same path as the other reputation checks. Do not send the primary key.
    private async Task<(string? Text, string? Error)> ReadFeedAsync(string url, bool isc,
        DateTimeOffset now, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("claude-damn/2.0 (+https://github.com/snowpear-lab/claude-damn)");
            using var reply = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (isc && reply.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = reply.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - now) ?? TimeSpan.Zero;
                Interlocked.Exchange(ref _iscRetryAfter, now.AddSeconds(Math.Max(300, delay.TotalSeconds)).ToUnixTimeSeconds());
            }
            if (!reply.IsSuccessStatusCode) return (null, $"HTTP {(int)reply.StatusCode}");
            await reply.Content.LoadIntoBufferAsync(isc ? 131072 : 2097152).WaitAsync(timeout.Token);
            return (await reply.Content.ReadAsStringAsync(timeout.Token), null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, "请求超时"); }
        catch (Exception) when (!token.IsCancellationRequested) { return (null, "请求失败"); }
    }

    private async Task<DropReading> CheckDropAsync(IPAddress ip, DateTimeOffset now, CancellationToken token)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return new(null, Error: "仅核对 IPv4");
        var (text, error) = await ReadFeedAsync("https://www.spamhaus.org/drop/drop_v4.json", false, now, token);
        if (text == null) return new(null, Error: error);
        // DROP is NDJSON. Require the final metadata and exact count, including on a match.
        try
        {
            using var reader = new StringReader(text);
            var listed = false;
            var count = 0;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (row.TryGetProperty("cidr", out var cidr))
                {
                    if (!IPNetwork.TryParse(cidr.GetString(), out var range) ||
                        range.BaseAddress.AddressFamily != AddressFamily.InterNetwork || range.PrefixLength == 0) break;
                    listed |= range.Contains(ip);
                    count++;
                    continue;
                }
                if (row.GetProperty("type").GetString() != "metadata" || count == 0 ||
                    row.GetProperty("records").GetInt32() != count || !string.IsNullOrWhiteSpace(reader.ReadToEnd())) break;
                var published = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("timestamp").GetInt64());
                var copyright = row.GetProperty("copyright").GetString();
                if (copyright is not { Length: > 0 and <= 160 }) break;
                if (published > now.AddMinutes(5) || published < now.AddDays(-3))
                    return new(null, published, copyright, "名单时间无效或已过期");
                return new(listed, published, copyright);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException) { }
        return new(null, Error: "名单不完整或格式错误");
    }

    private async Task<IscReading> ReadIscAsync(string ip, DateTimeOffset now, CancellationToken token)
    {
        if (now.ToUnixTimeSeconds() < Interlocked.Read(ref _iscRetryAfter)) return new(null, Error: "限流，稍后重试");
        var (text, error) = await ReadFeedAsync($"https://isc.sans.edu/api/ip/{Uri.EscapeDataString(ip)}?json", true, now, token);
        if (text == null) return new(null, Error: error);
        try
        {
            using var doc = JsonDocument.Parse(text);
            var data = doc.RootElement.GetProperty("ip");
            if (data.GetProperty("number").GetString() != ip) return new(null, Error: "返回地址不符");
            var raw = data.GetProperty("count");
            if (raw.ValueKind == JsonValueKind.Null) return new(null, Error: "未提供报告数");
            if (!long.TryParse(raw.ToString(), out var count) || count < 0) return new(null, Error: "报告数无效");
            DateOnly? date = data.TryGetProperty("maxdate", out var last) &&
                DateOnly.TryParseExact(last.ToString(), "yyyy-MM-dd", out var day) ? day : null;
            return new(count, date);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        { return new(null, Error: "报告格式错误"); }
    }
}
