using System.Windows;

namespace ClaudeDamn.App;

public partial class MainWindow
{
    private async void UpdateButton_Click(object sender, RoutedEventArgs e) =>
        await _coordinator.UpdateActionAsync();

    private void RenderUpdateState()
    {
        if (!string.IsNullOrEmpty(State.UpdateStatus))
        {
            UpdateStatusText.Text = State.UpdateStatus;
        }

        if (!State.UpdateChecking)
        {
            UpdateButton.Content = State.AvailableUpdate is { } update ? $"更新到 v{update.Version}" : "检查更新";
        }

        var working = State.UpdateChecking || State.UpdateInstalling;
        ButtonVisuals.SetIsBusy(UpdateButton, working);
        UpdateButton.IsEnabled = !working && !OperationInProgress && !State.Exiting && !_coordinator.ExitAllowed;
    }
}
