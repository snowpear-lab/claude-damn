using System.Windows.Controls;

namespace ClaudeDamn.App.Shell.Pages;

public partial class StatusPage : System.Windows.Controls.UserControl
{
    internal StatusPage(StatusViewModel viewModel, SettingsViewModel settings)
    {
        InitializeComponent();
        ProtectionBar.DataContext = settings;
        DataContext = viewModel;
        viewModel.OpenCliSetup += Gateway.OpenCliSetup;
    }

    private void OpenCliSettings(object sender, System.Windows.RoutedEventArgs e) => Gateway.OpenCliSetup();

    private void ToggleSources(object sender, System.Windows.RoutedEventArgs e)
    {
        var expand = !SourcePanel.IsVisible;
        SourcePanel.Visibility = expand ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        SourceButton.Content = expand ? "收起明细" : "来源明细";
        if (expand) SourcePanel.BringIntoView();
    }
}
