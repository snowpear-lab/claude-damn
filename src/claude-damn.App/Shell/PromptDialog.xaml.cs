using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Shell;

internal partial class PromptDialog : Window
{
    internal PromptDialog(string title, string message, bool warning, string? action = null, string cancel = "取消",
        ClaudeDamnUpdate? update = null)
    {
        InitializeComponent();
        Title = title;
        Body.Text = message;
        if (!warning)
        {
            IconPlate.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "ShellSelectedBrush");
            Glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ShellPrimaryBrush");
            Glyph.Data = Geometry.Parse("M12,2.5 A9.5,9.5 0 1 1 12,21.5 A9.5,9.5 0 1 1 12,2.5 M12,11 V16 M12,7.5 V7.7");
        }

        var confirm = action != null;
        Accept.Content = action ?? "关闭";
        Cancel.Content = cancel;
        Cancel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        Cancel.IsDefault = confirm;
        Accept.IsDefault = !confirm;
        MaxHeight = Math.Min(update == null ? 700 : 760, SystemParameters.WorkArea.Height);
        if (update != null)
        {
            // Only the notes give way when the screen is small.
            Width = 660;
            NotesRow.Height = new(1, GridUnitType.Star);
            BodyRow.Height = GridLength.Auto;
            NotesArea.Visibility = Visibility.Visible;
            Notes.Content = update.Notes.Length > 0 ? new ReleaseNotesPanel(update.Notes)
                : new System.Windows.Controls.TextBlock { Text = "没有读到这个版本的更新说明，请在 GitHub 查看。", TextWrapping = TextWrapping.Wrap };
            NotesPage.Click += (_, _) => OpenPage(update.ReleaseUri);
        }
        MaxWidth = SystemParameters.WorkArea.Width;
        Loaded += (_, _) => (confirm ? Cancel : Accept).Focus();
    }

    internal static bool ShowPrompt(Window owner, string title, string message, bool warning, string? action = null,
        string cancel = "取消", ClaudeDamnUpdate? update = null)
    {
        var dialog = new PromptDialog(title, message, warning, action, cancel, update);
        if (owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            dialog.Owner = owner;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        return dialog.ShowDialog() == true;
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    // The update check accepts only an https address on github.com.
    private static void OpenPage(Uri page)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();
    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
