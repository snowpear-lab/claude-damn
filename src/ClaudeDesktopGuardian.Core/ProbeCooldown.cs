using System.Collections.Concurrent;

namespace ClaudeDesktopGuardian.Core;

internal sealed class ProbeCooldown
{
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Last)> _failures = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsCooling(string host, DateTimeOffset now) =>
        _failures.TryGetValue(host, out var failure) && failure.Count >= 3 &&
        now >= failure.Last && now - failure.Last < TimeSpan.FromMinutes(1);

    internal void Record(string host, bool receivedResponse, DateTimeOffset now)
    {
        if (receivedResponse) _failures.TryRemove(host, out _);
        else _failures.AddOrUpdate(host, (1, now), (_, previous) => (Math.Min(3, previous.Count + 1), now));
    }

    internal void Reset() => _failures.Clear();
}
