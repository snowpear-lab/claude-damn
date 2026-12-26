using System.Diagnostics;

namespace ClaudeDamn.Core;

/// <summary>
/// The steps of one check cycle and how long each took, so the log can name the one that used up the time limit.
/// Names and milliseconds only. It never affects the result of a check.
/// </summary>
public sealed class CheckSteps
{
    private const int Limit = 32;
    private static readonly AsyncLocal<CheckSteps?> Current = new();
    private readonly List<(string Name, long StartedAt)> _steps = [];

    private CheckSteps() { }

    /// <summary>Records the steps of everything that the caller awaits from here on.</summary>
    public static CheckSteps Begin() => Current.Value = new();

    /// <summary>The previous step ends here. Does nothing outside a recorded cycle.</summary>
    internal static void Enter(string name)
    {
        if (Current.Value is not { } steps) return;
        lock (steps._steps)
            if (steps._steps.Count < Limit) steps._steps.Add((name, Stopwatch.GetTimestamp()));
    }

    /// <summary>For example "processes:41,helper:12,gateway-recheck:19902". Empty when no step was entered.</summary>
    public override string ToString()
    {
        var now = Stopwatch.GetTimestamp();
        lock (_steps)
            return string.Join(',', _steps.Select((step, i) =>
                $"{step.Name}:{(long)Stopwatch.GetElapsedTime(step.StartedAt, i + 1 < _steps.Count ? _steps[i + 1].StartedAt : now).TotalMilliseconds}"));
    }
}
