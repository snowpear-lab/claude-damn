namespace ClaudeDamn.App.Shell.Pages;

public partial class ChecksPage : System.Windows.Controls.UserControl
{
    internal ChecksPage(ChecksViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChecksViewModel.SelectedItem) && viewModel.SelectedItem is { } item)
                CheckList.ScrollIntoView(item);
        };
    }
}
