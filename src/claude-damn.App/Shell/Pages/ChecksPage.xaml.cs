namespace ClaudeDamn.App.Shell.Pages;

public partial class ChecksPage : System.Windows.Controls.UserControl
{
    internal ChecksPage(ChecksViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RevealSelection += CheckList.ScrollIntoView;
        string? currentId = viewModel.Detail?.Id;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(viewModel.Detail) || currentId == viewModel.Detail?.Id) return;
            currentId = viewModel.Detail?.Id;
            RawEvidence.IsExpanded = false;
            DetailScroller.ScrollToHome();
        };
    }
}
