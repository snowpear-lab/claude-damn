using System.ComponentModel;
using System.Windows;

namespace ClaudeDamn.App.Shell.Pages;

public partial class SettingsPage : System.Windows.Controls.UserControl
{
    private readonly SettingsViewModel _viewModel;

    internal SettingsPage(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) => viewModel.Form.PropertyChanged += Form_PropertyChanged;
        Unloaded += (_, _) => viewModel.Form.PropertyChanged -= Form_PropertyChanged;
    }

    // PasswordBox.Password is not bindable: copy it into the form, and clear the box when the form reloads.
    private void IpRepKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Form.IpRepKey != IpRepKeyBox.Password) _viewModel.Form.IpRepKey = IpRepKeyBox.Password;
    }

    private void ClashFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Clash 配置文件夹" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _viewModel.Form.ClashFolder = dialog.FolderName;
    }

    private void Form_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsForm.IpRepKey) && _viewModel.Form.IpRepKey != IpRepKeyBox.Password)
            IpRepKeyBox.Password = _viewModel.Form.IpRepKey;
    }
}
