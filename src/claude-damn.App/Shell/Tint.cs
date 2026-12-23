using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media;
using Binding = System.Windows.Data.Binding;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace ClaudeDamn.App.Shell;

/// <summary>
/// See-through versions of a theme brush that keep following its colour.
/// DrawingContext.PushOpacity gives every call its own offscreen layer, and all of them are redrawn on each scrolled frame.
/// Drawing with a tinted brush needs no layer.
/// </summary>
internal static class Tint
{
    private const int Levels = 50;
    private static readonly ConditionalWeakTable<Brush, ConcurrentDictionary<int, Brush>> Cache = new();

    /// <summary>The brush at an opacity from 0 to 1, in steps of 2 percent.</summary>
    public static Brush At(Brush ink, double opacity)
    {
        var level = (int)Math.Round(Math.Clamp(opacity, 0, 1) * Levels);
        return level == Levels ? ink : Cache.GetOrCreateValue(ink).GetOrAdd(level, _ => Create(ink, (double)level / Levels));
    }

    /// <summary>A vertical fill that starts at the given opacity and fades to nothing at the bottom.</summary>
    public static Brush Fade(Brush ink, double opacity) => ink is not SolidColorBrush solid ? At(ink, opacity / 2)
        : Cache.GetOrCreateValue(ink).GetOrAdd(-(int)Math.Round(opacity * Levels), _ =>
        {
            var top = new GradientStop { Offset = 0 };
            var bottom = new GradientStop { Offset = 1 };
            Follow(top, GradientStop.ColorProperty, solid, opacity);
            Follow(bottom, GradientStop.ColorProperty, solid, 0);
            return Seal(new LinearGradientBrush([top, bottom], 90), ink);
        });

    private static Brush Create(Brush ink, double opacity)
    {
        if (ink is not SolidColorBrush solid)
        {
            var copy = ink.CloneCurrentValue();
            copy.Opacity *= opacity;
            return Seal(copy, ink);
        }
        var tinted = new SolidColorBrush();
        Follow(tinted, SolidColorBrush.ColorProperty, solid, opacity);
        return Seal(tinted, ink);
    }

    private static void Follow(System.Windows.DependencyObject target, System.Windows.DependencyProperty property, SolidColorBrush ink, double opacity)
    {
        if (ink.IsFrozen) target.SetValue(property, Alpha(ink.Color, opacity));
        else BindingOperations.SetBinding(target, property, new Binding(nameof(SolidColorBrush.Color))
            { Source = ink, Converter = AlphaConverter.Instance, ConverterParameter = opacity });
    }

    // A frozen brush never changes and may be shared between threads, so its tints are frozen too.
    private static Brush Seal(Brush brush, Brush ink)
    {
        if (ink.IsFrozen) brush.Freeze();
        return brush;
    }

    private static Color Alpha(Color color, double opacity) => Color.FromArgb((byte)Math.Round(color.A * opacity), color.R, color.G, color.B);

    private sealed class AlphaConverter : IValueConverter
    {
        public static readonly AlphaConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            Alpha((Color)value, (double)parameter);
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
