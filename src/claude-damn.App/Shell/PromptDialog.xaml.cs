using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeDamn.App.Shell;

internal partial class PromptDialog : Window
{
    internal PromptDialog(string title, string message, bool warning, string? action = null, string cancel = "取消")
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
        MaxHeight = Math.Min(540, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        Loaded += (_, _) => (confirm ? Cancel : Accept).Focus();
    }

    internal static bool ShowPrompt(Window owner, string title, string message, bool warning, string? action = null,
        string cancel = "取消")
    {
        var dialog = new PromptDialog(title, message, warning, action, cancel);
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

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();
    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
