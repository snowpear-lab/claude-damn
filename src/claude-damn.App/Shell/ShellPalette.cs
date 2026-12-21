using System.ComponentModel;
using System.IO;
using Wpf.Ui.Appearance;
using Color = System.Windows.Media.Color;

namespace ClaudeDamn.App.Shell;

// Live brush colours keep cached pages, converters and charts on the same theme.
internal sealed class ShellPalette : INotifyPropertyChanged
{
    private static readonly Dictionary<string, (Color Dark, Color Light)> Colors = new()
    {
        ["Window"] = (Hex("#191A1E"), Hex("#F6F5F2")),
        ["Surface"] = (Hex("#121316"), Hex("#EFEEEA")),
        ["Card"] = (Hex("#1D1E22"), Hex("#FFFFFF")),
        ["CardBorder"] = (Hex("#34353A"), Hex("#DFDED9")),
        ["Divider"] = (Hex("#303136"), Hex("#E9E7E1")),
        ["Hover"] = (Hex("#292A30"), Hex("#F4F2EE")),
        ["Selected"] = (Hex("#3D2D28"), Hex("#FDE9DF")),
        ["Track"] = (Hex("#36373D"), Hex("#E6E4DF")),
        ["NavHover"] = (Hex("#25262B"), Hex("#EAE8E4")),
        ["Inset"] = (Hex("#16171B"), Hex("#F6F5F1")),
        ["Text"] = (Hex("#F4F3F1"), Hex("#242426")),
        ["TextSecondary"] = (Hex("#BCBDC5"), Hex("#55565D")),
        ["TextTertiary"] = (Hex("#A0A1AB"), Hex("#6A696B")),
        ["Primary"] = (Hex("#F69B72"), Hex("#B74620")),
        ["PrimaryHover"] = (Hex("#FFB490"), Hex("#9F3717")),
        ["OnPrimary"] = (Hex("#2B140A"), Hex("#FFFFFF")),
        ["Ok"] = (Hex("#70D7AB"), Hex("#166C50")),
        ["OkSoft"] = (Hex("#1D372E"), Hex("#E0F3E9")),
        ["Warn"] = (Hex("#F1BD79"), Hex("#8D500B")),
        ["WarnSoft"] = (Hex("#402F21"), Hex("#FCECD6")),
        ["Error"] = (Hex("#FF918B"), Hex("#AE3335")),
        ["ErrorSoft"] = (Hex("#412428"), Hex("#FCE4E3")),
        ["Neutral"] = (Hex("#BBBDC8"), Hex("#5D5D65")),
        ["NeutralSoft"] = (Hex("#2C2D32"), Hex("#EFEEEA")),
        ["Copper"] = (Hex("#F79367"), Hex("#C45628")),
    };

    private static Color Hex(string value) => (Color)System.Windows.Media.ColorConverter.ConvertFromString(value);
    private static string Preference => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "claude-damn", "appearance.txt");

    public static bool ReadDark()
    {
        try { return File.ReadAllText(Preference).Trim() != "light"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public bool Dark { get; private set; } = true;
    public Color this[string key] => Dark ? Colors[key].Dark : Colors[key].Light;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Apply(bool dark, bool persist = false)
    {
        Dark = dark;
        var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(theme, Wpf.Ui.Controls.WindowBackdropType.None, false);
        ApplicationAccentColorManager.Apply(this["Primary"], theme);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        if (!persist) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
            File.WriteAllText(Preference, dark ? "dark" : "light");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The theme still applies for the current session on a read-only profile.
        }
    }
}
