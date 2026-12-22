using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using ClaudeDamn.Core;

internal static class UpdateDownloadTests
{
    private sealed class StalledStream(byte[] prefix) : MemoryStream(prefix)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, token);
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    private sealed class Reports : List<UpdateDownloadProgress>, IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) => Add(value);
    }

    public static async Task RunAsync(ClaudeDamnUpdate update, ICollection<string> failures)
    {
        byte[] data = [1, 2, 3, 4, 5, 6];
        var hash = Convert.ToHexString(SHA256.HashData(data));
        foreach (var scenario in new[] { "resume", "restart", "range", "hash", "stall", "cancel", "checksum" })
        {
            var path = Path.Combine(Path.GetTempPath(), $"ota-{Guid.NewGuid():N}.zip");
            var reports = new Reports();
            var requests = 0;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = new HttpClient(new MockHttpHandler(request =>
            {
                HttpResponseMessage Reply(HttpContent body, HttpStatusCode status = HttpStatusCode.OK) =>
                    new(status) { RequestMessage = request, Content = body };
                if (request.RequestUri == update.ChecksumsUri)
                    return scenario == "checksum" ? Reply(new StreamContent(new StalledStream([])))
                        : Reply(new StringContent($"{hash}  {update.PackageName}"));
                if (request.RequestUri == update.PackageUri)
                {
                    requests++;
                    var redirect = Reply(new ByteArrayContent([]), HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/package");
                    return redirect;
                }
                if (requests == 1 || scenario == "stall")
                {
                    if (scenario == "cancel") stop.CancelAfter(15);
                    var stream = new StreamContent(new StalledStream(scenario == "stall" ? [] : data[..3]));
                    stream.Headers.ContentLength = data.Length;
                    return Reply(stream);
                }
                if (request.Headers.Range?.Ranges.Single().From != 3)
                    throw new Exception("OTA 续传重定向后应保留准确的 Range 偏移量");
                if (scenario == "restart") return Reply(new ByteArrayContent(data));
                var tail = new ByteArrayContent(scenario == "hash" ? [4, 5, 0] : data[3..]);
                tail.Headers.ContentRange = new ContentRangeHeaderValue(scenario == "range" ? 2 : 3, 5, 6);
                return Reply(tail, HttpStatusCode.PartialContent);
            }));
            try
            {
                var service = new ClaudeDamnUpdateService(client) { ReadTimeout = TimeSpan.FromMilliseconds(100) };
                var digest = await service.DownloadAndVerifyAsync(update, path, stop.Token, reports);
                if (scenario is not ("resume" or "restart") || digest != hash || requests != 2 ||
                    !File.ReadAllBytes(path).SequenceEqual(data) || !reports.Contains(new(3, 6, 1)) ||
                    reports.Last() != new UpdateDownloadProgress(6, 6))
                    failures.Add($"OTA 下载或进度异常 {scenario}");
            }
            catch (Exception ex) when (scenario switch
            {
                "range" or "hash" => ex is InvalidDataException && requests == 2,
                "stall" => ex is TimeoutException && requests == 3,
                "cancel" => ex is OperationCanceledException && stop.IsCancellationRequested && requests == 1,
                "checksum" => ex is OperationCanceledException && !stop.IsCancellationRequested && requests == 0,
                _ => false
            })
            {
                if (File.Exists(path)) failures.Add($"OTA 失败不应保留未校验文件 {scenario}");
            }
            finally { File.Delete(path); }
        }
    }
}
