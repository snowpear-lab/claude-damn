using System.Globalization;

namespace ClaudeDamn.Core;

public enum NetworkEventKind
{
    Route, Address, Availability, Resume, Expired, ListenerUnavailable, BlockUnconfirmed,
    RoutingOff, RoutingOk, RoutingFailed, RoutingUnknown, Blocked, Recovered, HelperOffline,
    HelperOnline, SettingsChanged, PathChanged, CheckTimeout, CheckFailed,
    CliBlocked, CliRecovered, CliBlockUnconfirmed
}

/// <param name="Reason">Why Claude was cut off. Null for every other kind, and for blocks recorded by older versions.</param>
public sealed record NetworkEvent(DateTimeOffset Time, NetworkEventKind Kind, BlockReason? Reason = null)
{
    public string Description => Reason is null ? Name : $"{Name} · {Reason.Title}";

    private string Name => Kind switch
    {
        NetworkEventKind.Route => "路由变化",
        NetworkEventKind.Address => "网络地址变化",
        NetworkEventKind.Availability => "网络可用性变化",
        NetworkEventKind.Resume => "系统唤醒",
        NetworkEventKind.Expired => "出口证明到期",
        NetworkEventKind.ListenerUnavailable => "路由监听不可用，使用定时巡检",
        NetworkEventKind.BlockUnconfirmed => "未能确认阻断，等待复检",
        NetworkEventKind.RoutingOff => "指定出口检查已关闭",
        NetworkEventKind.RoutingOk => "指定出口约束已核验",
        NetworkEventKind.RoutingFailed => "指定出口检查失败",
        NetworkEventKind.RoutingUnknown => "指定出口未验证",
        NetworkEventKind.Blocked => "已触发阻断",
        NetworkEventKind.Recovered => "已手动解除阻断",
        NetworkEventKind.CliBlocked => "Claude CLI 已触发阻断",
        NetworkEventKind.CliRecovered => "Claude CLI 已解除阻断",
        NetworkEventKind.CliBlockUnconfirmed => "Claude CLI 阻断未确认，等待复检",
        NetworkEventKind.HelperOffline => "管理员助手离线",
        NetworkEventKind.HelperOnline => "管理员助手已恢复",
        NetworkEventKind.SettingsChanged => "防护设置变化",
        NetworkEventKind.PathChanged => "分流路径变化",
        NetworkEventKind.CheckTimeout => "检查超时",
        NetworkEventKind.CheckFailed => "检查未完成",
        _ => "未知事件"
    };

    public override string ToString() => $"{Time.ToLocalTime():MM-dd HH:mm:ss}  {Description}";
}

public sealed class NetworkHistory
{
    private const int Limit = 4096;
    private readonly string _path;
    private readonly Queue<NetworkEvent> _events = new();
    private readonly object _gate = new();
    private readonly IClaudeDamnClock _clock;
    private Task? _writer;
    private bool _dirty;
    private volatile bool _storageUnavailable;
    public bool StorageUnavailable => _storageUnavailable;

    public NetworkHistory(ClaudeDamnLogger logger, IClaudeDamnClock? clock = null)
    {
        _clock = clock ?? new SystemClaudeDamnClock();
        _path = logger.LogPath + ".network";
        try
        {
            if (!File.Exists(_path)) return;
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 1024 * 1024) stream.Seek(-1024 * 1024, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            var now = _clock.UtcNow;
            while (reader.ReadLine() is { } line)
            {
                var fields = line.Split('|');
                if (fields.Length is not (2 or 4) || !DateTimeOffset.TryParseExact(fields[0], "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time) || time > now || time < now.AddDays(-30) ||
                    !TryParse(fields[1], out NetworkEventKind kind)) continue;
                BlockReason? reason = null;
                if (fields.Length == 4)
                {
                    if (!TryParse(fields[2], out BlockCause cause)) continue;
                    reason = new(cause, fields[3]);
                }
                if (_events.Count >= Limit) _events.Dequeue();
                _events.Enqueue(new(time, kind, reason));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _storageUnavailable = true;
        }
    }

    // Numbers parse as enum values too, so the text has to be the name itself.
    private static bool TryParse<T>(string text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, out value) && Enum.IsDefined(value) && text == value.ToString();

    private static string Format(NetworkEvent item) =>
        item.Time.ToString("O", CultureInfo.InvariantCulture) + "|" + item.Kind +
        (item.Reason is { } reason ? $"|{reason.Cause}|{reason.Detail.ReplaceLineEndings(" ").Replace('|', ' ')}" : "");

    public IReadOnlyList<NetworkEvent> Recent(int days)
    {
        if (days is not (1 or 7 or 30)) throw new ArgumentOutOfRangeException(nameof(days));
        var now = _clock.UtcNow;
        var begin = now.AddDays(-days);
        lock (_gate)
            return _events.Where(item => item.Time >= begin && item.Time <= now).Reverse().ToArray();
    }

    public void Record(NetworkEventKind kind, bool enabled, BlockReason? reason = null)
    {
        if (!enabled || !Enum.IsDefined(kind)) return;
        lock (_gate)
        {
            var now = _clock.UtcNow;
            while (_events.Count >= Limit || _events.TryPeek(out var first) && first.Time < now.AddDays(-30))
                _events.Dequeue();
            _events.Enqueue(new(now, kind, reason));
            _dirty = true;
            _writer ??= Task.Run(WriteSnapshots);
        }
    }

    public Task FlushAsync()
    {
        lock (_gate) return _writer ?? Task.CompletedTask;
    }

    private void WriteSnapshots()
    {
        while (true)
        {
            NetworkEvent[] snapshot;
            lock (_gate)
            {
                if (!_dirty)
                {
                    _writer = null;
                    return;
                }
                snapshot = _events.ToArray();
                _dirty = false;
            }
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                File.WriteAllLines(temp, snapshot.Select(Format));
                File.Move(temp, _path, true);
                _storageUnavailable = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _storageUnavailable = true;
                try { File.Delete(temp); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
