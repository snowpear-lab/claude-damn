namespace ClaudeDamn.App.Runtime;

/// <summary>Dialogs the coordinator may need. Implemented by the active window.</summary>
public interface IUserPrompt
{
    /// <summary>Bring the main window to the front (e.g. before showing a dialog from the tray).</summary>
    void ShowMainWindow();

    void Alert(string title, string message, bool warning = true);

    bool Confirm(string title, string message, bool warning = true, string action = "继续");

    /// <summary>For a question where both answers go on: names the second one instead of "取消".</summary>
    bool Choose(string title, string message, string action, string other) => Confirm(title, message, false, action);
}

/// <summary>Desktop notifications (tray balloon).</summary>
public interface INotifier
{
    void Notify(string title, string message, bool warning, int timeoutMs);
}

/// <summary>Output of maintenance operations.</summary>
public sealed record ToolOutputEvent(string Text, bool Append);

/// <summary>The main window, whichever UI is running. The single-instance signal brings it forward.</summary>
public interface IMainWindowHost
{
    void BringToFrontFromExternalSignal();
}
