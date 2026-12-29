using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Local Desktop evidence only. No module code, event contents or account values enter a report.</summary>
public sealed class DesktopPrivacyAudit
{
    internal sealed record Snapshot(Version? Version, bool? Present, long? Size, string? IndexHash, bool? Marker,
        bool? UsageEvents = null, CodePrivacyStatus? Code = null, bool? OtherLoaderProxy = null);
    private readonly Snapshot _current;
    public string Text { get; }
    public bool HasSettingsConflict { get; }
    public bool CanSave => _current.Version != null && _current.Present.HasValue;
    public static string BaselinePath(ClaudeDamnConfigStore store) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.ConfigPath))!, "desktop-privacy-baseline.json");

    public static DesktopPrivacyAudit Check(ClaudeDamnConfigStore store)
    {
        var config = store.Load(out var fingerprint);
        return Scan(ClaudeInstallDiscovery.Discover(forceRefresh: true),
            fingerprint == ClaudeDamnConfigStore.InvalidFingerprint ? null : config, BaselinePath(store));
    }

    internal static DesktopPrivacyAudit Scan(ClaudeInstallation install, ClaudeDamnConfig? config, string? baseline = null)
    {
        // A classic install can keep a launcher and several versioned app directories.
        var apps = install.ExecutablePaths.Where(p => Path.GetFileName(p).Equals("Claude.exe", StringComparison.OrdinalIgnoreCase))
            .Where(p => Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\", StringComparison.Ordinal))
            .Select(p => (Folder: Path.Combine(Path.GetDirectoryName(p)!, "resources"), Version: ReadVersion(p)))
            .Where(app => Directory.Exists(app.Folder))
            .OrderByDescending(app => app.Version).ToArray();
        var app = apps.FirstOrDefault();
        var current = Inspect(app.Folder, app.Version, install.ActiveDataPath);
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude", "logs");
        var loader = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiteLoaderCC", "settings.json");
        return new(current with
        {
            UsageEvents = UsageEvents(logs),
            Code = CodePrivacy.Inspect(Path.Combine(ClaudeCodeTelemetry.SettingsFolder(), "settings.json")),
            OtherLoaderProxy = LoaderProxy(loader)
        }, config, baseline, apps.Length > 1);
    }

    internal static bool? LoaderProxy(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var doc = CodePrivacy.ReadObject(path);
            if (!doc.RootElement.TryGetProperty("proxy", out var value) || value.ValueKind == JsonValueKind.Null) return false;
            return value.ValueKind == JsonValueKind.String ? CodePrivacy.DifferentProxy(value.GetString()!) : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static bool? UsageEvents(string logs)
    {
        try
        {
            var file = new FileInfo(Path.Combine(logs, "main.log"));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(logs).HasFlag(FileAttributes.ReparsePoint)) return null;
            var events = IsolationAudit.DesktopEvents(file, tailOnly: true);
            return events.Start.Length > 0 ? events.Sends : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Version? ReadVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            if (v.FileMajorPart == 0 && v.FileMinorPart == 0 && v.FileBuildPart == 0) return null;
            return v.FilePrivatePart == 0 ? new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart)
                : new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static bool? ReadMarker(string data)
    {
        if (!Path.IsPathFullyQualified(data) || data.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            var path = Path.Combine(data, "config.json");
            if (File.GetAttributes(data).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var file = File.OpenRead(path);
            if (file.Length > 1024 * 1024) return null;
            using var json = JsonDocument.Parse(file);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return root.TryGetProperty("umber-finch", out _) || root.TryGetProperty("umber-finch-3", out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static Snapshot Inspect(string? resources, Version? version, string data)
    {
        var unknown = new Snapshot(version, null, null, null, ReadMarker(data));
        if (resources == null) return unknown;
        try
        {
            const string name = "umber-finch.bin";
            if (File.GetAttributes(resources).HasFlag(FileAttributes.ReparsePoint)) return unknown;
            var loose = new FileInfo(Path.Combine(resources, name));
            if (loose.Exists && !loose.Attributes.HasFlag(FileAttributes.ReparsePoint) && loose.Length > 0)
                return unknown with { Present = true, Size = loose.Length };
            var path = Path.Combine(resources, "app.asar");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return unknown;
            using var file = File.OpenRead(path);
            using var reader = new BinaryReader(file);
            // Electron ASAR has two Pickle headers. Only read the bounded JSON directory.
            if (reader.ReadUInt32() != 4) return unknown;
            long header = reader.ReadUInt32(), payload = reader.ReadUInt32(), length = reader.ReadUInt32();
            if (length is < 2 or > 8 * 1024 * 1024 || header != payload + 4 ||
                payload != 4 + ((length + 3) & ~3L) || header + 8 > file.Length) return unknown;
            using var index = JsonDocument.Parse(reader.ReadBytes((int)length));
            var files = index.RootElement.GetProperty("files");
            if (!files.TryGetProperty(name, out var entry) &&
                (!files.TryGetProperty("resources", out var nested) || !nested.GetProperty("files").TryGetProperty(name, out entry)))
                return unknown with { Present = false };
            if (!entry.GetProperty("size").TryGetInt64(out var size) || size <= 0) return unknown;
            if (!entry.TryGetProperty("unpacked", out var unpacked) || unpacked.ValueKind != JsonValueKind.True)
            {
                if (!long.TryParse(entry.GetProperty("offset").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                    || offset > file.Length - header - 8 - size) return unknown;
            }
            // Compare the publisher's directory metadata, never read or execute the payload.
            string? hash = null;
            if (entry.TryGetProperty("integrity", out var integrity) && integrity.ValueKind == JsonValueKind.Object &&
                integrity.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String &&
                h.GetString() is { Length: 64 } value && value.All(char.IsAsciiHexDigit)) hash = value.ToUpperInvariant();
            return unknown with { Present = true, Size = size, IndexHash = hash };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or JsonException or KeyNotFoundException) { return unknown; }
    }

    internal DesktopPrivacyAudit(Snapshot current, ClaudeDamnConfig? config, string? baseline, bool multiple = false)
    {
        _current = current;
        var text = new StringBuilder("Desktop 隐私检查 · Umber Finch\n");
        text.AppendLine(current.Version == null ? "Desktop 版本未知" : $"Desktop {current.Version}");
        if (multiple) text.AppendLine("发现多个安装路径，仅检查版本最高的路径。");
        text.AppendLine(current.Present switch
        {
            true => $"发现设备检查组件 umber-finch.bin（{current.Size} 字节）",
            false => "安装包索引未列出已知组件，无法排除其他实现。",
            null => "未找到可读的 Desktop 安装包或索引格式不受支持。"
        });
        text.AppendLine(current.Marker switch
        {
            true => "发现本地设备检查标记，可能来自旧版本。",
            false => "当前配置中未发现已知设备检查标记。",
            null => "本地设备检查标记未知，配置缺失或不可读。"
        });
        text.AppendLine("运行与上传均未核实。组件或标记存在不能证明已执行、已上传或正在启用。");
        text.AppendLine(current.UsageEvents switch
        {
            true => "普通使用事件：最近启动日志显示允许上报。",
            false => "普通使用事件：最近启动日志显示已暂扣。",
            null => "普通使用事件：日志证据不足。"
        });
        if (baseline != null) Compare(text, baseline);
        text.AppendLine();
        text.AppendLine(current.Code?.Describe() ?? "Claude Code 用户配置缺失或不可读，隐私开关状态未知。");
        var telemetryMismatch = config?.DisableCliTelemetry == true && current.Code is { } code && !(code.Telemetry && code.Errors);
        var proxyConflict = config?.IndependentGatewayEnabled == true && (current.OtherLoaderProxy == true || current.Code?.OtherProxy == true);
        HasSettingsConflict = telemetryMismatch || proxyConflict;
        if (telemetryMismatch)
            text.AppendLine("本程序已开启遥测拦截，但用户配置没有同时关闭用量统计和错误上报。");
        if (current.OtherLoaderProxy == null) text.AppendLine("无法核对 LiteLoaderCC 代理配置。");
        if (current.OtherLoaderProxy == true) text.AppendLine("LiteLoaderCC 配置了其他代理，未核实插件是否启用。");
        if (current.Code?.OtherProxy == true) text.AppendLine("Claude Code 用户配置中有其他代理。");
        if (proxyConflict)
            text.AppendLine("其他代理可能与独立网关冲突。请核对代理来源和实际连接。");
        text.AppendLine();
        if (config == null) text.AppendLine("本机保护设置无法读取，配置状态未知。");
        else
        {
            text.AppendLine("保护范围（按保存的设置，未核验实时连接）");
            text.AppendLine(config.BlockDesktopTelemetry ? "已配置桌面崩溃上报域名拦截。" : "未配置桌面崩溃上报域名拦截。");
            text.AppendLine(config.IndependentGatewayEnabled && config.BlockGatewayAnalytics
                ? "已配置独立网关拦截已知分析服务域名。" : "当前模式未配置分析服务域名拦截。");
            text.AppendLine(config.IndependentGatewayEnabled && config.BlockDesktopTelemetry
                ? "已配置设备连接域名拦截，仅涉及远程连接。" : "未配置设备连接域名拦截。");
            text.AppendLine(config.DisableCliTelemetry ? "已配置关闭 Claude Code 用量统计和错误上报。" : "未配置关闭 Claude Code 用量统计和错误上报。");
        }
        text.AppendLine();
        text.AppendLine("工具监控仅覆盖部分 Claude Code 工具调用。时区同步不会阻止读取时区。");
        text.AppendLine("未限制 Desktop 读取设备标识、硬件、系统安全状态、网络设置和键鼠计数等信息。");
        text.Append("设备检查与普通遥测分开。网关不解密 HTTPS，无法单独过滤业务请求中的设备信息。");
        Text = text.ToString();
    }

    private void Compare(StringBuilder text, string path)
    {
        text.AppendLine().AppendLine("与本地基准对比");
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            using var file = File.OpenRead(path);
            if (file.Length > 4096) throw new InvalidDataException();
            var prior = JsonSerializer.Deserialize<Snapshot>(file);
            if (prior?.Version == null || prior.Present == null) throw new InvalidDataException();
            if (!CanSave) { text.AppendLine("当前版本或索引未知，无法对比。"); return; }
            text.AppendLine($"Desktop {prior.Version} → {_current.Version}");
            text.AppendLine(prior.Present != _current.Present
                ? _current.Present == true ? "新增已知组件。" : "本次未发现原有组件。"
                : prior.Present == false ? "两次均未发现已知组件。"
                : prior.Size != _current.Size || prior.IndexHash != null && _current.IndexHash != null && prior.IndexHash != _current.IndexHash
                    ? "组件大小或索引摘要已变化，具体行为未知。"
                    : prior.IndexHash == null || _current.IndexHash == null ? "组件大小相同，缺少可比较的索引摘要。" : "组件大小和索引摘要未变化。");
            if (prior.Marker.HasValue && _current.Marker.HasValue && prior.Marker != _current.Marker)
                text.AppendLine(_current.Marker.Value ? "本地标记新增。" : "本地标记消失。");
            if (prior.UsageEvents.HasValue && _current.UsageEvents.HasValue && prior.UsageEvents != _current.UsageEvents)
                text.AppendLine(_current.UsageEvents.Value ? "普通使用事件从暂扣变为允许上报。" : "普通使用事件从允许上报变为暂扣。");
            if (prior.Code is { } before && _current.Code is { } after)
            {
                if (before.Telemetry != after.Telemetry) text.AppendLine("用量统计设置已变化。");
                if (before.Errors != after.Errors) text.AppendLine("错误上报设置已变化。");
                if (before.Surveys != after.Surveys) text.AppendLine("满意度调查设置已变化。");
                if (before.Feedback != after.Feedback) text.AppendLine("反馈命令设置已变化。");
                if (before.Traffic != after.Traffic) text.AppendLine("非必要联网设置已变化。");
                if (before.OtherProxy != after.OtherProxy) text.AppendLine("Claude Code 的其他代理配置状态已变化。");
            }
            if (prior.OtherLoaderProxy.HasValue && _current.OtherLoaderProxy.HasValue && prior.OtherLoaderProxy != _current.OtherLoaderProxy)
                text.AppendLine("LiteLoaderCC 的其他代理配置状态已变化。");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { text.AppendLine("尚未保存对比基准。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { text.AppendLine("对比基准无法读取。"); }
    }

    public void SaveBaseline(string path)
    {
        if (!CanSave) throw new InvalidOperationException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, _current);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
