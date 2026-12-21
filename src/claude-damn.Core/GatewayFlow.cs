namespace ClaudeDamn.Core;

public sealed record GatewayEvent(DateTimeOffset At, long Id, string Stage, string Target, long? Milliseconds);

public sealed record GatewayFlow(Guid Session, DateTimeOffset At, long Attempts, int Active, long Connected,
    long Errors, long Upload, long Download, long? ConnectMs, IReadOnlyList<GatewayEvent> Events);

public sealed record GatewayHealth(bool Ready, string Detail, string Ip = "", string Country = "", Guid Session = default);
