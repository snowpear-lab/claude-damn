using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace ClaudeDamn.App.Shell.Pages;

internal sealed class QualityRing : System.Windows.Controls.Control
{
    public static readonly DependencyProperty ScoreProperty = DependencyProperty.Register(
        nameof(Score), typeof(double?), typeof(QualityRing), new PropertyMetadata(null, ScoreChanged));

    private static readonly DependencyProperty DisplayedProperty = DependencyProperty.Register(
        "Displayed", typeof(double), typeof(QualityRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double? Score
    {
        get => (double?)GetValue(ScoreProperty);
        set => SetValue(ScoreProperty, value);
    }

    private static void ScoreChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var ring = (QualityRing)sender;
        var from = (double)ring.GetValue(DisplayedProperty);
        var to = (double?)args.NewValue ?? 0;
        ring.BeginAnimation(DisplayedProperty, null);
        ring.SetValue(DisplayedProperty, to);
        if (!ring.IsVisible || args.NewValue is null || from == to || !SystemParameters.ClientAreaAnimation) return;
        ring.BeginAnimation(DisplayedProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(350))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    protected override void OnRender(DrawingContext drawing)
    {
        const double thickness = 8;
        var radius = (Math.Min(ActualWidth, ActualHeight) - thickness) / 2;
        if (radius <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        drawing.DrawEllipse(null, new Pen(BorderBrush, thickness), center, radius, radius);
        var score = (double)GetValue(DisplayedProperty);
        if (score <= 0) return;
        if (score >= 100)
        {
            drawing.DrawDrawing(Lit(new EllipseGeometry(center, radius, radius)));
            return;
        }
        var angle = Math.Tau * score / 100;
        var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(new Point(center.X, center.Y - radius), false, false);
            context.ArcTo(end, new Size(radius, radius), 0, score > 50, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        drawing.DrawDrawing(Lit(arc));

        // Two wide faint strokes under the arc read as a glow without a bitmap effect.
        DrawingGroup Lit(Geometry shape)
        {
            var lit = new DrawingGroup();
            using var layer = lit.Open();
            foreach (var (spread, opacity) in new[] { (9d, 0.10), (4d, 0.16), (0d, 1d) })
                layer.DrawGeometry(null, new Pen(Tint.At(Foreground, opacity), thickness + spread)
                    { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, shape);
            return lit;
        }
    }
}

internal sealed class QualityTrend : SampleChart
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<IpQualityScorePoint>), typeof(QualityTrend),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<IpQualityScorePoint>? Samples
    {
        get => (IReadOnlyList<IpQualityScorePoint>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (Samples is not { Count: >= 2 } points) return;
        Plot(drawing, points.Count, i => points[i].Score / 100,
            i => $"{points[i].ObservedAt.ToLocalTime():MM-dd HH:mm:ss}  ·  {points[i].Score:0.#} 分", showScale: true);
    }
}

/// <summary>Shared chart geometry. Pointer values always come from a real sample.</summary>
internal abstract class SampleChart : System.Windows.Controls.Control
{
    private readonly System.Windows.Controls.ToolTip _hint = new();

    protected SampleChart()
    {
        Focusable = false;
        ToolTip = _hint;
        System.Windows.Controls.ToolTipService.SetInitialShowDelay(this, 120);
        MouseMove += (_, _) => InvalidateVisual();
        MouseLeave += (_, _) => InvalidateVisual();
    }

    internal static int NearestIndex(double fraction, int count) =>
        (int)Math.Round(Math.Clamp(fraction, 0, 1) * (count - 1));

    protected void Plot(DrawingContext dc, int count, Func<int, double> ratio, Func<int, string> hint, bool showScale = false)
    {
        const double inset = 5;
        var width = ActualWidth - 2 * inset;
        var height = ActualHeight - 2 * inset;
        if (width <= 0 || height <= 0) return;
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));
        if (showScale)
        {
            var grid = new Pen(BorderBrush, 1);
            for (var i = 0; i < 3; i++)
            {
                var y = inset + height * i / 2;
                dc.DrawLine(grid, new Point(inset, y), new Point(inset + width, y));
            }
        }

        Point At(int i) => new(inset + width * i / (count - 1), inset + height * (1 - ratio(i)));
        var path = new StreamGeometry();
        using (var ctx = path.Open())
        {
            var previous = At(0);
            ctx.BeginFigure(previous, true, false);
            for (int i = 1; i < count; i++)
            {
                var next = At(i);
                // Horizontal tangents keep every segment within its two sample values.
                var dx = (next.X - previous.X) / 3;
                ctx.BezierTo(new(previous.X + dx, previous.Y), new(next.X - dx, next.Y), next, true, true);
                previous = next;
            }
            ctx.LineTo(new(previous.X, ActualHeight - inset), false, false);
            ctx.LineTo(new(inset, ActualHeight - inset), false, false);
        }
        path.Freeze();
        dc.DrawGeometry(Tint.Fade(Foreground, 0.38), null, path);
        dc.DrawGeometry(null, new Pen(Tint.At(Foreground, 0.18), 5), path);
        dc.DrawGeometry(null, new Pen(Foreground, showScale ? 2 : 1.6), path);
        if (showScale)
            for (var i = 0; i < count - 1; i++) dc.DrawEllipse(Foreground, null, At(i), 2.4, 2.4);
        var index = count - 1;
        if (IsMouseOver)
        {
            index = NearestIndex((System.Windows.Input.Mouse.GetPosition(this).X - inset) / width, count);
            _hint.Content = hint(index);
            var x = At(index).X;
            dc.DrawLine(new Pen(Tint.At(Foreground, 0.45), 1), new(x, 0), new(x, ActualHeight));
        }
        var radius = IsMouseOver ? 4.5 : showScale ? 3.8 : 2.6;
        dc.DrawEllipse(Tint.At(Foreground, 0.22), null, At(index), radius * 2.2, radius * 2.2);
        dc.DrawEllipse(Foreground, null, At(index), radius, radius);
    }
}
