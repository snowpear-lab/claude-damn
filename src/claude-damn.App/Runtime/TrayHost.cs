using System.ComponentModel;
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
    private readonly TrayMenu _menu;
    private readonly TrayMenuStatus _status;
    private readonly TrayMenuItem _tripMenuItem;
    private readonly TrayMenuItem _compactWindowMenuItem;
    private readonly TrayMenuItem _exitMenuItem;
    private readonly TrayMenuItem[] _actions;
    private MiniStatusWindow? _compactWindow;
    private bool _compactWindowEnabled;
    private Action<MiniStatusWindow>? _lastCompactUpdate;

    public TrayHost(ProtectionCoordinator coordinator, Action showWindow, Action showTripReason)
    {
        _coordinator = coordinator;
        _showWindow = showWindow;
        _showTripReason = showTripReason;
        _compactWindowEnabled = coordinator.StateStore.Load().CompactWindowEnabled;

        _menu = new TrayMenu(System.Windows.Application.Current?.TryFindResource("ShellPalette") as ShellPalette ?? new ShellPalette());
        _status = new TrayMenuStatus(_menu);
        _tripMenuItem = new TrayMenuItem(_menu, "\uE7BA", "查看阻断原因", OpenTripReason) { Accent = "Warn" };
        _compactWindowMenuItem = new TrayMenuItem(_menu, "\uE7F4", "右下角小窗口", ToggleCompactWindow)
        {
            CheckOnClick = true,
            Checked = _compactWindowEnabled
        };
        _exitMenuItem = new TrayMenuItem(_menu, "\uE7E8", "退出并关闭所有 Claude", () => _ = _coordinator.ExitAsync()) { Accent = "Error" };
        _actions =
        [
            new TrayMenuItem(_menu, "\uE72C", "完整检查", () => _ = _coordinator.FullCheckAsync()),
            new TrayMenuItem(_menu, "\uE768", "安全启动 Claude", () => _ = _coordinator.LaunchClaudeAsync()),
            new TrayMenuItem(_menu, "\uE756", "启动 T3 Code（Claude CLI）", () => _ = _coordinator.LaunchT3CodeAsync()),
            new TrayMenuItem(_menu, "\uE774", "打开 Claude 专用窗口", () => _ = _coordinator.OpenClaudeWindowAsync())
        ];
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _status, new ToolStripSeparator(),
            _tripMenuItem, new TrayMenuItem(_menu, "\uE80F", "打开面板", _showWindow), _actions[0], new ToolStripSeparator(),
            _actions[1], _actions[2], _actions[3], new ToolStripSeparator(),
            _compactWindowMenuItem, new ToolStripSeparator(),
            _exitMenuItem
        });

        _trayIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "claude-damn",
            Visible = true,
            ContextMenuStrip = _menu
        };
        _coordinator.State.PropertyChanged += State_PropertyChanged;
        UiLanguage.Changed += TranslateMenu;
        TranslateMenu();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _showWindow();
        };
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (_coordinator.State.Blocked || _coordinator.State.CliBlocked) OpenTripReason();
            else _showWindow();
        };
    }

    private void TranslateMenu()
    {
        foreach (var item in _menu.Items.OfType<TrayMenuItem>())
        {
            item.Tag ??= item.Text;
            item.Text = UiText.Show((string?)item.Tag);
        }
        RefreshStatus();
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

    internal ContextMenuStrip Menu => _menu;

    public void HideIcon() => _trayIcon.Visible = false;

    public void Dispose()
    {
        UiLanguage.Changed -= TranslateMenu;
        _coordinator.State.PropertyChanged -= State_PropertyChanged;
        _compactWindow?.Close();
        _trayIcon.Dispose();
        _menu.Dispose();
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.Badge) or nameof(AppState.RenderRevision) or nameof(AppState.CurrentOperation) or
            nameof(AppState.Trip) or nameof(AppState.CliTrip) or nameof(AppState.Exiting))
            RefreshStatus();
    }

    private void RefreshStatus()
    {
        var state = _coordinator.State;
        var exit = ShellViewModel.DescribeExit(state.Presented?.Network);
        _status.Update(UiText.Show(state.Badge.Label), UiText.Show(state.Exiting ? "正在退出…" : state.CurrentOperation ?? exit),
            Tones.FromKey(state.Badge.ForegroundResourceKey));
        _trayIcon.Text = $"claude-damn · {UiText.Show(state.Badge.Label)}\n{UiText.Show(exit)}";
        _tripMenuItem.Available = state.Blocked || state.CliBlocked;
        // The coordinator runs one operation at a time and ignores a second one.
        foreach (var action in _actions) action.Enabled = !state.IsBusy && !state.Exiting;
        _exitMenuItem.Enabled = !state.Exiting;
    }

    private void OpenTripReason()
    {
        _showWindow();
        _showTripReason();
    }

    private void ToggleCompactWindow()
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
