using System.Windows.Controls;

namespace ClaudeDamn.App.Shell.Pages;

public partial class StatusPage : System.Windows.Controls.UserControl
{
    internal StatusPage(StatusViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
