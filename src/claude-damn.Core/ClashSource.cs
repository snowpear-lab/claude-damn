using System.Diagnostics;

namespace ClaudeDamn.Core;

/// <summary>Where the selected Clash client keeps the settings of its running core.</summary>
/// <param name="Files">Tried in order. The first ones describe the running core.</param>
/// <param name="Pipes">Start of the name of its control pipe, or null.</param>
public sealed record ClashSource(string Mode, string Folder, IReadOnlyList<string> Files, string? Pipes)
{
    public bool IsVerge => Mode == ProxyClientModes.ClashVerge;
    public IEnumerable<string> Paths => Files.Select(file => Path.Combine(Folder, file));

    public static ClashSource For(ClaudeDamnConfig config) =>
        For(config, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Running());

    /// <param name="running">The Clash client that runs now, for the automatic mode. Null when none does.</param>
    internal static ClashSource For(ClaudeDamnConfig config, string roaming, string? running)
    {
        var mode = ProxyClientModes.Normalize(config.ProxyClientMode);
        var custom = string.IsNullOrWhiteSpace(config.ClashFolder) ? null : config.ClashFolder;
        if (mode is not (ProxyClientModes.ClashNyanpasu or ProxyClientModes.MihomoParty))
            mode = mode == ProxyClientModes.Auto ? Recognize(custom) ?? running ?? ProxyClientModes.ClashVerge : ProxyClientModes.ClashVerge;
        return mode switch
        {
            ProxyClientModes.MihomoParty => new(mode, custom ?? Path.Combine(roaming, "mihomo-party"),
                [@"work\config.yaml", "mihomo.yaml"], @"MihomoParty\mihomo"),
            ProxyClientModes.ClashNyanpasu => new(mode, custom ?? Nyanpasu(roaming),
                ["clash-config.yaml", "clash-guard-overrides.yaml"], null),
            _ => new(mode, custom ?? ClashInspector.FindClashVergeDir(), ["clash-verge.yaml", "config.yaml"], "verge-mihomo-")
        };
    }

    // Version 1 keeps its files in a folder below the one named after the app.
    private static string Nyanpasu(string roaming)
    {
        var root = Path.Combine(roaming, "Clash Nyanpasu");
        var nested = Path.Combine(root, "config");
        return Directory.Exists(nested) ? nested : root;
    }

    private static string? Recognize(string? folder) => folder == null ? null
        : File.Exists(Path.Combine(folder, "mihomo.yaml")) ? ProxyClientModes.MihomoParty
        : File.Exists(Path.Combine(folder, "clash-guard-overrides.yaml")) ? ProxyClientModes.ClashNyanpasu
        : null;

    // Names of the apps, not of their cores: v2rayN and others also run a program called mihomo.
    internal static readonly string[] PartyPrograms = ["mihomo-party", "Mihomo Party", "Clash Party"];
    internal static readonly string[] NyanpasuPrograms = ["Clash Nyanpasu", "clash-nyanpasu"];

    private static string? Running() => IsRunning("verge-mihomo") ? ProxyClientModes.ClashVerge
        : IsRunning(PartyPrograms) ? ProxyClientModes.MihomoParty
        : IsRunning(NyanpasuPrograms) ? ProxyClientModes.ClashNyanpasu
        : null;

    public static bool IsVergeRunning() => IsRunning("clash-verge", "verge-mihomo", "verge-mihomo-alpha");

    internal static bool IsRunning(params string[] names)
    {
        foreach (var name in names)
        {
            var found = Process.GetProcessesByName(name);
            foreach (var process in found) process.Dispose();
            if (found.Length > 0) return true;
        }
        return false;
    }
}
