namespace ClaudeDamn.Core;

// Sequence numbers span reconnects. The helper only buffers events in memory, never writes as admin.
public sealed record GatewayAuditSnapshot(Guid Instance, bool Listening, IReadOnlyList<GatewayAuditEvent> Events);
public enum GatewayAuditKind { ExitAccepted, ExitRejected, WfpDenied }
public sealed record GatewayAuditEvent(long Sequence, DateTimeOffset At, GatewayAuditKind Kind,
    bool Changed = false, bool Cli = false, string Program = "", int Protocol = 0, int Port = 0,
    bool Reauthorized = false, bool Shared = false);

public sealed class GatewayAudit
{
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Queue<GatewayAuditEvent> _events = new();
    private long _sequence;
    private string _lastIp = "";
    private bool? _accepted;

    private void Add(GatewayAuditEvent item)
    {
        if (_events.Count == 64) _events.Dequeue();
        _events.Enqueue(item);
    }

    public void Exit(GatewayHealth health)
    {
        if (!ClaudeEgress.IsPublicTarget(health.Ip)) return;
        lock (_events)
        {
            var changed = _lastIp.Length > 0 && _lastIp != health.Ip;
            if (!changed && _accepted == health.Ready) return;
            _lastIp = health.Ip;
            _accepted = health.Ready;
            Add(new(++_sequence, health.CheckedAt ?? DateTimeOffset.UtcNow,
                health.Ready ? GatewayAuditKind.ExitAccepted : GatewayAuditKind.ExitRejected, changed));
        }
    }

    public void Denied(DateTimeOffset at, bool cli, string program, int protocol, int port, bool reauthorized, bool shared)
    {
        lock (_events) Add(new(++_sequence, at, GatewayAuditKind.WfpDenied, Cli: cli,
            Program: Path.GetFileName(program), Protocol: protocol, Port: port, Reauthorized: reauthorized, Shared: shared));
    }

    public GatewayAuditSnapshot Snapshot(bool listening)
    {
        lock (_events) return new(_instance, listening, _events.ToArray());
    }
}
