using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace ClaudeDamn.App.Shell;

/// <summary>A card with lit top-left and bottom-right corners.</summary>
internal sealed class HudCard : System.Windows.Controls.Border
{
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(Brush),
        typeof(HudCard), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Accent { get => (Brush?)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var radius = CornerRadius.TopLeft;
        const double reach = 16;
        if (Accent is null || ActualWidth < 2 * (radius + reach) || ActualHeight < 2 * radius) return;
        var tall = Math.Min(reach, ActualHeight / 2 - radius);
        var corners = new StreamGeometry();
        using (var path = corners.Open())
        {
            void Corner(double x, double y, int direction)
            {
                path.BeginFigure(new Point(x, y + direction * (radius + tall)), false, false);
                path.LineTo(new Point(x, y + direction * radius), true, false);
                path.ArcTo(new Point(x + direction * radius, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                path.LineTo(new Point(x + direction * (radius + reach), y), true, false);
            }
            Corner(0.5, 0.5, 1);
            Corner(ActualWidth - 0.5, ActualHeight - 0.5, -1);
        }
        corners.Freeze();
        dc.PushOpacity(0.16);
        dc.DrawGeometry(null, new Pen(Accent, 5), corners);
        dc.Pop();
        dc.DrawGeometry(null, new Pen(Accent, 1.4), corners);
    }
}

/// <summary>Rings around the status icon. They turn slowly while the window is active, and fast while a check runs.</summary>
internal sealed class StatusBeacon : FrameworkElement
{
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink), typeof(Brush),
        typeof(StatusBeacon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public static readonly DependencyProperty BusyProperty = DependencyProperty.Register(nameof(Busy), typeof(bool),
        typeof(StatusBeacon), new PropertyMetadata(false, (element, _) => ((StatusBeacon)element).Spin()));
    public bool Busy { get => (bool)GetValue(BusyProperty); set => SetValue(BusyProperty, value); }

    private readonly RotateTransform _turn = new();
    private Window? _window;

    public StatusBeacon()
    {
        IsHitTestVisible = false;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _turn;
        IsVisibleChanged += (_, _) => Spin();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.Activated += WindowChanged;
                _window.Deactivated += WindowChanged;
            }
            Spin();
        };
        Unloaded += (_, _) =>
        {
            _turn.BeginAnimation(RotateTransform.AngleProperty, null);
            if (_window is null) return;
            _window.Activated -= WindowChanged;
            _window.Deactivated -= WindowChanged;
            _window = null;
        };
    }

    private void WindowChanged(object? sender, EventArgs e) => Spin();

    // The app stays open all day: nothing moves behind other windows or in the tray unless a check is running.
    private void Spin()
    {
        var from = _turn.Angle % 360;
        _turn.BeginAnimation(RotateTransform.AngleProperty, null);
        _turn.Angle = from;
        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation || !Busy && _window?.IsActive != true) return;
        var turn = new DoubleAnimation(from, from + 360, TimeSpan.FromSeconds(Busy ? 2.4 : 24)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(turn, Busy ? 60 : 24);
        _turn.BeginAnimation(RotateTransform.AngleProperty, turn);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 - 1;
        if (Ink is not { } ink || radius < 12) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        foreach (var (share, opacity) in new[] { (1.0, 0.05), (0.82, 0.08), (0.66, 0.12) })
        {
            dc.PushOpacity(opacity);
            dc.DrawEllipse(ink, null, center, radius * share, radius * share);
            dc.Pop();
        }
        dc.PushOpacity(0.38);
        dc.DrawEllipse(null, new Pen(ink, 1), center, radius * 0.68, radius * 0.68);
        dc.DrawEllipse(null, new Pen(ink, 1.6) { DashStyle = new DashStyle([0.7, 2.6], 0) }, center, radius * 0.86, radius * 0.86);
        dc.Pop();
        var arcs = new StreamGeometry();
        using (var path = arcs.Open())
        {
            foreach (var start in new[] { -70d, 110d })
            {
                path.BeginFigure(On(start), false, false);
                path.ArcTo(On(start + 74), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
        }
        arcs.Freeze();
        dc.DrawGeometry(null, new Pen(ink, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, arcs);

        Point On(double degrees) => new(center.X + radius * Math.Cos(degrees * Math.PI / 180), center.Y + radius * Math.Sin(degrees * Math.PI / 180));
    }
}

/// <summary>A segmented level bar. Only a full score lights every cell.</summary>
internal sealed class MeterBar : FrameworkElement
{
    private static DependencyProperty Register(string name, Type type, object? value) => DependencyProperty.Register(name, type,
        typeof(MeterBar), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FractionProperty = Register(nameof(Fraction), typeof(double), 0d);
    public static readonly DependencyProperty InkProperty = Register(nameof(Ink), typeof(Brush), null);
    public static readonly DependencyProperty TrackProperty = Register(nameof(Track), typeof(Brush), null);
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    internal static int Lit(double fraction, int cells) => fraction <= 0 ? 0 : fraction >= 1 ? cells
        : Math.Clamp((int)Math.Round(fraction * cells), 1, cells - 1);

    protected override void OnRender(DrawingContext dc)
    {
        const double width = 5, step = 8;
        var cells = (int)((ActualWidth + step - width) / step);
        if (cells < 2) return;
        var lit = Lit(Fraction, cells);
        for (var i = 0; i < cells; i++)
        {
            var cell = new Rect(i * step, 0, width, ActualHeight);
            if (i >= lit)
            {
                dc.DrawRoundedRectangle(Track, null, cell, 1.5, 1.5);
                continue;
            }
            dc.PushOpacity(0.42 + 0.58 * (i + 1) / lit);
            dc.DrawRoundedRectangle(Ink, null, cell, 1.5, 1.5);
            dc.Pop();
        }
    }
}
