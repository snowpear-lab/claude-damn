using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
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
        var ink = (Brush)FindResource("ShellTextBrush");
        var progress = (double)GetValue(ProgressProperty);
        var pulse = Pulse as FlowPulse;
        var intervals = Math.Max(1, (int)Math.Round((ActualWidth - 6) / 9));
        var step = (ActualWidth - 6) / intervals;

        // A fixed lattice keeps both lanes aligned as the window resizes.
        // Start and finish beyond the ends so successive samples meet at rest.
        var head = progress * (intervals + 8) - 4;
        for (var i = 0; i <= intervals; i++)
        {
            var x = 3 + i * step;
            DrawDot(dc, ink, x, ActualHeight / 2 - 5, pulse?.Send == true, i - head);
            DrawDot(dc, ink, x, ActualHeight / 2 + 5, pulse?.Receive == true, intervals - i - head);
        }
    }

    private static void DrawDot(DrawingContext dc, Brush ink, double x, double y, bool active, double distance)
    {
        var strength = !active ? 0 : !SystemParameters.ClientAreaAnimation ? 0.55
            : Math.Max(0, 1 - Math.Abs(distance) / 3.5);
        var radius = 1.5 + strength * 1.2;
        dc.PushOpacity(0.17 + strength * 0.83);
        dc.DrawEllipse(ink, null, new Point(x, y), radius, radius);
        dc.Pop();
    }
}

public sealed class RateGraph : System.Windows.Controls.Control
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(nameof(Samples), typeof(double[]),
        typeof(RateGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public double[]? Samples { get => (double[]?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Samples is not { Length: >= 2 } samples || ActualHeight < 6 || ActualWidth < 6) return;
        var peak = Math.Max(1, samples.Max());
        var path = new StreamGeometry();
        Point At(int i) => new(2 + (ActualWidth - 4) * i / (samples.Length - 1),
            ActualHeight - 3 - (ActualHeight - 6) * samples[i] / peak);
        using (var ctx = path.Open())
        {
            ctx.BeginFigure(At(0), true, false);
            for (int i = 1; i < samples.Length; i++) ctx.LineTo(At(i), true, true);
            ctx.LineTo(new Point(ActualWidth - 2, ActualHeight), false, false);
            ctx.LineTo(new Point(2, ActualHeight), false, false);
        }
        dc.PushOpacity(0.09);
        dc.DrawGeometry(Foreground, null, path);
        dc.Pop();
        dc.DrawGeometry(null, new Pen(Foreground, 1.5) { LineJoin = PenLineJoin.Round }, path);
        dc.DrawEllipse(Foreground, null, At(samples.Length - 1), 2.3, 2.3);
    }
}
