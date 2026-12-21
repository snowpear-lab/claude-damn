using System.Windows;

namespace ClaudeDamn.App;

public partial class MainWindow
{
    private async void ReconnectHelperButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.ReconnectHelperAsync);

    private async void EnableWfpButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.EnableWfpAsync);

    private async void DisableWfpButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.DisableWfpAsync);

    private async void AdaptRegionButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.AdaptRegionAsync);

    private async void OneClickFixButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.OneClickFixAsync);

    private async void SyncLocaleButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.SyncLocaleAsync);

    private async void ClashStatusButton_Click(object sender, RoutedEventArgs e)
    {
        ButtonVisuals.SetIsBusy(BtnClashStatus, true);
        try
        {
            await _coordinator.ClashStatusAsync();
        }
        finally
        {
            ButtonVisuals.SetIsBusy(BtnClashStatus, false);
        }
    }

    private async void WriteClashRulesButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.WriteClashRulesAsync);

    private async void DisconnectTest_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(sender, _coordinator.DisconnectTestAsync);

    private async void FingerprintButton_Click(object sender, RoutedEventArgs e) =>
        await RunInspectionAsync(BtnFingerprint, _coordinator.FingerprintAsync);

    private async void CliInfoButton_Click(object sender, RoutedEventArgs e) =>
        await RunInspectionAsync(BtnCliInfo, _coordinator.CliInfoAsync);

    private static async Task RunInspectionAsync(System.Windows.Controls.Button button, Func<Task> inspect)
    {
        ButtonVisuals.SetIsBusy(button, true);
        try
        {
            await inspect();
        }
        finally
        {
            ButtonVisuals.SetIsBusy(button, false);
        }
    }

    private async void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出脱敏诊断包",
            Filter = "ZIP 诊断包 (*.zip)|*.zip",
            FileName = $"claude-damn-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await _coordinator.ExportDiagnosticsAsync(dialog.FileName);
    }

    private void OpenSafeBrowserButton_Click(object sender, RoutedEventArgs e) =>
        _coordinator.OpenSafeBrowser(SafeBrowserUrlBox.Text ?? string.Empty);

    private async void LaunchClaudeButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(BtnLaunchClaude, _coordinator.LaunchClaudeAsync);

    private void PickProxyConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择独立代理诊断私有配置文件",
            Filter = "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            ProxyDiagUrlBox.Text = dialog.FileName;
        }
    }

    private async void DiagnoseProxyButton_Click(object sender, RoutedEventArgs e)
    {
        ButtonVisuals.SetIsBusy(BtnDiagnoseProxy, true);
        try
        {
            await _coordinator.DiagnoseProxyAsync(ProxyDiagUrlBox.Text ?? string.Empty);
        }
        finally
        {
            ButtonVisuals.SetIsBusy(BtnDiagnoseProxy, false);
        }
    }

    private void ClearToolOutputButton_Click(object sender, RoutedEventArgs e)
    {
        ToolOutputTextBox.Clear();
    }

    private void AppendToolOutput(string line)
    {
        var current = ToolOutputTextBox.Text;
        ToolOutputTextBox.Text = string.IsNullOrWhiteSpace(current)
            ? line
            : current + Environment.NewLine + line;
        ToolOutputTextBox.ScrollToEnd();
    }
}
