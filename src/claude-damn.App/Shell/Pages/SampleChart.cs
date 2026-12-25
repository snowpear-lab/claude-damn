using System.Windows;
using System.Windows.Media;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace ClaudeDamn.App.Shell.Pages;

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

    protected void Plot(DrawingContext dc, int count, Func<int, double> ratio, Func<int, string> hint)
    {
        const double inset = 5;
        var width = ActualWidth - 2 * inset;
        var height = ActualHeight - 2 * inset;
        if (width <= 0 || height <= 0) return;
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));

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
        dc.DrawGeometry(null, new Pen(Foreground, 1.6), path);
        var index = count - 1;
        if (IsMouseOver)
        {
            index = NearestIndex((System.Windows.Input.Mouse.GetPosition(this).X - inset) / width, count);
            _hint.Content = hint(index);
            var x = At(index).X;
            dc.DrawLine(new Pen(Tint.At(Foreground, 0.45), 1), new(x, 0), new(x, ActualHeight));
        }
        var radius = IsMouseOver ? 4.5 : 2.6;
        dc.DrawEllipse(Tint.At(Foreground, 0.22), null, At(index), radius * 2.2, radius * 2.2);
        dc.DrawEllipse(Foreground, null, At(index), radius, radius);
    }
}
