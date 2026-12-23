using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Point = System.Windows.Point;
using Brush = System.Windows.Media.Brush;

namespace ClaudeDamn.App.Shell.Pages;

public sealed class FlowLink : FrameworkElement
{
    public static readonly DependencyProperty PulseProperty = DependencyProperty.Register(nameof(Pulse), typeof(object),
        typeof(FlowLink), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (element, args) => ((FlowLink)element).Animate(args.NewValue is FlowPulse)));
    public object? Pulse { get => GetValue(PulseProperty); set => SetValue(PulseProperty, value); }
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register("Progress", typeof(double),
        typeof(FlowLink), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private void Animate(bool moving) => BeginAnimation(ProgressProperty, moving && SystemParameters.ClientAreaAnimation
        ? new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(980)) { FillBehavior = FillBehavior.Stop } : null);

    public static readonly DependencyProperty DimmedProperty = DependencyProperty.Register(nameof(Dimmed), typeof(bool),
        typeof(FlowLink), new PropertyMetadata(false, (element, args) =>
        {
            var link = (FlowLink)element;
            double target = (bool)args.NewValue ? 0.25 : 1;
            var start = link.Opacity;
            link.Opacity = target;
            link.BeginAnimation(OpacityProperty, link.IsLoaded && SystemParameters.ClientAreaAnimation
                ? new DoubleAnimation(start, target, TimeSpan.FromMilliseconds(250)) { FillBehavior = FillBehavior.Stop }
                : null);
        }));
    public bool Dimmed { get => (bool)GetValue(DimmedProperty); set => SetValue(DimmedProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 6 || ActualHeight < 16) return;
        var rest = (Brush)FindResource("ShellTextBrush");
        var send = (Brush)FindResource("ShellCopperBrush");
        var receive = (Brush)FindResource("ShellDownloadBrush");
        var progress = (double)GetValue(ProgressProperty);
        var pulse = Pulse as FlowPulse;
        var intervals = Math.Max(1, (int)Math.Round((ActualWidth - 6) / 9));
        var step = (ActualWidth - 6) / intervals;

        // A fixed lattice keeps both lanes aligned as the window resizes.
        // Start and finish beyond the ends so successive samples meet at rest.
        var head = progress * (intervals + Tail + 3) - 2;
        var still = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (var i = 0; i <= intervals; i++)
        {
            var x = 3 + i * step;
            DrawDot(dc, still, send, x, ActualHeight / 2 - 5, pulse?.Send == true, i - head);
            DrawDot(dc, still, receive, x, ActualHeight / 2 + 5, pulse?.Receive == true, intervals - i - head);
        }
        still.Freeze();
        dc.DrawGeometry(Tint.At(rest, 0.2), null, still);
    }

    private const int Tail = 9;

    // Each pulse is a comet: a sharp front, a long tail and a soft halo around the bright dots.
    private static void DrawDot(DrawingContext dc, GeometryGroup still, Brush lit, double x, double y, bool active, double distance)
    {
        var strength = !active ? 0 : !SystemParameters.ClientAreaAnimation ? 0.55
            : Math.Max(0, distance > 0 ? 1 - distance / 1.4 : 1 + distance / Tail);
        var at = new Point(x, y);
        if (strength <= 0)
        {
            still.Children.Add(new EllipseGeometry(at, 1.4, 1.4));
            return;
        }
        if (strength > 0.5) dc.DrawEllipse(Tint.At(lit, 0.24 * strength), null, at, 5.2 * strength, 5.2 * strength);
        var radius = 1.4 + strength * 1.3;
        dc.DrawEllipse(Tint.At(lit, 0.25 + strength * 0.75), null, at, radius, radius);
    }
}

internal sealed class RateGraph : SampleChart
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(nameof(Samples), typeof(double[]),
        typeof(RateGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public double[]? Samples { get => (double[]?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Samples is not { Length: >= 2 } samples || ActualHeight < 6 || ActualWidth < 6) return;
        var peak = Math.Max(1, samples.Max());
        Plot(dc, samples.Length, i => samples[i] / peak,
            i => $"第 {i + 1}/{samples.Length} 次采样  ·  {FlowView.Size(samples[i])}/s");
    }
}
