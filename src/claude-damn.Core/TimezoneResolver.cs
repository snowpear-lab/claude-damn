using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

public sealed record TimezoneResolution(
    string IanaId,
    string WindowsId,
    string Source,
    string ExitIp,
    string ExitCountry)
{
    public bool Matches(string ip, string country) =>
        ExitIp == ip && string.Equals(ExitCountry, country, StringComparison.OrdinalIgnoreCase);
}

public static class CountryDefaults
{
    private static readonly IReadOnlyDictionary<string, string> CountryLocales =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["US"] = "en-US",
            ["JP"] = "ja-JP",
            ["TW"] = "zh-TW",
            ["HK"] = "zh-HK",
            ["SG"] = "en-SG",
            ["GB"] = "en-GB",
            ["DE"] = "de-DE",
            ["FR"] = "fr-FR",
            ["KR"] = "ko-KR",
            ["AU"] = "en-AU",
            ["CA"] = "en-CA",
            ["MY"] = "ms-MY"
        };

    public static string GetExpectedLocale(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return "en-US";
        }

        return CountryLocales.TryGetValue(countryCode.Trim(), out var locale) ? locale : "en-US";
    }
}

public static class WindowsTimezoneMapper
{
    private static readonly IReadOnlyDictionary<string, string> FallbackMappings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["America/Los_Angeles"] = "Pacific Standard Time",
            ["America/Denver"] = "Mountain Standard Time",
            ["America/Chicago"] = "Central Standard Time",
            ["America/New_York"] = "Eastern Standard Time",
            ["America/Toronto"] = "Eastern Standard Time",
            ["America/Vancouver"] = "Pacific Standard Time",
            ["America/Sao_Paulo"] = "E. South America Standard Time",
            ["Europe/London"] = "GMT Standard Time",
            ["Europe/Paris"] = "Romance Standard Time",
            ["Europe/Berlin"] = "W. Europe Standard Time",
            ["Europe/Moscow"] = "Russian Standard Time",
            ["Asia/Tokyo"] = "Tokyo Standard Time",
            ["Asia/Seoul"] = "Korea Standard Time",
            ["Asia/Shanghai"] = "China Standard Time",
            ["Asia/Taipei"] = "Taipei Standard Time",
            ["Asia/Hong_Kong"] = "China Standard Time",
            ["Asia/Singapore"] = "Singapore Standard Time",
            ["Asia/Kuala_Lumpur"] = "Singapore Standard Time",
            ["Asia/Kolkata"] = "India Standard Time",
            ["Australia/Sydney"] = "AUS Eastern Standard Time",
            ["Australia/Melbourne"] = "AUS Eastern Standard Time",
            ["Pacific/Auckland"] = "New Zealand Standard Time"
        };

    [DllImport("icu.dll", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ucal_getWindowsTimeZoneID(
        string iana,
        int length,
        StringBuilder windowsId,
        int capacity,
        ref int error);

    public static bool TryMap(string? ianaId, out string windowsId)
    {
        windowsId = string.Empty;
        if (string.IsNullOrWhiteSpace(ianaId))
        {
            return false;
        }

        var trimmed = ianaId.Trim();
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(trimmed, out var converted) &&
            !string.IsNullOrWhiteSpace(converted))
        {
            windowsId = converted;
            return true;
        }

        if (FallbackMappings.TryGetValue(trimmed, out var fallback))
        {
            windowsId = fallback;
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var buffer = new StringBuilder(128);
                var error = 0;
                var len = ucal_getWindowsTimeZoneID(trimmed, trimmed.Length, buffer, buffer.Capacity, ref error);
                if (error <= 0 && len > 0 && len < buffer.Capacity)
                {
                    windowsId = buffer.ToString();
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    public static bool IsKnownWindowsId(string? windowsId)
    {
        if (string.IsNullOrWhiteSpace(windowsId))
        {
            return false;
        }

        return TimeZoneInfo.GetSystemTimeZones()
            .Any(zone => string.Equals(zone.Id, windowsId, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class ExitTimezoneResolver(HttpClient client)
{
    // Use the provider's observed address, never a country default or an IP supplied in the URL.
    public async Task<TimezoneResolution?> ResolveAsync(string exitIp, string exitCountry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ClaudeEgress.IsPublicTarget(exitIp) || !WindowsEnvironmentProbe.ValidCountryCode(exitCountry))
            return null;

        foreach (var (url, countryField) in new[] { ("https://ipinfo.io/json", "country"), ("https://ipwho.is/", "country_code") })
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("claude-damn/2.0");
                using var response = await client.SendAsync(request, attempt.Token);
                if (!response.IsSuccessStatusCode) continue;
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(attempt.Token));
                var root = json.RootElement;
                if (root.TryGetProperty("success", out var success) && success.ValueKind != JsonValueKind.True ||
                    !root.TryGetProperty("ip", out var ip) || ip.GetString() != exitIp ||
                    !root.TryGetProperty(countryField, out var country) ||
                    !string.Equals(country.GetString(), exitCountry, StringComparison.OrdinalIgnoreCase) ||
                    !root.TryGetProperty("timezone", out var zone)) continue;
                if (zone.ValueKind == JsonValueKind.Object && zone.TryGetProperty("id", out var id)) zone = id;
                if (zone.GetString()?.Trim() is { Length: > 0 and <= 128 } iana &&
                    !iana.Any(char.IsControl) && WindowsTimezoneMapper.TryMap(iana, out var windows) &&
                    WindowsTimezoneMapper.IsKnownWindowsId(windows))
                    return new(iana, windows, request.RequestUri!.Host, exitIp, exitCountry);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or JsonException) { }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }
}
