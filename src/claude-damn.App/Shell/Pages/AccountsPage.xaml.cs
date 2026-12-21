using System.ComponentModel;
using System.Windows;

namespace ClaudeDamn.App.Shell.Pages;

public partial class AccountsPage : System.Windows.Controls.UserControl
{
    private readonly AccountsViewModel _viewModel;

    internal AccountsPage(AccountsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) =>
        {
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
            viewModel.RefreshCommand.Execute(null);
        };
        Unloaded += (_, _) => viewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    // PasswordBox.Password is not bindable: copy it into the view model, and clear the box once the model clears it.
    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Password != PasswordInput.Password) _viewModel.Password = PasswordInput.Password;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountsViewModel.Password) && _viewModel.Password != PasswordInput.Password)
            PasswordInput.Password = _viewModel.Password;
    }
}
