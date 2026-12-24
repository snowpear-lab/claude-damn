using System.IO;
using System.Windows;
using System.Windows.Forms;
using ClaudeDamn.App.Shell;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

/// <summary>Tray icon, its menu, balloons and the bottom-right compact window. Shared by every main window.</summary>
internal sealed class TrayHost : INotifier, IDisposable
{
    private readonly ProtectionCoordinator _coordinator;
    private readonly Action _showWindow;
    private readonly Action _showTripReason;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _compactWindowMenuItem;
    private MiniStatusWindow? _compactWindow;
    private bool _compactWindowEnabled;
    private Action<MiniStatusWindow>? _lastCompactUpdate;

    public TrayHost(ProtectionCoordinator coordinator, Action showWindow, Action showTripReason)
    {
        _coordinator = coordinator;
        _showWindow = showWindow;
        _showTripReason = showTripReason;
        _compactWindowEnabled = coordinator.StateStore.Load().CompactWindowEnabled;

        _trayIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "claude-damn",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip()
        };
        _trayIcon.ContextMenuStrip.Items.Add("打开面板", null, (_, _) => _showWindow());
        _trayIcon.ContextMenuStrip.Items.Add("安全启动 Claude", null, (_, _) => _ = _coordinator.LaunchClaudeAsync());
        _trayIcon.ContextMenuStrip.Items.Add("启动 T3 Code（Claude CLI）", null, (_, _) => _ = _coordinator.LaunchT3CodeAsync());
        _trayIcon.ContextMenuStrip.Items.Add("打开 Claude 专用窗口", null, (_, _) => _ = _coordinator.OpenClaudeWindowAsync());
        _compactWindowMenuItem = new ToolStripMenuItem("保留右下角小窗口", null, CompactWindowMenuItem_Click)
        {
            CheckOnClick = true,
            Checked = _compactWindowEnabled
        };
        _trayIcon.ContextMenuStrip.Items.Add(_compactWindowMenuItem);
        _trayIcon.ContextMenuStrip.Items.Add("退出并恢复时区与网络策略", null, (_, _) => _ = _coordinator.ExitAsync());
        TranslateMenu();
        UiLanguage.Changed += TranslateMenu;
        _trayIcon.DoubleClick += (_, _) => _showWindow();
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            _showWindow();
            if (_coordinator.State.Blocked || _coordinator.State.CliBlocked) _showTripReason();
        };
    }

    private void TranslateMenu()
    {
        foreach (ToolStripItem item in _trayIcon.ContextMenuStrip!.Items)
        {
            item.Tag ??= item.Text;
            item.Text = UiText.Show((string?)item.Tag);
        }
    }

    public void Notify(string title, string message, bool warning, int timeoutMs) =>
        _trayIcon.ShowBalloonTip(timeoutMs, UiText.Show(title), UiText.Show(message), warning ? ToolTipIcon.Warning : ToolTipIcon.Info);

    /// <summary>Shows the compact window if the user kept it on. Call once the first check finished.</summary>
    public void RestoreCompactWindow()
    {
        if (_compactWindowEnabled && !_coordinator.State.Exiting && !_coordinator.ExitAllowed)
        {
            ShowCompactWindow();
        }
    }

    /// <summary>Pushes the compact window's content; remembered for when it is opened later.</summary>
    public void UpdateCompact(Action<MiniStatusWindow> update)
    {
        _lastCompactUpdate = update;
        if (_compactWindow is not null) update(_compactWindow);
    }

    public void HideIcon() => _trayIcon.Visible = false;

    public void Dispose()
    {
        UiLanguage.Changed -= TranslateMenu;
        _compactWindow?.Close();
        _trayIcon.Dispose();
    }

    private void CompactWindowMenuItem_Click(object? sender, EventArgs e)
    {
        _compactWindowEnabled = _compactWindowMenuItem.Checked;
        var state = _coordinator.StateStore.Load();
        _coordinator.StateStore.Save(state with { CompactWindowEnabled = _compactWindowEnabled });

        if (_compactWindowEnabled)
        {
            ShowCompactWindow();
        }
        else
        {
            _compactWindow?.Close();
            _compactWindow = null;
        }
    }

    private void ShowCompactWindow()
    {
        if (_compactWindow is null)
        {
            _compactWindow = new MiniStatusWindow();
            _compactWindow.OpenRequested += _showWindow;
            _compactWindow.Closed += (_, _) => _compactWindow = null;
        }

        _lastCompactUpdate?.Invoke(_compactWindow);
        _compactWindow.Show();
        var workArea = SystemParameters.WorkArea;
        _compactWindow.Left = Math.Max(workArea.Left + 8, workArea.Right - _compactWindow.Width - 16);
        _compactWindow.Top = Math.Max(workArea.Top + 8, workArea.Bottom - _compactWindow.Height - 16);
    }

    internal static string IconPath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "claude-damn.ico");
    internal static string BrandImagePath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "claude-damn-icon.png");

    // Use the source PNG for the in-app brand mark. The ICO is optimized for shell/tray sizes.
    internal static System.Windows.Media.Imaging.BitmapSource? BrandImage { get; } = LoadBrandImage();

    private static System.Windows.Media.Imaging.BitmapSource? LoadBrandImage()
    {
        var path = File.Exists(BrandImagePath) ? BrandImagePath : IconPath;
        if (!File.Exists(path)) return null;
        var image = new System.Windows.Media.Imaging.BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path, UriKind.Absolute);
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat;
        image.EndInit();
        image.Freeze();
        return image;
    }


    private static System.Drawing.Icon LoadTrayIcon() =>
        File.Exists(IconPath) ? new System.Drawing.Icon(IconPath) : System.Drawing.SystemIcons.Shield;
}
