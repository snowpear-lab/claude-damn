namespace ClaudeDamn.App.Shell.Pages;

public partial class ChecksPage : System.Windows.Controls.UserControl
{
    internal ChecksPage(ChecksViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RevealSelection += CheckList.ScrollIntoView;
    }
}
