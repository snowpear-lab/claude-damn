using System.ComponentModel;

namespace ClaudeDamn.App.Shell.Pages;

public partial class ToolsPage : System.Windows.Controls.UserControl
{
    private readonly ToolsViewModel _viewModel;

    internal ToolsPage(ToolsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) => viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Unloaded += (_, _) => viewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    // Appended output stays in view.
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolsViewModel.CurrentTab)) ToolList.ScrollToTop();
        if (e.PropertyName == nameof(ToolsViewModel.Output))
            Dispatcher.BeginInvoke(() =>
            {
                if (_viewModel.HasDesktopReport || _viewModel.OutputTitle == "Claude Code 隐私") OutputBox.ScrollToHome();
                else OutputBox.ScrollToEnd();
            }, System.Windows.Threading.DispatcherPriority.Background);
    }
}
