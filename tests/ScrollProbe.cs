using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClaudeDamn.App.Shell;
using ClaudeDamn.App.Shell.Pages;

/// <summary>Dev tool: `--render-shell &lt;folder&gt; --scroll` measures how the home page moves and what each frame costs.</summary>
internal static class ScrollProbe
{
    private sealed record Frame(TimeSpan Time, double Offset);

    internal static async Task RunAsync(ShellWindow window, Action refresh)
    {
        var page = ShellRender.Descendants<StatusPage>(window).Single();
        var scroll = ShellRender.Descendants<ScrollViewer>(page).First();
        Console.WriteLine($"[scroll] tier={RenderCapability.Tier >> 16}, dpi={VisualTreeHelper.GetDpi(window).DpiScaleX:0.##}, " +
            $"viewport={scroll.ViewportHeight:0}, scrollable={scroll.ScrollableHeight:0}, lines={SystemParameters.WheelScrollLines}, " +
            $"animation={SystemParameters.ClientAreaAnimation}");

        await WheelAsync(scroll, "wheel  8 x -120 @ 100 ms", 8, -120, 100);
        await WheelAsync(scroll, "touch 60 x   -8 @   8 ms", 60, -8, 8);

        await VerifyWheelAsync(scroll);
        await CostAsync(scroll, "home page");
        await CostAsync(scroll, "home page, new sample every second", refresh);
    }

    private static void Turn(ScrollViewer scroll, int delta) =>
        scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent });

    private static async Task SettleAsync(ScrollViewer scroll)
    {
        var limit = Stopwatch.StartNew();
        do await Task.Delay(30);
        while (SmoothScroll.IsMoving(scroll) && limit.ElapsedMilliseconds < 5000);
        if (SmoothScroll.IsMoving(scroll)) throw new InvalidOperationException("滚动停下后仍在占用动画帧");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Checks the wheel, touchpad, reversal and take-over behaviour, and leaves the list one notch down.</summary>
    internal static async Task VerifyWheelAsync(ScrollViewer scroll)
    {
        if (SystemParameters.WheelScrollLines == 0) return;
        var seen = new List<double>();
        void Sample(object? _, EventArgs e) => seen.Add(scroll.VerticalOffset);
        async Task<double> FromTop(Func<Task> act)
        {
            scroll.ScrollToTop();
            await SettleAsync(scroll);
            await act();
            await SettleAsync(scroll);
            return scroll.VerticalOffset;
        }
        Task Turns(int count, int delta)
        {
            for (var i = 0; i < count; i++) Turn(scroll, delta);
            return Task.CompletedTask;
        }

        CompositionTarget.Rendering += Sample;
        var notch = await FromTop(() => Turns(1, -120));
        CompositionTarget.Rendering -= Sample;
        var between = seen.Where(o => o > 0.5 && o < notch - 0.5).Distinct().ToArray();
        if (SystemParameters.ClientAreaAnimation && (between.Length < 3 || !between.SequenceEqual(between.Order())))
            throw new InvalidOperationException($"滚轮一格应平滑移动，中间位置只有 {between.Length} 个");
        void Expect(double actual, double wanted, string what)
        {
            if (Math.Abs(actual - Math.Min(wanted, scroll.ScrollableHeight)) > 1)
                throw new InvalidOperationException($"{what}：应到 {wanted:0.#}，实际 {actual:0.#}");
        }
        Expect(await FromTop(() => Turns(4, -120)), 4 * notch, "连续快速滚动丢失了滚轮格数");
        Expect(await FromTop(() => Turns(15, -8)), notch, "触控板小幅滚动应按比例移动");
        Expect(await FromTop(async () =>
        {
            Turn(scroll, -120);
            await SettleAsync(scroll);
            await Turns(3, -120);
            await Task.Delay(60);
            await Turns(8, 120);
        }), 0, "反向滚动应立即生效");
        Expect(await FromTop(async () =>
        {
            await Turns(4, -120);
            await Task.Delay(60);
            scroll.ScrollToTop();
        }), 0, "拖动或跳转应中止滚动动画");
        await FromTop(() => Turns(1, -120));
    }

    private static async Task WheelAsync(ScrollViewer scroll, string name, int count, int delta, int gap)
    {
        scroll.ScrollToTop();
        await Task.Delay(300);
        var frames = new List<Frame>();
        void Sample(object? _, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (frames.Count == 0 || frames[^1].Time != now) frames.Add(new(now, scroll.VerticalOffset));
        }
        CompositionTarget.Rendering += Sample;
        // Real wheel messages arrive on time from outside the dispatcher queue, so send these from another thread.
        await Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < count; i++)
            {
                while (clock.ElapsedMilliseconds < i * gap) Thread.Sleep(1);
                scroll.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => Turn(scroll, delta));
            }
        });
        await Task.Delay(600);
        CompositionTarget.Rendering -= Sample;
        var last = frames.FindLastIndex(f => Math.Abs(f.Offset - frames[^1].Offset) > 0.01) + 1;
        var moving = frames.Take(last + 1).ToArray();
        var steps = moving.Zip(moving.Skip(1), (a, b) => Math.Abs(b.Offset - a.Offset)).ToArray();
        Console.WriteLine($"[scroll] {name}: distance {scroll.VerticalOffset:0}, frames {steps.Length}, " +
            $"moving {steps.Count(s => s > 0.01) * 100 / Math.Max(1, steps.Length)}%, biggest step {steps.DefaultIfEmpty().Max():0.0}px");
    }

    private static async Task CostAsync(ScrollViewer scroll, string name, Action? refresh = null)
    {
        await Task.Delay(200);
        var times = new List<double>();
        var clock = Stopwatch.StartNew();
        TimeSpan previous = default;
        var second = 0;
        var ui = 0d;
        void Step(object? _, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == previous) return;
            previous = now;
            times.Add(clock.Elapsed.TotalMilliseconds);
            scroll.ScrollToVerticalOffset((1 - Math.Cos(clock.Elapsed.TotalSeconds * 2)) / 2 * scroll.ScrollableHeight);
            if (refresh != null && (int)clock.Elapsed.TotalSeconds != second)
            {
                second = (int)clock.Elapsed.TotalSeconds;
                refresh();
            }
            // Runs as soon as this frame's layout and drawing are done.
            var start = clock.Elapsed.TotalMilliseconds;
            scroll.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => ui += clock.Elapsed.TotalMilliseconds - start);
        }
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        CompositionTarget.Rendering += Step;
        await Task.Delay(5000);
        CompositionTarget.Rendering -= Step;
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).Order().ToArray();
        double At(double p) => gaps[(int)((gaps.Length - 1) * p)];
        Console.WriteLine($"[scroll] {name}: {gaps.Length / (times[^1] - times[0]) * 1000:0} fps, p50 {At(0.5):0.0} ms, p95 {At(0.95):0.0} ms, " +
            $"p99 {At(0.99):0.0} ms, max {gaps[^1]:0.0} ms, over 25 ms {gaps.Count(g => g > 25)}, ui thread {ui / times.Count:0.0} ms, cpu {cpu.TotalMilliseconds / times.Count:0.0} ms per frame");
    }
}
