using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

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
        PreviewMouseDown += (_, _) =>
        {
            // An empty spot does not take the focus by itself.
            if (Keyboard.FocusedElement is System.Windows.Controls.TextBox { DataContext: SlotCard, IsMouseOver: false }) Keyboard.ClearFocus();
        };
        Unloaded += (_, _) => viewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    // PasswordBox.Password is not bindable: copy it into the view model, and clear the box once the model clears it.
    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Password != PasswordInput.Password) _viewModel.Password = PasswordInput.Password;
    }

    private void NameInput_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        var input = (System.Windows.Controls.TextBox)sender;
        // It takes the focus only once it has been laid out.
        Dispatcher.InvokeAsync(() =>
        {
            input.Focus();
            input.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void NameInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // An input method uses both keys itself while it composes. They arrive as ImeProcessed then.
        ICommand? command = e.Key switch
        {
            Key.Enter => _viewModel.SaveNameCommand,
            Key.Escape => _viewModel.CancelNameCommand,
            _ => null
        };
        if (command is null) return;
        e.Handled = true;
        command.Execute(((FrameworkElement)sender).DataContext);
    }

    // As in Explorer, clicking elsewhere keeps what was typed.
    private void NameInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        _viewModel.SaveNameCommand.Execute(((FrameworkElement)sender).DataContext);

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountsViewModel.Password) && _viewModel.Password != PasswordInput.Password)
            PasswordInput.Password = _viewModel.Password;
    }
}
