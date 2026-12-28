using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace ClaudeDamn.Core;

public sealed record ClaudeInstallation(
    string PackageFamilyName,
    string PackageFullName,
    string PackageInstallLocation,
    IReadOnlyList<string> ExecutablePaths,
    string ActiveDataPath,
    string? MsixDataPath)
{
    public IReadOnlyList<string> NetworkPaths { get; init; } = ExecutablePaths;
    public IReadOnlyList<string> GatewayPaths { get; init; } = ExecutablePaths;
    // Standalone CLI binaries the user chose to route through the independent gateway.
    public IReadOnlyList<string> GatewayCliPaths { get; init; } = [];
    public IReadOnlyList<string> GatewayToolPaths { get; init; } = [];
    // Every folder Desktop may have used. A bundled Code left in an old one still needs its network rules.
    public IReadOnlyList<string> DataPaths { get; init; } = MsixDataPath is null ? [ActiveDataPath] : [ActiveDataPath, MsixDataPath];
}

public static class ClaudeInstallDiscovery
{
    private static readonly object DiscoveryCacheLock = new();
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromSeconds(60);
    private static ClaudeInstallation? _cachedInstallation;
    private static DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;

    internal static void ClearDiscoveryCache()
    {
        lock (DiscoveryCacheLock)
        {
            _cachedInstallation = null;
            _cachedAtUtc = DateTimeOffset.MinValue;
        }
    }

    public static ClaudeInstallation Discover(bool forceRefresh = false)
    {
        if (!forceRefresh)
        {
            lock (DiscoveryCacheLock)
            {
                if (_cachedInstallation is not null &&
                    DateTimeOffset.UtcNow - _cachedAtUtc < DiscoveryCacheTtl)
                {
                    return _cachedInstallation;
                }
            }
        }

        var roots = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        foreach (var candidateRoot in new[]
                 {
                     Path.Combine(localAppData, "AnthropicClaude"),
                     Path.Combine(localAppData, "Programs", "Claude")
                 })
        {
            if (File.Exists(Path.Combine(candidateRoot, "Claude.exe")))
            {
                roots.Add(candidateRoot);
            }
        }

        var classic = roots.Count > 0;
        var (packageFamilyName, packageFullName, packageInstallLocation) = TryFindMsixPackage();
        if (!string.IsNullOrWhiteSpace(packageInstallLocation) && Directory.Exists(packageInstallLocation))
        {
            roots.Add(packageInstallLocation);
            // A moved MSIX package keeps its registered path on the system drive, but
            // QueryFullProcessImageName reports the actual volume. Cover both in WFP and the relay.
            var physical = ResolvePackageRoot(packageInstallLocation, packageFullName);
            if (physical != null) roots.Add(physical);
        }

        var executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            try
            {
                foreach (var exe in Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories))
                {
                    executables.Add(Path.GetFullPath(exe));
                }
            }
            catch
            {
            }
        }

        var msixDataPath = FindMsixDataPath(localAppData, packageFamilyName);
        var legacyDataPath = Path.Combine(appData, "Claude");
        var activeDataPath = SelectDataPath(classic, legacyDataPath, msixDataPath, localAppData);
        var dataPaths = new[] { activeDataPath, legacyDataPath, msixDataPath, PackagedCopy(localAppData, msixDataPath) }
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var desktopPaths = executables.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var discovered = WithCurrentGatewayPaths(new ClaudeInstallation(
            packageFamilyName,
            packageFullName,
            packageInstallLocation,
            desktopPaths,
            activeDataPath,
            msixDataPath)
        {
            NetworkPaths = IsolationAudit.NetworkTargets(desktopPaths,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), appData, activeDataPath)
                .Concat(CliLocations.Find().Select(item => item.Program))
                .Concat(dataPaths.SelectMany(IsolationAudit.BundledCodePaths)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            DataPaths = dataPaths
        }, SelectedRules());

        lock (DiscoveryCacheLock)
        {
            _cachedInstallation = discovered;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        return discovered;
    }

    // Package discovery can stay cached, but Desktop may download a new bundled Code at any time.
    // List only its version folders so the gateway notices without waiting for the cache to expire.
    public static ClaudeInstallation DiscoverForGateway(bool forceRefresh) =>
        forceRefresh ? Discover(forceRefresh: true) : WithCurrentGatewayPaths(Discover(), SelectedRules());

    private sealed record Selection(GatewayCliScope Cli, IReadOnlyList<string> Tools);
    private static volatile Selection _selection = new(GatewayCliScope.Off, []);

    // Keep both sets from one read. A transient file error must not lift previously verified restrictions.
    private static Selection SelectedRules(ClaudeDamnConfigStore? store = null)
    {
        var config = (store ?? new ClaudeDamnConfigStore()).Load(out var fingerprint);
        if (fingerprint == ClaudeDamnConfigStore.InvalidFingerprint) return _selection;
        var selection = new Selection(config.CliScope, config.GatewayToolPaths ?? []);
        _selection = selection;
        return selection;
    }

    private static ClaudeInstallation WithCurrentGatewayPaths(ClaudeInstallation install, Selection selection) =>
        WithCurrentGatewayPaths(install, CliPaths(selection.Cli, T3CodeLauncher.HasDedicatedCopy()), selection.Tools);

    internal static GatewayCliScope SelectedCliScope(ClaudeDamnConfigStore? store = null) => SelectedRules(store).Cli;

    public static IReadOnlyList<string> SelectedCliPaths(ClaudeDamnConfigStore? store = null) =>
        CliPaths(SelectedCliScope(store), T3CodeLauncher.HasDedicatedCopy());

    internal static IReadOnlyList<string> CliPaths(GatewayCliScope scope, bool hasDedicatedCopy) => scope switch
    {
        GatewayCliScope.All => ClaudeCliLauncher.InstalledPaths(),
        // WFP cannot identify a missing file. Listing it would fail the whole binding and cut Desktop too.
        GatewayCliScope.T3Only when hasDedicatedCopy => [T3CodeLauncher.DedicatedExecutable],
        _ => []
    };

    internal static ClaudeInstallation WithCurrentGatewayPaths(ClaudeInstallation install,
        IReadOnlyList<string>? cliPaths = null, IReadOnlyList<string>? toolPaths = null)
    {
        cliPaths ??= [];
        toolPaths ??= [];
        var paths = install.ExecutablePaths.Concat(install.DataPaths.SelectMany(IsolationAudit.BundledCodePaths));
        return install with
        {
            GatewayPaths = paths.Concat(cliPaths).Concat(toolPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            GatewayToolPaths = toolPaths,
            GatewayCliPaths = cliPaths
        };
    }

    internal static string? ResolvePackageRoot(string registeredPath, string packageFullName)
    {
        try
        {
            if (!string.Equals(Path.GetFileName(registeredPath), packageFullName, StringComparison.OrdinalIgnoreCase))
                return null;
            // Reading the junction itself works without listing the protected WindowsApps parent.
            var target = Directory.ResolveLinkTarget(registeredPath, returnFinalTarget: false);
            return target is DirectoryInfo directory && directory.Exists &&
                !directory.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                directory.Name.Equals(packageFullName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(directory.Parent?.Name, "WindowsApps", StringComparison.OrdinalIgnoreCase)
                ? directory.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The folder the installed Desktop works in. The classic version uses %APPDATA%\Claude. Windows gives the packaged one
    /// a copy of that folder, which it later leaves for Claude-Data with a note behind. Old folders can remain in all places.
    /// </summary>
    internal static string SelectDataPath(bool classic, string legacy, string? moved, string localAppData)
    {
        if (classic || PackagedCopy(localAppData, moved) is not { } copy) return legacy;
        bool Noted(string what) => File.Exists(Path.Combine(copy, $".user-data-{what}.{Path.GetFileName(moved)!.ToLowerInvariant()}"));
        if (Noted("back")) return copy;
        if (Noted("left")) return moved!;
        if (File.Exists(Path.Combine(copy, "Local State")) || Directory.Exists(copy) && !Directory.Exists(moved)) return copy;
        // Claude-Data itself stays when an account switch has just moved the data out of it.
        return Directory.Exists(Path.GetDirectoryName(moved)) || !Directory.Exists(legacy) ? moved! : legacy;
    }

    private static string? PackagedCopy(string localAppData, string? moved) => string.IsNullOrWhiteSpace(moved) ? null
        : Path.Combine(localAppData, "Packages", Path.GetFileName(moved), "LocalCache", "Roaming", "Claude");

    public static string? FindMsixDataPath(string? localAppData = null, string? packageFamilyName = null)
    {
        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var msixRoot = Path.Combine(localAppData, "Claude-Data");
        if (!string.IsNullOrWhiteSpace(packageFamilyName))
        {
            // In lower case, as Claude writes it. A switch creates this folder anew.
            return Path.Combine(msixRoot, packageFamilyName.ToLowerInvariant());
        }

        if (!Directory.Exists(msixRoot))
        {
            return null;
        }

        try
        {
            var candidates = Directory.GetDirectories(msixRoot, "claude_*", SearchOption.TopDirectoryOnly);
            return candidates.Length == 1 ? candidates[0] : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? FindClaudeLaunchTarget()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var exe in new[]
                 {
                     Path.Combine(localAppData, "AnthropicClaude", "Claude.exe"),
                     Path.Combine(localAppData, "Programs", "Claude", "Claude.exe")
                 })
        {
            if (File.Exists(exe))
            {
                return exe;
            }
        }

        var install = Discover();
        if (!string.IsNullOrWhiteSpace(install.PackageFamilyName) &&
            !string.IsNullOrWhiteSpace(install.PackageInstallLocation))
        {
            var appId = TryReadAppxApplicationId(install.PackageInstallLocation);
            if (!string.IsNullOrWhiteSpace(appId))
            {
                return $"shell:AppsFolder\\{install.PackageFamilyName}!{appId}";
            }
        }

        return null;
    }

    public static IReadOnlyList<string> ResolveWfpTargetPaths(
        IReadOnlyList<string> discoveredPaths,
        IReadOnlyList<string>? extraPaths = null,
        Func<string, bool>? isAllowedExtraPath = null)
    {
        var canonical = (discoveredPaths ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (canonical.Length > 0)
        {
            return canonical;
        }

        var validator = isAllowedExtraPath ?? IsAllowedClaudeProgramPath;
        return (extraPaths ?? Array.Empty<string>())
            .Where(validator)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsAllowedClaudeProgramPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path))
        {
            return false;
        }

        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\AnthropicClaude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\Programs\\Claude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\Claude\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\WindowsApps\\Claude_", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadAppxApplicationId(string installLocation)
    {
        try
        {
            var manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            var doc = XDocument.Load(manifestPath);
            var appElement = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application");
            return appElement?.Attribute("Id")?.Value?.Trim();
        }
        catch
        {
            return null;
        }
    }

    public static string? TryExtractPackageFamilyName(string? packageFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName))
        {
            return null;
        }

        var parts = packageFullName.Trim().Split('_');
        if (parts.Length < 5 || string.IsNullOrWhiteSpace(parts[0]))
        {
            return null;
        }

        var publisherId = parts[^1];
        if (publisherId.Length < 8 || !publisherId.All(char.IsLetterOrDigit))
        {
            return null;
        }

        return $"{parts[0]}_{publisherId}";
    }

    private static (string FamilyName, string FullName, string InstallLocation) TryFindMsixPackage()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        var fromRegistry = TryFindMsixPackageFromRegistry();
        if (!string.IsNullOrWhiteSpace(fromRegistry.FamilyName))
        {
            return fromRegistry;
        }

        // Only fall back to PowerShell if Registry did not contain a valid Claude MSIX entry
        try
        {
            const string script =
                "$pkg = Get-AppxPackage -Name 'Claude' -ErrorAction SilentlyContinue | Select-Object -First 1; " +
                "if (-not $pkg) { $pkg = Get-AppxPackage -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '*Claude*' -or $_.PackageFamilyName -like '*Claude*' } | Select-Object -First 1 }; " +
                "if ($pkg) { Write-Output ($pkg.PackageFamilyName + '|' + $pkg.PackageFullName + '|' + $pkg.InstallLocation) }";
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (string.Empty, string.Empty, string.Empty);
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(true); } catch { }
                return (string.Empty, string.Empty, string.Empty);
            }

            var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                return (string.Empty, string.Empty, string.Empty);
            }

            var parts = firstLine.Split('|');
            if (parts.Length >= 3)
            {
                return (parts[0].Trim(), parts[1].Trim(), parts[2].Trim());
            }
        }
        catch
        {
        }

        return (string.Empty, string.Empty, string.Empty);
    }

    private static (string FamilyName, string FullName, string InstallLocation) TryFindMsixPackageFromRegistry()
    {
        try
        {
            const string packagesSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using var root = Registry.CurrentUser.OpenSubKey(packagesSubKey, writable: false);
            if (root is null)
            {
                return (string.Empty, string.Empty, string.Empty);
            }

            var names = root.GetSubKeyNames();
            var candidates = names
                .Where(n => n.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase))
                .Concat(names.Where(n =>
                    !n.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase) &&
                    n.Contains("Claude", StringComparison.OrdinalIgnoreCase)))
                .ToArray();

            foreach (var fullName in candidates)
            {
                using var pkgKey = root.OpenSubKey(fullName, writable: false);
                var installLocation = pkgKey?.GetValue("PackageRootFolder") as string;
                if (string.IsNullOrWhiteSpace(installLocation) || !Directory.Exists(installLocation))
                {
                    continue;
                }

                var familyName = TryExtractPackageFamilyName(fullName);
                if (!string.IsNullOrWhiteSpace(familyName))
                {
                    return (familyName, fullName, installLocation.Trim());
                }
            }
        }
        catch
        {
        }

        return (string.Empty, string.Empty, string.Empty);
    }
}

/// <summary>
/// Windows Filtering Platform (WFP) kernel-level TUN-only outbound lock for Claude Desktop.
/// Restricts IPv4/IPv6 ALE_AUTH_CONNECT outbound traffic of Claude executables and MSIX package SID
/// strictly to the verified VPN/TUN interface LUID.
/// </summary>
public sealed class WfpNetworkPolicy : IDisposable
{
    private static readonly Guid ClaudeDamnSublayerKey = new("7c4a9e31-4f82-4d1b-9a25-83e1c6b04d2f");
    private static readonly Guid PackageIdField = new("71bc78fa-f17c-4997-a602-6abb261f351c");
    private static readonly Guid AppIdField = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    private static readonly Guid NextHopField = new("93ae8f5b-7f6f-4719-98c8-14e97429ef04");
    private static readonly Guid FlagsField = new("632ce23b-5167-435c-86d7-e903684aa80c");
    private static readonly Guid RemoteAddressField = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private static readonly Guid RemotePortField = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    private static readonly Guid ProtocolField = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    private static readonly Guid LayerAleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    private static readonly Guid LayerAleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");

    private const uint ErrorMissingFilter = 0x80320003;
    private const uint ErrorMissingSublayer = 0x80320007;
    private const uint FlagPersistent = 1;
    private const uint FlagDisabled = 0x20;
    private const uint FlagClearActionRight = 8;
    private const uint ActionBlock = 0x1001;
    private const uint ActionPermit = 0x1002;
    private const int TypeUInt8 = 1;
    private const int TypeUInt16 = 2;
    private const int TypeUInt32 = 3;
    private const int TypeUInt64 = 4;
    private const int TypeByteBlob = 12;
    private const int TypeSid = 13;
    private const int MatchEqual = 0;
    private const int MatchFlagsAllSet = 6;
    private const int MatchFlagsNoneSet = 8;
    private const uint ConditionFlagLoopback = 1;

    private readonly Guid _sublayerKey;
    private readonly uint _persistence;
    private IntPtr _engine;

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayData
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByteBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConditionValue
    {
        public int Type;
        public IntPtr Data;

        public ConditionValue(int type, IntPtr data)
        {
            Type = type;
            Data = data;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterCondition
    {
        public Guid Field;
        public int Match;
        public ConditionValue Value;

        public FilterCondition(Guid field, int match, ConditionValue value)
        {
            Field = field;
            Match = match;
            Value = value;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SublayerStruct
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public ByteBlob ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterAction
    {
        public uint Type;
        public Guid Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionStruct
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public uint TransactionWaitMilliseconds;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FilterContext
    {
        [FieldOffset(0)] public ulong Raw;
        [FieldOffset(0)] public Guid Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterStruct
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public ByteBlob ProviderData;
        public Guid Layer;
        public Guid Sublayer;
        public ConditionValue Weight;
        public uint ConditionCount;
        public IntPtr Conditions;
        public FilterAction Action;
        public FilterContext Context;
        public IntPtr Reserved;
        public ulong Id;
        public ConditionValue EffectiveWeight;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmEngineOpen0(
        string? server,
        uint authentication,
        IntPtr identity,
        ref SessionStruct session,
        out IntPtr handle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr handle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr handle, uint flags);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr handle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr handle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(IntPtr handle, ref SublayerStruct layer, byte[] security);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerGetByKey0(IntPtr handle, ref Guid key, out IntPtr layer);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerDeleteByKey0(IntPtr handle, ref Guid key);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(IntPtr handle, ref FilterStruct filter, byte[] security, out ulong id);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteByKey0(IntPtr handle, ref Guid key);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterGetByKey0(IntPtr handle, ref Guid key, out IntPtr filter);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr memory);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmGetAppIdFromFileName0(string path, out IntPtr appId);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceGuidToLuid(ref Guid guid, out ulong luid);

    public WfpNetworkPolicy() : this(ClaudeDamnSublayerKey, false)
    {
    }

    // The helper may be forwarding live traffic during a self-test. Only deny
    // its loopback connections to the exclusive listener held by that test.
    private readonly ushort _probePort;
    public static WfpNetworkPolicy OpenLoopbackTest(ushort port) => port == 0
        ? throw new ArgumentOutOfRangeException(nameof(port)) : new(Guid.NewGuid(), true, port);

    // Persistent IPv4/IPv6 blocks remain if the Helper exits. Only the narrow permit
    // belongs to a dynamic session, in the same sublayer as those blocks.
    private const int GatewayKeyBase = 0x4000;
    public static WfpNetworkPolicy OpenGatewayPermit(ClaudeInstallation install)
    {
        if (!GatewayTools.FilesValid(install.GatewayToolPaths)) throw new InvalidOperationException(GatewayTools.NotBound);
        var session = new WfpNetworkPolicy(ClaudeDamnSublayerKey, true);
        try
        {
            var descriptor = new RawSecurityDescriptor("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x80;;;AU)");
            var security = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(security, 0);
            WithIdentities(install.PackageFamilyName, install.GatewayPaths, identities =>
            {
                if (identities.Length == 0 || session.ReadMetadata() != (identities.Length, 2))
                    throw new InvalidOperationException("缺少独立网关的 WFP 双栈阻断");
                session.InTransaction(() =>
                {
                    for (var i = 0; i < identities.Length; i++)
                        session.AddFilter(GatewayKeyBase + i, 1, identities[i], 0, security);
                });
            });
            if (!session.GatewayVerified(install)) throw new InvalidOperationException("独立网关 WFP 复核失败");
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    public bool GatewayVerified(ClaudeInstallation install)
    {
        if (_persistence != 0 || _sublayerKey != ClaudeDamnSublayerKey) return false;
        var valid = false;
        WithIdentities(install.PackageFamilyName, install.GatewayPaths, identities =>
        {
            valid = identities.Length > 0 && ReadMetadata() == (identities.Length, 2);
            for (var i = 0; i < identities.Length && valid; i++)
                valid = CheckFilter(i * 2, 2, identities[i], 0, FlagPersistent) &&
                    CheckFilter(i * 2 + 1, 2, identities[i], 0, FlagPersistent) &&
                    CheckFilter(GatewayKeyBase + i, 1, identities[i], 0);
        });
        return valid;
    }

    private WfpNetworkPolicy(Guid sublayerKey, bool temporary, ushort probePort = 0)
    {
        _probePort = probePort;
        _sublayerKey = sublayerKey;
        _persistence = temporary ? 0u : FlagPersistent;
        var session = new SessionStruct { Flags = temporary ? 1u : 0u };
        Check(FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out _engine), "FwpmEngineOpen0");
    }

    public static ulong InterfaceLuid(Guid adapterGuid)
    {
        Check(ConvertInterfaceGuidToLuid(ref adapterGuid, out var luid), "ConvertInterfaceGuidToLuid");
        return luid;
    }

    public void Apply(string? packageFamilyName, IReadOnlyList<string> paths, ulong interfaceLuid, bool allowLoopback = false)
    {
        if (interfaceLuid == 0) throw new ArgumentException("需要有效的 TUN 接口 LUID");
        ApplyCore(packageFamilyName, paths, interfaceLuid, allowLoopback ? 6 : 4);
    }

    // During tunnel startup and shutdown there must be no permit slots, even for an old VPN.
    public void BlockAll(string? packageFamilyName, IReadOnlyList<string> paths) =>
        ApplyCore(packageFamilyName, paths, 0, 2);

    private void ApplyCore(string? packageFamilyName, IReadOnlyList<string> paths, ulong interfaceLuid, int perIdentity)
    {
        if (paths is null || paths.Count == 0)
        {
            throw new ArgumentException("必须提供至少一个 Claude 可执行文件路径");
        }

        var descriptor = new RawSecurityDescriptor("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x80;;;AU)");
        var security = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(security, 0);

        WithIdentities(packageFamilyName, paths, identities =>
        {
            InTransaction(() =>
            {
                DeleteCore();
                var meta = Marshal.AllocHGlobal(sizeof(int) * 2);
                try
                {
                    Marshal.WriteInt32(meta, 0, identities.Length);
                    Marshal.WriteInt32(meta, sizeof(int), perIdentity);
                    var layer = new SublayerStruct
                    {
                        Key = _sublayerKey,
                        Flags = _persistence,
                        Weight = 0x8000,
                        ProviderData = new ByteBlob { Size = sizeof(int) * 2, Data = meta },
                        Display = new DisplayData
                        {
                            Name = "claude-damn WFP TUN-only lock",
                            Description = "Restricts Claude Desktop outbound connections to the active VPN/TUN adapter."
                        }
                    };
                    Check(FwpmSubLayerAdd0(_engine, ref layer, security), "FwpmSubLayerAdd0");
                }
                finally
                {
                    Marshal.FreeHGlobal(meta);
                }

                for (var index = 0; index < identities.Length * perIdentity; index++)
                {
                    AddFilter(index, perIdentity, identities[index / perIdentity], interfaceLuid, security);
                }
            });
            if (perIdentity == 2)
            {
                for (var index = 0; index < identities.Length * 2; index++)
                    if (!CheckFilter(index, 2, identities[index / 2], 0))
                        throw new InvalidOperationException("未确认 WFP 双栈全阻断，拒绝启动转发内核");
            }
        });
    }

    public void Remove()
    {
        InTransaction(DeleteCore);
    }

    public string Status(string? packageFamilyName, IReadOnlyList<string>? paths, ulong interfaceLuid, bool allowLoopback = false)
    {
        var (count, perIdentity) = ReadMetadata();
        if (count == 0)
        {
            return "off";
        }

        var expectedPerIdentity = allowLoopback ? 6 : 4;
        if (paths is null || paths.Count == 0 || interfaceLuid == 0 ||
            perIdentity != expectedPerIdentity)
        {
            return "stale";
        }

        var valid = true;
        WithIdentities(packageFamilyName, paths, identities =>
        {
            if (count != identities.Length)
            {
                valid = false;
                return;
            }

            for (var index = 0; index < count * perIdentity && valid; index++)
            {
                valid = CheckFilter(index, perIdentity, identities[index / perIdentity], interfaceLuid);
            }
        });

        return valid ? "active" : "stale";
    }

    private static (Guid Layer, FilterRole Role) DescribeSlot(int index, int perIdentity) =>
        (perIdentity == 1 ? 6 : perIdentity == 2 ? index % 2 * 2 : index % perIdentity) switch
    {
        0 => (LayerAleAuthConnectV4, FilterRole.BlockAll),
        1 => (LayerAleAuthConnectV4, FilterRole.PermitTun),
        2 => (LayerAleAuthConnectV6, FilterRole.BlockAll),
        3 => (LayerAleAuthConnectV6, FilterRole.PermitTun),
        4 => (LayerAleAuthConnectV4, FilterRole.PermitLoopback),
        5 => (LayerAleAuthConnectV6, FilterRole.PermitLoopback),
        6 => (LayerAleAuthConnectV4, FilterRole.PermitGateway),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private bool CheckFilter(int index, int perIdentity, FilterCondition identity, ulong luid, uint? persistence = null)
    {
        var key = FilterKey(index);
        var result = FwpmFilterGetByKey0(_engine, ref key, out var pointer);
        if (result == ErrorMissingFilter)
        {
            return false;
        }

        Check(result, "FwpmFilterGetByKey0");
        try
        {
            var filter = Read<FilterStruct>(pointer);
            var (layer, role) = DescribeSlot(index, perIdentity);
            var isPermit = role != FilterRole.BlockAll;
            var expectedWeight = role switch
            {
                FilterRole.PermitTun or FilterRole.PermitGateway => 15,
                FilterRole.PermitLoopback => 14,
                _ => 0
            };

            return filter.Sublayer == _sublayerKey &&
                   filter.Layer == layer &&
                   (filter.Flags & (FlagPersistent | FlagClearActionRight | FlagDisabled)) ==
                       ((persistence ?? _persistence) | (isPermit ? 0u : FlagClearActionRight)) &&
                   filter.Action.Type == (isPermit ? ActionPermit : ActionBlock) &&
                   filter.Weight.Type == TypeUInt8 &&
                   (filter.Weight.Data.ToInt64() & 255) == expectedWeight &&
                   ConditionsMatch(filter, identity, luid, role, _probePort);
        }
        finally
        {
            FwpmFreeMemory0(ref pointer);
        }
    }

    private void AddFilter(int index, int perIdentity, FilterCondition identity, ulong luid, byte[] security)
    {
        var (layer, role) = DescribeSlot(index, perIdentity);
        var isPermit = role != FilterRole.BlockAll;
        var conditionCount = role switch
        {
            FilterRole.PermitGateway => 4u,
            FilterRole.PermitTun => 3u,
            FilterRole.PermitLoopback => 2u,
            _ => 1u
        };
        if (_probePort != 0) conditionCount += isPermit ? 1u : 2u;
        var weight = role switch
        {
            FilterRole.PermitGateway => 15,
            FilterRole.PermitTun => 15,
            FilterRole.PermitLoopback => 14,
            _ => 0
        };
        var displayName = role switch
        {
            FilterRole.PermitGateway => "claude-damn: Claude local TCP gateway",
            FilterRole.PermitTun => "claude-damn: Permit TUN only",
            FilterRole.PermitLoopback => "claude-damn: Permit Loopback",
            _ => "claude-damn: Block non-TUN routes"
        };

        var nextHop = Marshal.AllocHGlobal(sizeof(ulong));
        var conditionSize = Marshal.SizeOf<FilterCondition>();
        var conditions = Marshal.AllocHGlobal(conditionSize * (int)conditionCount);
        try
        {
            Marshal.WriteInt64(nextHop, unchecked((long)luid));
            WriteCondition(conditions, 0, identity);
            if (role == FilterRole.PermitGateway)
            {
                WriteCondition(conditions, 1, new(RemoteAddressField, MatchEqual, new(TypeUInt32, new IntPtr(0x7f000001))));
                WriteCondition(conditions, 2, new(RemotePortField, MatchEqual, new(TypeUInt16, new IntPtr(ClaudeDamnConfig.IndependentPort))));
                WriteCondition(conditions, 3, new(ProtocolField, MatchEqual, new(TypeUInt8, new IntPtr(6))));
            }
            else if (role == FilterRole.PermitTun)
            {
                WriteCondition(conditions, 1, new FilterCondition(NextHopField, MatchEqual, new ConditionValue(TypeUInt64, nextHop)));
                WriteCondition(conditions, 2, new FilterCondition(FlagsField, MatchFlagsNoneSet, new ConditionValue(TypeUInt32, new IntPtr(ConditionFlagLoopback))));
            }
            else if (role == FilterRole.PermitLoopback)
            {
                WriteCondition(conditions, 1, new FilterCondition(FlagsField, MatchFlagsAllSet, new ConditionValue(TypeUInt32, new IntPtr(ConditionFlagLoopback))));
            }

            if (_probePort != 0)
            {
                if (!isPermit)
                    WriteCondition(conditions, 1, new(FlagsField, MatchFlagsAllSet, new(TypeUInt32, new IntPtr(ConditionFlagLoopback))));
                WriteCondition(conditions, (int)conditionCount - 1, new(RemotePortField, MatchEqual, new(TypeUInt16, new IntPtr(_probePort))));
            }

            var filter = new FilterStruct
            {
                Key = FilterKey(index),
                Layer = layer,
                Sublayer = _sublayerKey,
                Flags = _persistence | (isPermit ? 0u : FlagClearActionRight),
                Weight = new ConditionValue(TypeUInt8, new IntPtr(weight)),
                ConditionCount = conditionCount,
                Conditions = conditions,
                Action = new FilterAction { Type = isPermit ? ActionPermit : ActionBlock },
                Display = new DisplayData { Name = displayName }
            };
            Check(FwpmFilterAdd0(_engine, ref filter, security, out _), "FwpmFilterAdd0");
        }
        finally
        {
            Marshal.FreeHGlobal(conditions);
            Marshal.FreeHGlobal(nextHop);
        }
    }

    private static bool ConditionsMatch(FilterStruct filter, FilterCondition expected, ulong luid, FilterRole role, ushort probePort)
    {
        var expectedCount = role switch
        {
            FilterRole.PermitGateway => 4u,
            FilterRole.PermitTun => 3u,
            FilterRole.PermitLoopback => 2u,
            _ => 1u
        };
        if (probePort != 0) expectedCount += role == FilterRole.BlockAll ? 2u : 1u;
        if (filter.ConditionCount != expectedCount || filter.Conditions == IntPtr.Zero)
        {
            return false;
        }

        var size = Marshal.SizeOf<FilterCondition>();
        var identityMatched = false;
        var gatewayFields = 0;
        var nextHopMatched = false;
        var nonLoopbackMatched = false;
        var loopbackMatched = false;
        var portMatched = false;

        for (var i = 0; i < filter.ConditionCount; i++)
        {
            var condition = Read<FilterCondition>(IntPtr.Add(filter.Conditions, size * i));
            if (probePort != 0 && condition.Field == RemotePortField && condition.Match == MatchEqual &&
                condition.Value.Type == TypeUInt16 && (ushort)condition.Value.Data.ToInt64() == probePort)
                portMatched = true;
            if (role == FilterRole.PermitGateway && condition.Match == MatchEqual)
            {
                var data = condition.Value.Data.ToInt64();
                if (condition.Field == RemoteAddressField && condition.Value.Type == TypeUInt32 && (uint)data == 0x7f000001) gatewayFields |= 1;
                if (condition.Field == RemotePortField && condition.Value.Type == TypeUInt16 && (ushort)data == ClaudeDamnConfig.IndependentPort) gatewayFields |= 2;
                if (condition.Field == ProtocolField && condition.Value.Type == TypeUInt8 && (byte)data == 6) gatewayFields |= 4;
            }
            if (condition.Field == expected.Field &&
                condition.Match == MatchEqual &&
                condition.Value.Type == expected.Value.Type)
            {
                identityMatched = condition.Value.Type == TypeSid
                    ? new SecurityIdentifier(expected.Value.Data).Equals(new SecurityIdentifier(condition.Value.Data))
                    : string.Equals(ReadBlobString(expected.Value.Data), ReadBlobString(condition.Value.Data), StringComparison.Ordinal);
            }

            if (condition.Field == NextHopField &&
                condition.Match == MatchEqual &&
                condition.Value.Type == TypeUInt64 &&
                condition.Value.Data != IntPtr.Zero)
            {
                nextHopMatched = luid != 0 && unchecked((ulong)Marshal.ReadInt64(condition.Value.Data)) == luid;
            }

            if (condition.Field == FlagsField &&
                condition.Match == MatchFlagsNoneSet &&
                condition.Value.Type == TypeUInt32)
            {
                nonLoopbackMatched = unchecked((uint)condition.Value.Data.ToInt64()) == ConditionFlagLoopback;
            }

            if (condition.Field == FlagsField &&
                condition.Match == MatchFlagsAllSet &&
                condition.Value.Type == TypeUInt32)
            {
                loopbackMatched = unchecked((uint)condition.Value.Data.ToInt64()) == ConditionFlagLoopback;
            }
        }

        if (probePort != 0 && (!portMatched || role == FilterRole.BlockAll && !loopbackMatched)) return false;
        return role switch
        {
            FilterRole.BlockAll => identityMatched,
            FilterRole.PermitGateway => identityMatched && gatewayFields == 7,
            FilterRole.PermitTun => identityMatched && nextHopMatched && nonLoopbackMatched,
            FilterRole.PermitLoopback => identityMatched && loopbackMatched,
            _ => false
        };
    }

    private static string? ReadBlobString(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        var blob = Read<ByteBlob>(pointer);
        return blob.Data != IntPtr.Zero && blob.Size > 0 && blob.Size <= 65536 && blob.Size % 2 == 0
            ? Marshal.PtrToStringUni(blob.Data, (int)blob.Size / 2)?.TrimEnd('\0')
            : null;
    }

    private void DeleteCore()
    {
        var (count, perIdentity) = ReadMetadata();
        if (count == 0)
        {
            return;
        }

        for (var index = 0; index < count * perIdentity; index++)
        {
            var key = FilterKey(index);
            var result = FwpmFilterDeleteByKey0(_engine, ref key);
            if (result != ErrorMissingFilter)
            {
                Check(result, "FwpmFilterDeleteByKey0");
            }
        }

        var sublayer = _sublayerKey;
        var sublayerResult = FwpmSubLayerDeleteByKey0(_engine, ref sublayer);
        if (sublayerResult != ErrorMissingSublayer)
        {
            Check(sublayerResult, "FwpmSubLayerDeleteByKey0");
        }
    }

    private (int IdentityCount, int FiltersPerIdentity) ReadMetadata()
    {
        var key = _sublayerKey;
        var result = FwpmSubLayerGetByKey0(_engine, ref key, out var pointer);
        if (result == ErrorMissingSublayer)
        {
            return (0, 4);
        }

        Check(result, "FwpmSubLayerGetByKey0");
        try
        {
            var data = Read<SublayerStruct>(pointer).ProviderData;
            if (data.Data == IntPtr.Zero || (data.Size != sizeof(int) && data.Size != sizeof(int) * 2))
            {
                throw new InvalidOperationException("WFP 子层元数据格式异常");
            }

            var count = Marshal.ReadInt32(data.Data, 0);
            var perIdentity = data.Size == sizeof(int) * 2 ? Marshal.ReadInt32(data.Data, sizeof(int)) : 4;
            if (count <= 0 || count > 1024 || perIdentity is not (2 or 4 or 6))
            {
                throw new InvalidOperationException("WFP 子层元数据数值异常");
            }

            return (count, perIdentity);
        }
        finally
        {
            FwpmFreeMemory0(ref pointer);
        }
    }

    private static void WithIdentities(
        string? packageFamilyName,
        IReadOnlyList<string> paths,
        Action<FilterCondition[]> action)
    {
        var hasPackage = !string.IsNullOrWhiteSpace(packageFamilyName);
        var sid = IntPtr.Zero;
        var appIds = new List<IntPtr>(paths.Count);
        var identities = new List<FilterCondition>(paths.Count + (hasPackage ? 1 : 0));
        var seenAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var index = 0; index < paths.Count; index++)
            {
                Check(FwpmGetAppIdFromFileName0(paths[index], out var appId), "FwpmGetAppIdFromFileName0");
                var normalizedAppId = ReadBlobString(appId);
                if (!string.IsNullOrEmpty(normalizedAppId) && !seenAppIds.Add(normalizedAppId))
                {
                    FwpmFreeMemory0(ref appId);
                    continue;
                }

                appIds.Add(appId);
                identities.Add(new FilterCondition(AppIdField, MatchEqual, new ConditionValue(TypeByteBlob, appId)));
            }

            if (hasPackage)
            {
                Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(packageFamilyName!, out sid));
                identities.Add(new FilterCondition(PackageIdField, MatchEqual, new ConditionValue(TypeSid, sid)));
            }

            if (identities.Count > 1024)
            {
                throw new ArgumentException("身份数量超出 WFP 保护上限");
            }

            action(identities.ToArray());
        }
        finally
        {
            for (var i = 0; i < appIds.Count; i++)
            {
                var ptr = appIds[i];
                if (ptr != IntPtr.Zero)
                {
                    FwpmFreeMemory0(ref ptr);
                }
            }

            if (sid != IntPtr.Zero)
            {
                FreeSid(sid);
            }
        }
    }

    private Guid FilterKey(int index)
    {
        var key = _sublayerKey.ToByteArray();
        key[0] ^= 1;
        key[14] ^= (byte)(index >> 8);
        key[15] ^= (byte)index;
        return new Guid(key);
    }

    private void InTransaction(Action action)
    {
        Check(FwpmTransactionBegin0(_engine, 0), "FwpmTransactionBegin0");
        try
        {
            action();
            Check(FwpmTransactionCommit0(_engine), "FwpmTransactionCommit0");
        }
        catch
        {
            FwpmTransactionAbort0(_engine);
            throw;
        }
    }

    private static void WriteCondition(IntPtr array, int index, FilterCondition condition)
    {
        Marshal.StructureToPtr(condition, IntPtr.Add(array, index * Marshal.SizeOf<FilterCondition>()), false);
    }

    private static T Read<T>(IntPtr pointer) where T : struct => Marshal.PtrToStructure<T>(pointer);

    private static void Check(uint result, string operation)
    {
        if (result != 0)
        {
            throw new Win32Exception(unchecked((int)result), $"{operation}: 0x{result:X8}");
        }
    }

    public void Dispose()
    {
        if (_engine == IntPtr.Zero)
        {
            return;
        }

        FwpmEngineClose0(_engine);
        _engine = IntPtr.Zero;
    }

    private enum FilterRole
    {
        PermitGateway,
        BlockAll,
        PermitTun,
        PermitLoopback
    }
}
