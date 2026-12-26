using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Shell;

/// <summary>
/// The language of the interface. Pages and view models stay Chinese; in English, the text on screen is replaced
/// after each layout and before it is drawn. This covers every window, tooltip and drop-down list of the program.
/// </summary>
internal static class UiLanguage
{
    public const string Auto = "auto", Chinese = "zh", English = "en";

    /// <summary>The Tag of text that is shown as it was written, such as release notes.</summary>
    public const string Original = "original";

    private sealed record Shown(string Source, string Text);

    private static readonly DependencyProperty[] Named =
        [FrameworkElement.ToolTipProperty, AutomationProperties.NameProperty, AutomationProperties.HelpTextProperty];
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, Shown>> Replaced = new();
    private static UIElement? _layout;

    private static string PreferenceFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "claude-damn", "language.txt");

    /// <summary>The user's choice: auto, zh or en.</summary>
    public static string Choice { get; private set; } = Auto;

    /// <summary>Raised after a change, for text outside WPF such as the tray menu.</summary>
    public static event Action? Changed;

    /// <summary>Auto shows Chinese on a Chinese Windows and English on any other.</summary>
    public static bool UsesEnglish(string choice, CultureInfo system) =>
        choice == English || choice != Chinese && system.TwoLetterISOLanguageName != "zh";

    public static void Load()
    {
        string choice;
        try { choice = File.ReadAllText(PreferenceFile).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { choice = Auto; }
        Apply(choice);
    }

    public static void Apply(string choice, bool persist = false)
    {
        Choice = choice is Chinese or English ? choice : Auto;
        UiText.English = UsesEnglish(Choice, CultureInfo.CurrentUICulture);
        if (UiText.English && _layout is null)
        {
            // Any element reports the layout of the whole thread, so one is enough for all windows.
            _layout = new UIElement();
            _layout.LayoutUpdated += (_, _) => Refresh();
        }
        if (_layout is not null) Refresh();
        Changed?.Invoke();
        if (!persist) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferenceFile)!);
            File.WriteAllText(PreferenceFile, Choice);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The language still applies until the program closes.
        }
    }

    private static void Refresh()
    {
        foreach (PresentationSource source in PresentationSource.CurrentSources)
            if (source.CheckAccess() && source.RootVisual is { } root)
            {
                if (root is Window window) Replace(window, Window.TitleProperty);
                Visit(root);
            }
    }

    private static void Visit(DependencyObject node)
    {
        // Hidden parts are visited when they get their layout.
        if (node is UIElement { Visibility: Visibility.Collapsed } or FrameworkElement { Tag: Original }) return;
        if (node is FrameworkElement)
            foreach (var property in Named) Replace(node, property);
        // Messages and reports are read-only boxes. Text the user can edit is never touched.
        if (node is System.Windows.Controls.TextBox { IsReadOnly: true }) Replace(node, System.Windows.Controls.TextBox.TextProperty);
        if (node is TextBlock text)
        {
            var runs = LogicalTreeHelper.GetChildren(text).OfType<Run>().ToArray();
            if (runs.Length == 0) Replace(text, TextBlock.TextProperty);
            else foreach (var run in runs) Replace(run, Run.TextProperty);
            return;
        }
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(node); i < count; i++) Visit(VisualTreeHelper.GetChild(node, i));
    }

    /// <summary>Changes only the shown value, so a binding keeps working and the next update is translated again.</summary>
    private static void Replace(DependencyObject target, DependencyProperty property)
    {
        if (target.GetValue(property) is not string { Length: > 0 } current) return;
        var known = Replaced.TryGetValue(target, out var values) && values.TryGetValue(property, out var shown) && shown.Text == current
            ? shown : null;
        var source = known?.Source ?? current;
        var wanted = UiText.Show(source);
        if (wanted == current) return;
        Replaced.GetOrCreateValue(target)[property] = new(source, wanted);
        target.SetCurrentValue(property, wanted);
    }
}
