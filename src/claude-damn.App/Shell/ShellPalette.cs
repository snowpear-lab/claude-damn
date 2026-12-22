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
        ["Window"] = (Hex("#171B22"), Hex("#F1F4F8")),
        ["Surface"] = (Hex("#101319"), Hex("#F7F9FC")),
        ["Card"] = (Hex("#1A1F28"), Hex("#FFFFFF")),
        ["CardBorder"] = (Hex("#303743"), Hex("#DDE3EC")),
        ["Divider"] = (Hex("#2C333F"), Hex("#E6EBF2")),
        ["Hover"] = (Hex("#272F3D"), Hex("#F2F5F9")),
        ["Selected"] = (Hex("#402C26"), Hex("#FFE9DC")),
        ["Track"] = (Hex("#333C49"), Hex("#E6EBF2")),
        ["NavHover"] = (Hex("#232A35"), Hex("#E7EBF2")),
        ["Inset"] = (Hex("#131821"), Hex("#F5F7FA")),
        ["Text"] = (Hex("#F1F4FA"), Hex("#172235")),
        ["TextSecondary"] = (Hex("#C0C9D7"), Hex("#46566B")),
        ["TextTertiary"] = (Hex("#9AA9BE"), Hex("#5B6B81")),
        ["Primary"] = (Hex("#FFA477"), Hex("#BA4515")),
        ["PrimaryHover"] = (Hex("#FFB891"), Hex("#9F350F")),
        ["OnPrimary"] = (Hex("#2B160D"), Hex("#FFFFFF")),
        ["Ok"] = (Hex("#5BDEB5"), Hex("#08775D")),
        ["OkSoft"] = (Hex("#143A34"), Hex("#DEF7EE")),
        ["Warn"] = (Hex("#F1BD79"), Hex("#8D500B")),
        ["WarnSoft"] = (Hex("#402F21"), Hex("#FCECD6")),
        ["Error"] = (Hex("#FF918B"), Hex("#AE3335")),
        ["ErrorSoft"] = (Hex("#412428"), Hex("#FCE4E3")),
        ["Neutral"] = (Hex("#B2BFD3"), Hex("#526379")),
        ["NeutralSoft"] = (Hex("#283140"), Hex("#EBEFF5")),
        ["Download"] = (Hex("#78B8FF"), Hex("#2867C3")),
        ["Copper"] = (Hex("#FF9966"), Hex("#CA501C")),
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

    internal void SetDark(bool dark)
    {
        Dark = dark;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    public void Apply(bool dark, bool persist = false)
    {
        SetDark(dark);
        var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(theme, Wpf.Ui.Controls.WindowBackdropType.None, false);
        ApplicationAccentColorManager.Apply(this["Primary"], theme);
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
