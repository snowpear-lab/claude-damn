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
        ["Window"] = (Hex("#060911"), Hex("#EDF2FA")),
        ["Surface"] = (Hex("#0B101C"), Hex("#F8FAFE")),
        ["Card"] = (Hex("#101726"), Hex("#FFFFFF")),
        ["CardTop"] = (Hex("#EB172036"), Hex("#F7FFFFFF")),
        ["CardBottom"] = (Hex("#EB0C1220"), Hex("#F7F8FAFF")),
        ["CardBorder"] = (Hex("#25314C"), Hex("#D3DDED")),
        ["CardEdge"] = (Hex("#465B87"), Hex("#AFC0DC")),
        ["Divider"] = (Hex("#1F2A43"), Hex("#E2E9F4")),
        ["Hover"] = (Hex("#1B263D"), Hex("#EDF3FC")),
        ["Selected"] = (Hex("#29FF7A45"), Hex("#1ADB4A10")),
        ["Track"] = (Hex("#27334E"), Hex("#D9E2F0")),
        ["NavHover"] = (Hex("#182238"), Hex("#DFE8F6")),
        ["Inset"] = (Hex("#080D18"), Hex("#F2F6FC")),
        ["InputBorder"] = (Hex("#566A93"), Hex("#7E8FAC")),
        ["Text"] = (Hex("#EEF3FF"), Hex("#0D1930")),
        ["TextSecondary"] = (Hex("#B4C1DA"), Hex("#40506C")),
        ["TextTertiary"] = (Hex("#8D9CBA"), Hex("#566783")),
        ["Primary"] = (Hex("#FF8C5A"), Hex("#BC3F0C")),
        ["PrimaryHover"] = (Hex("#FFA680"), Hex("#9C3208")),
        ["PrimaryTop"] = (Hex("#FFA264"), Hex("#CC4A12")),
        ["PrimaryBottom"] = (Hex("#FF5F38"), Hex("#A93309")),
        ["OnPrimary"] = (Hex("#210B04"), Hex("#FFFFFF")),
        ["Ok"] = (Hex("#42EBB4"), Hex("#06775A")),
        ["OkSoft"] = (Hex("#2142EBB4"), Hex("#DCF6EC")),
        ["Warn"] = (Hex("#FFCB61"), Hex("#875100")),
        ["WarnSoft"] = (Hex("#21FFCB61"), Hex("#FFF0D3")),
        ["Error"] = (Hex("#FF7583"), Hex("#B0282F")),
        ["ErrorSoft"] = (Hex("#26FF7583"), Hex("#FDE5E6")),
        ["Neutral"] = (Hex("#A3B9DE"), Hex("#4A5F80")),
        ["NeutralSoft"] = (Hex("#1FA3B9DE"), Hex("#E8EEF8")),
        ["Download"] = (Hex("#55CBFF"), Hex("#1467C4")),
        ["Copper"] = (Hex("#FF9462"), Hex("#C54814")),
        ["Ember"] = (Hex("#3DFF6B3A"), Hex("#26FF7A45")),
        ["Ion"] = (Hex("#2E3FA9FF"), Hex("#2E5AA8FF")),
        ["Lattice"] = (Hex("#2E86A6E6"), Hex("#336F8DBE")),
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

    /// <summary>A key ending in "Fade" is the same colour at zero alpha, for the clear end of a gradient.</summary>
    public Color this[string key]
    {
        get
        {
            var fade = key.EndsWith("Fade", StringComparison.Ordinal);
            var (dark, light) = Colors[fade ? key[..^4] : key];
            var color = Dark ? dark : light;
            return fade ? Color.FromArgb(0, color.R, color.G, color.B) : color;
        }
    }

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
