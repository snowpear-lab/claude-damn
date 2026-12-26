using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed record ClaudeDamnUpdate(
    string Version,
    string PackageName,
    Uri PackageUri,
    Uri ChecksumsUri,
    Uri ReleaseUri,
    string Notes = "")
{
    /// <summary>The headline of the newest version: the first heading of its notes.</summary>
    public string Summary { get; init; } = "";
}

public readonly record struct UpdateDownloadProgress(long Received, long? Total, int Reconnecting = 0);

public sealed class ClaudeDamnUpdateService
{
    internal TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);
    private const int MaxReconnects = 2;
    private const string Repository = "snowpear-lab/claude-damn";
    private const long MaximumPackageBytes = 512L * 1024 * 1024;
    private static readonly HashSet<string> DownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };
    private static readonly Regex VersionSuffix = new(
        @"\A\d+\.\d+\.\d+\z", RegexOptions.CultureInvariant);
    private readonly HttpClient _httpClient;

    public ClaudeDamnUpdateService(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("claude-damn");
    }

    public async Task<ClaudeDamnUpdate?> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        if (!Version.TryParse(currentVersion, out var installedVersion))
        {
            throw new InvalidOperationException("当前程序版本号无效");
        }

        using var response = await GetWithRetryAsync(
            new Uri($"https://api.github.com/repos/{Repository}/releases?per_page=100"), HttpCompletionOption.ResponseContentRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return SelectUpdate(json, installedVersion);
    }

    public async Task<string> DownloadAndVerifyAsync(
        ClaudeDamnUpdate update,
        string destinationPath,
        CancellationToken cancellationToken = default,
        IProgress<UpdateDownloadProgress>? progress = null)
    {
        ValidateGitHubUri(update.PackageUri);
        ValidateGitHubUri(update.ChecksumsUri);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var token = deadline.Token;
        var expectedHash = await DownloadChecksumAsync(update, token).ConfigureAwait(false);
        try
        {
            await using var output = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long? size = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var offset = output.Position;
                    using var response = await GetReleaseAssetAsync(update.PackageUri, token, offset).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    var headers = response.Content.Headers;
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = headers.ContentRange;
                        if (offset == 0 || range?.Unit != "bytes" || range.From != offset ||
                            range.Length is not long length || range.To != length - 1 ||
                            (size.HasValue && size != length) ||
                            (headers.ContentLength is long remaining && remaining != length - offset))
                            throw new InvalidDataException("更新包续传范围不正确");
                        size = length;
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // A server ignoring Range sent the entire file. Never append it to a prefix.
                        if (offset > 0)
                        {
                            output.SetLength(0);
                            hash.GetHashAndReset();
                        }
                        size = headers.ContentLength;
                    }
                    else throw new InvalidDataException("更新包响应状态异常");
                    if (size > MaximumPackageBytes) throw new InvalidDataException("更新包超过允许大小");
                    progress?.Report(new(output.Position, size));
                    await CopyPackageAsync(response.Content, output, hash, buffer, size, progress, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (attempt < MaxReconnects && !token.IsCancellationRequested &&
                    ex is TimeoutException or OperationCanceledException or
                        HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError })
                {
                    progress?.Report(new(output.Position, size, attempt + 1));
                    await Task.Delay(750, token).ConfigureAwait(false);
                }
            }

            await output.FlushAsync(token).ConfigureAwait(false);
            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expectedHash),
                    Convert.FromHexString(actualHash)))
            {
                throw new InvalidDataException("更新包 SHA-256 校验失败");
            }

            return actualHash;
        }
        catch
        {
            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }

            throw;
        }
    }

    private async Task CopyPackageAsync(HttpContent content, FileStream output, IncrementalHash hash, byte[] buffer,
        long? size, IProgress<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var lastReport = Environment.TickCount64;
        while (true)
        {
            int count;
            try
            {
                // ResponseHeadersRead ends HttpClient.Timeout at the headers. Bound each network read separately.
                idle.CancelAfter(ReadTimeout);
                count = await input.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("更新包下载长时间没有收到数据", ex);
            }
            catch (IOException ex)
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "更新包下载中断", ex);
            }
            if (count == 0)
            {
                if (output.Position < size)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "更新包下载不完整");
                progress?.Report(new(output.Position, size));
                return;
            }
            if (output.Position + count > MaximumPackageBytes || output.Position + count > size)
                throw new InvalidDataException("更新包超过允许大小");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            var now = Environment.TickCount64;
            if (now - lastReport >= 250)
            {
                progress?.Report(new(output.Position, size));
                lastReport = now;
            }
        }
    }

    public static ClaudeDamnUpdate? SelectUpdate(string releasesJson, Version installedVersion)
    {
        const string prefix = InstallationIdentity.Id + "-v";
        using var document = JsonDocument.Parse(releasesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GitHub Release 响应格式无效");
        }

        ClaudeDamnUpdate? selected = null;
        Version? selectedVersion = null;
        var notes = new SortedDictionary<Version, string>(Comparer<Version>.Create((a, b) => b.CompareTo(a)));
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean() ||
                release.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean() ||
                !TryGetString(release, "tag_name", out var tag))
            {
                continue;
            }

            if (!tag.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var number = tag[prefix.Length..];
            if (!VersionSuffix.IsMatch(number) || !Version.TryParse(number, out var version) ||
                version <= installedVersion)
            {
                continue;
            }

            notes[version] = TryGetString(release, "body", out var body) ? NotesForUser(body) : "";
            if (selectedVersion is not null && version <= selectedVersion) continue;

            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array ||
                !TryGetAsset(assets, $"{InstallationIdentity.Id}-{number}-windows-x64.zip", out var packageUri) ||
                !TryGetAsset(assets, "SHA256SUMS-release.txt", out var checksumsUri) ||
                !TryGetString(release, "html_url", out var releaseUrl) ||
                !Uri.TryCreate(releaseUrl, UriKind.Absolute, out var releaseUri) ||
                releaseUri.Host != "github.com" || releaseUri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            selected = new ClaudeDamnUpdate(
                number,
                $"{InstallationIdentity.Id}-{number}-windows-x64.zip",
                packageUri,
                checksumsUri,
                releaseUri);
            selectedVersion = version;
        }

        if (selected is null) return null;
        // An update can skip versions. What those changed applies too, so their notes are shown as well.
        var shown = notes.Where(entry => entry.Key <= selectedVersion && entry.Value.Length > 0).ToArray();
        return selected with
        {
            Notes = string.Join("\n\n", shown.Select(entry => shown.Length == 1 && entry.Key == selectedVersion
                ? entry.Value : $"# v{entry.Key}\n\n{entry.Value}")),
            Summary = notes[selectedVersion!].Split('\n').FirstOrDefault(line => line.StartsWith("## ", StringComparison.Ordinal))?[3..].Trim() ?? ""
        };
    }

    // The last section explains how to download and update. Someone reading this in the app is already doing that.
    private static string NotesForUser(string body)
    {
        var text = body.Replace("\r\n", "\n").Trim();
        var end = ("\n" + text).IndexOf("\n## 更新方式", StringComparison.Ordinal);
        return end < 0 ? text : text[..Math.Max(end - 1, 0)].TrimEnd();
    }

    public static string ParseChecksum(string checksumsText, string packageName)
    {
        var matches = checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 &&
                            parts[1].TrimStart('*').Equals(packageName, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1 || !Regex.IsMatch(matches[0][0], "^[0-9a-fA-F]{64}$"))
        {
            throw new InvalidDataException("Release 校验清单缺少唯一且有效的更新包 SHA-256");
        }

        return matches[0][0].ToUpperInvariant();
    }

    private async Task<string> DownloadChecksumAsync(ClaudeDamnUpdate update, CancellationToken cancellationToken)
    {
        using var response = await GetReleaseAssetAsync(update.ChecksumsUri, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 65536)
        {
            throw new InvalidDataException("Release 校验清单超过允许大小");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[65537];
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
        if (count > 65536)
        {
            throw new InvalidDataException("Release 校验清单超过允许大小");
        }

        return ParseChecksum(System.Text.Encoding.UTF8.GetString(buffer, 0, count).TrimStart('\uFEFF'), update.PackageName);
    }

    private static bool TryGetAsset(JsonElement assets, string name, out Uri uri)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (TryGetString(asset, "name", out var assetName) && assetName == name &&
                TryGetString(asset, "browser_download_url", out var url) &&
                Uri.TryCreate(url, UriKind.Absolute, out var candidate) &&
                candidate.Scheme == Uri.UriSchemeHttps && candidate.Host == "github.com")
            {
                uri = candidate;
                return true;
            }
        }

        uri = null!;
        return false;
    }

    private static bool TryGetString(JsonElement element, string property, out string value)
    {
        if (element.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String)
        {
            value = item.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static void ValidateGitHubUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com" ||
            !uri.AbsolutePath.Contains($"/{Repository}/releases/download/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("更新资产必须来自 GitHub HTTPS Release");
        }
    }

    // Retry only a failed connection, before handing a response stream to the
    // caller. Keep HTTPS, certificate validation and redirect checks on both attempts.
    private async Task<HttpResponseMessage> GetWithRetryAsync(Uri uri, HttpCompletionOption completion, CancellationToken token,
        long offset = 0)
    {
        async Task<HttpResponseMessage> SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            return await _httpClient.SendAsync(request, completion, token).ConfigureAwait(false);
        }
        try { return await SendAsync().ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.HttpRequestError is
            HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError)
        {
            await Task.Delay(750, token);
            return await SendAsync().ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> GetReleaseAssetAsync(Uri uri, CancellationToken cancellationToken, long offset = 0)
    {
        var currentUri = uri;
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            var response = await GetWithRetryAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken, offset)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or > 399)
            {
                var responseUri = response.RequestMessage?.RequestUri;
                if (responseUri is null || responseUri.Scheme != Uri.UriSchemeHttps ||
                    !DownloadHosts.Contains(responseUri.Host))
                {
                    response.Dispose();
                    throw new HttpRequestException("GitHub Release 下载最终地址不在允许的 HTTPS 域名内");
                }

                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || redirect == 5)
            {
                throw new HttpRequestException("GitHub Release 下载重定向无效或过多");
            }

            currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (currentUri.Scheme != Uri.UriSchemeHttps || !DownloadHosts.Contains(currentUri.Host))
            {
                throw new HttpRequestException("GitHub Release 下载重定向目标不在允许的 HTTPS 域名内");
            }
        }

        throw new HttpRequestException("GitHub Release 下载重定向超过限制");
    }
}
