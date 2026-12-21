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
        var pen = new Pen(Foreground, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (score >= 100)
        {
            drawing.DrawEllipse(null, pen, center, radius, radius);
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
        drawing.DrawGeometry(null, pen, arc);
    }
}

internal sealed class QualityTrend : System.Windows.Controls.Control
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
        if (Samples is not { Count: >= 2 } points || ActualWidth <= 10 || ActualHeight <= 10) return;
        var width = ActualWidth - 10;
        var height = ActualHeight - 10;
        var grid = new Pen(BorderBrush, 1);
        for (var i = 0; i < 3; i++)
        {
            var y = 5 + height * i / 2;
            drawing.DrawLine(grid, new Point(5, y), new Point(5 + width, y));
        }
        var line = new Pen(Foreground, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        Point Position(int index) => new(5 + width * index / (points.Count - 1), 5 + height * (1 - points[index].Score / 100));
        for (var i = 1; i < points.Count; i++)
            drawing.DrawLine(line, Position(i - 1), Position(i));
        for (var i = 0; i < points.Count; i++)
        {
            var radius = i == points.Count - 1 ? 4 : 2.5;
            drawing.DrawEllipse(Foreground, null, Position(i), radius, radius);
        }
    }
}
