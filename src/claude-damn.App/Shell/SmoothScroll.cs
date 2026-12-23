using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeDamn.App.Shell;

/// <summary>
/// Wheel scrolling that glides. WPF jumps a fixed distance for every wheel message, however small,
/// so a mouse wheel looks jerky and a touchpad, which sends many small messages, races ahead.
/// </summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached("IsEnabled", typeof(bool),
        typeof(SmoothScroll), new PropertyMetadata(false));
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty GlideProperty = DependencyProperty.RegisterAttached("Glide", typeof(Glide),
        typeof(SmoothScroll), new PropertyMetadata(null));

    private const double LineHeight = 32;

    // A class handler runs before ScrollViewer's own, but still after any inner list, text box or combo box has had its turn.
    static SmoothScroll() => EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));

    internal static bool IsMoving(ScrollViewer scroller) => scroller.GetValue(GlideProperty) is Glide { Running: true };

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var scroller = (ScrollViewer)sender;
        if (e.Handled || !GetIsEnabled(scroller) || scroller.ScrollableHeight <= 0) return;
        var lines = SystemParameters.WheelScrollLines;
        var notch = lines < 0 ? scroller.ViewportHeight : Math.Min(lines * LineHeight, scroller.ViewportHeight);
        if (scroller.GetValue(GlideProperty) is not Glide glide) scroller.SetValue(GlideProperty, glide = new Glide(scroller));
        // A touchpad already sends an eased stream of small steps: follow it exactly.
        glide.Move(-e.Delta * notch / Mouse.MouseWheelDeltaForOneLine,
            eased: Math.Abs(e.Delta) >= Mouse.MouseWheelDeltaForOneLine && SystemParameters.ClientAreaAnimation);
        e.Handled = true;
    }

    /// <summary>Moves one scroll viewer towards a target with a critically damped spring: no overshoot, and new notches keep the speed.</summary>
    private sealed class Glide(ScrollViewer scroller)
    {
        private const double Stiffness = 22;
        private double _position, _target, _velocity;
        private double? _applied;
        private TimeSpan? _time;
        private bool _eased;

        internal bool Running { get; private set; }

        internal void Move(double distance, bool eased)
        {
            if (!Running)
            {
                _position = _target = scroller.VerticalOffset;
                _velocity = 0;
                _applied = null;
                _time = null;
                Running = true;
                CompositionTarget.Rendering += Step;
            }
            // Turning the wheel back takes effect at once instead of finishing the old movement first.
            if (distance * (_target - _position) < 0) (_target, _velocity) = (_position, 0);
            _target = Math.Clamp(_target + distance, 0, scroller.ScrollableHeight);
            _eased = eased;
        }

        private void Step(object? sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == _time) return;
            var seconds = _time is { } last ? Math.Min((now - last).TotalSeconds, 0.05) : 1d / 60;
            _time = now;
            // The scroll bar, the keyboard or a jump to an item took over.
            if (_applied is { } applied && Math.Abs(scroller.VerticalOffset - Math.Clamp(applied, 0, scroller.ScrollableHeight)) > 1)
            {
                Stop();
                return;
            }
            _target = Math.Clamp(_target, 0, scroller.ScrollableHeight);
            if (_eased)
            {
                var offset = _position - _target;
                var pull = (_velocity + Stiffness * offset) * seconds;
                var decay = Math.Exp(-Stiffness * seconds);
                _position = _target + (offset + pull) * decay;
                _velocity = (_velocity - Stiffness * pull) * decay;
            }
            if (!_eased || Math.Abs(_position - _target) < 0.3 && Math.Abs(_velocity) < 8)
            {
                _position = _target;
                Stop();
            }
            _applied = _position;
            scroller.ScrollToVerticalOffset(_position);
        }

        // An idle handler would keep WPF drawing frames all day.
        private void Stop()
        {
            Running = false;
            CompositionTarget.Rendering -= Step;
        }
    }
}
