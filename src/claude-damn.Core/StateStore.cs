using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

public sealed class ClaudeDamnStateStore
{
    private static readonly Regex IpPattern = new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);
    private static readonly Regex Ipv6CandidatePattern = new(@"(?<![0-9a-fA-F:])(?:[0-9a-fA-F]{0,4}:){2,7}[0-9a-fA-F]{0,4}(?:\.\d{1,3}){0,3}(?![0-9a-fA-F:])", RegexOptions.Compiled);
    private readonly string _path;

    public ClaudeDamnStateStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id,
            "state.json");
    }

    public ClaudeDamnState Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new ClaudeDamnState(false, string.Empty, null, null);
            }

            var state = JsonSerializer.Deserialize<ClaudeDamnState>(
                File.ReadAllText(_path));
            return state ?? new ClaudeDamnState(false, string.Empty, null, null);
        }
        catch
        {
            return new ClaudeDamnState(false, "状态文件无法读取", null, null);
        }
    }

    public void Save(ClaudeDamnState state)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _path + ".tmp";
        var safe = state with
        {
            TripReason = state.Blocked ? Sanitize(state.TripReason) : string.Empty,
            BlockUnconfirmed = state.Blocked && state.BlockUnconfirmed,
            BlockedAt = state.Blocked ? state.BlockedAt : null
        };
        safe = state.CliBlocked
            ? safe with { CliTripReason = Sanitize(state.CliTripReason ?? string.Empty) }
            : safe.WithoutCliBlock();
        File.WriteAllText(temporary, JsonSerializer.Serialize(safe, new JsonSerializerOptions
        {
            WriteIndented = true
        }));
        File.Move(temporary, _path, true);
    }

    internal static string Sanitize(string text)
    {
        var maskedV6 = Ipv6CandidatePattern.Replace(text, match =>
            IPAddress.TryParse(match.Value, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
                ? "<IP>"
                : match.Value);
        return IpPattern.Replace(maskedV6, "<IP>");
    }
}

