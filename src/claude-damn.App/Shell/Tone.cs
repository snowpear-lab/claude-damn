using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WpfBrush = System.Windows.Media.Brush;

namespace ClaudeDamn.App.Shell;

/// <summary>The only colours the new UI uses: green, amber, red, grey.</summary>
internal enum Tone
{
    /// <summary>Plain text, not a status.</summary>
    Default,
    Neutral,
    Ok,
    Warn,
    Error
}

internal static class Tones
{
    /// <summary>Maps the legacy brush keys that Core/App presentation code returns to a tone.</summary>
    public static Tone FromKey(string? key) => key switch
    {
        "StatusOkBrush" or "StatusOkBackgroundBrush" => Tone.Ok,
        "StatusWarnBrush" or "StatusWarnBackgroundBrush" => Tone.Warn,
        "StatusErrorBrush" or "StatusErrorBackgroundBrush" => Tone.Error,
        "TextBrush" or null or "" => Tone.Default,
        _ => Tone.Neutral
    };
}

internal sealed class ToneBrushConverter : IValueConverter
{
    public WpfBrush? Ok { get; set; }
    public WpfBrush? Warn { get; set; }
    public WpfBrush? Error { get; set; }
    public WpfBrush? Neutral { get; set; }
    public WpfBrush? Default { get; set; }

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        Tone.Ok => Ok,
        Tone.Warn => Warn,
        Tone.Error => Error,
        Tone.Default => Default ?? Neutral,
        _ => Neutral
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
