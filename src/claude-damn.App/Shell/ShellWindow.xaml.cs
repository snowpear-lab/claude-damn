using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell.Pages;
using ClaudeDamn.Core;
using Wpf.Ui.Controls;
using WpfBrush = System.Windows.Media.Brush;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMessageBoxButton = System.Windows.MessageBoxButton;
using WpfMessageBoxResult = System.Windows.MessageBoxResult;

namespace ClaudeDamn.App.Shell;

/// <summary>New main window (WPF-UI). Renders <see cref="AppState"/>; protection runs in <see cref="ProtectionCoordinator"/>.</summary>
public partial class ShellWindow : FluentWindow, IUserPrompt, IMainWindowHost
{
    private readonly ProtectionCoordinator _coordinator;
    private readonly TrayHost _tray;
    private readonly ShellViewModel _viewModel;
    private readonly StatusViewModel _statusViewModel;
    private readonly ChecksViewModel _checksViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly ToolsViewModel _toolsViewModel;
    private readonly AccountsViewModel _accountsViewModel;
    private readonly ShellPageProvider _pages;

    public ShellWindow()
        : this(null)
    {
    }

    /// <param name="services">Fake system services for previews and tests; null for the real helper and checks.</param>
    internal ShellWindow(CoordinatorServices? services)
    {
        InitializeComponent();
        if (System.IO.File.Exists(TrayHost.IconPath))
        {
            var icon = new BitmapImage();
            icon.BeginInit();
            icon.UriSource = new Uri(TrayHost.IconPath, UriKind.Absolute);
            icon.CacheOption = BitmapCacheOption.OnLoad;
            icon.EndInit();
            BrandIcon.Source = icon;
        }
        _saveAppearance = services is null;
        RefreshAppearanceButton();
        NavStatus.IsChecked = true;

        _coordinator = services is null
            ? new ProtectionCoordinator(WebRtcWebView, this, Dispatcher)
            : new ProtectionCoordinator(this, Dispatcher, services);
        _tray = new TrayHost(_coordinator, ShowFromTray, ShowTripReason);
        _coordinator.Notifier = _tray;
        _viewModel = new ShellViewModel(_coordinator);
        _statusViewModel = new StatusViewModel(_coordinator, OpenCheck);
        _checksViewModel = new ChecksViewModel(_coordinator);
        _settingsViewModel = new SettingsViewModel(_coordinator, (title, message) => Confirm(title, message, warning: false));
        _accountsViewModel = new AccountsViewModel(_coordinator, (title, message) => Confirm(title, message), PickSnapshotExport, PickSnapshotImport);
        _toolsViewModel = new ToolsViewModel(_coordinator, (title, message) => Confirm(title, message), PickProxyConfig, PickExportFile);
        DataContext = _viewModel;

        _pages = new ShellPageProvider(new Dictionary<string, Func<object>>
        {
            ["Status"] = () => new StatusPage(_statusViewModel, _settingsViewModel),
            ["Checks"] = () => new ChecksPage(_checksViewModel),
            ["Accounts"] = () => new AccountsPage(_accountsViewModel),
            ["Tools"] = () => new ToolsPage(_toolsViewModel),
            ["Settings"] = () => new SettingsPage(_settingsViewModel)
        });
        ShowPage("Status");
        _viewModel.Activity.CollectionChanged += Activity_CollectionChanged;
        _coordinator.State.PropertyChanged += State_PropertyChanged;
        _coordinator.ExitApproved += () =>
        {
            _tray.HideIcon();
            Close();
        };

        Closing += (_, args) =>
        {
            if (!_coordinator.ExitAllowed)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _coordinator.State.PropertyChanged -= State_PropertyChanged;
            _statusViewModel.Dispose();
            _checksViewModel.Dispose();
            _settingsViewModel.Dispose();
            _toolsViewModel.Dispose();
            _accountsViewModel.Dispose();
            _viewModel.Dispose();
            _coordinator.Dispose();
            _tray.Dispose();
        };
        Loaded += async (_, _) =>
        {
            UpdateCompactWindow();
            await _coordinator.StartAsync();
            _tray.RestoreCompactWindow();
            _coordinator.StartBackgroundUpdateCheck();
        };
    }

    private readonly bool _saveAppearance;
    private ShellPalette Palette => (ShellPalette)FindResource("ShellPalette");

    private void ToggleAppearance(object sender, RoutedEventArgs e)
    {
        Palette.Apply(!Palette.Dark, _saveAppearance);
        RefreshAppearanceButton();
    }

    private void RefreshAppearanceButton()
    {
        AppearanceIcon.Symbol = Palette.Dark ? SymbolRegular.WeatherSunny24 : SymbolRegular.WeatherMoon24;
        var label = Palette.Dark ? "切换到浅色主题" : "切换到深色主题";
        AppearanceButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(AppearanceButton, label);
    }

    public void BringToFrontFromExternalSignal()
    {
        ShowFromTray();
        Topmost = true;
        Topmost = false;
    }

    // ---------------------------------------------------------------- IUserPrompt

    public void ShowMainWindow() => ShowFromTray();

    public void Alert(string title, string message, bool warning = true)
    {
        if (IsVisible)
            WpfMessageBox.Show(this, message, title, WpfMessageBoxButton.OK, warning ? MessageBoxImage.Warning : MessageBoxImage.Information);
        else
            WpfMessageBox.Show(message, title, WpfMessageBoxButton.OK, warning ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    public bool Confirm(string title, string message, bool warning = true)
    {
        var icon = warning ? MessageBoxImage.Warning : MessageBoxImage.Question;
        var result = IsVisible
            ? WpfMessageBox.Show(this, message, title, WpfMessageBoxButton.YesNo, icon, WpfMessageBoxResult.No)
            : WpfMessageBox.Show(message, title, WpfMessageBoxButton.YesNo, icon, WpfMessageBoxResult.No);
        return result == WpfMessageBoxResult.Yes;
    }

    // ---------------------------------------------------------------- window

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ShowTripReason() => Navigate("Status");

    /// <summary>Shows a page: Status, Checks, Accounts, Tools or Settings.</summary>
    internal void Navigate(string key)
    {
        var button = key switch
        {
            "Checks" => NavChecks,
            "Accounts" => NavAccounts,
            "Tools" => NavTools,
            "Settings" => NavSettings,
            _ => NavStatus
        };
        if (button.IsChecked == true) ShowPage(key);
        else button.IsChecked = true;
    }

    private void OpenCheck(string id)
    {
        Navigate("Checks");
        _checksViewModel.Select(id);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string key }) ShowPage(key);
    }

    private void ShowPage(string key)
    {
        // Nav_Checked fires from InitializeComponent before the pages exist.
        if (_pages is null) return;
        // Like the legacy tabs: pick up a config edited outside the app (CLI, another install) when moving between pages.
        if (!_coordinator.State.IsBusy) _coordinator.SyncExternalConfigIfChanged();
        PageHost.Content = _pages.Get(key);
    }

    internal ProtectionCoordinator Coordinator => _coordinator;

    internal SettingsViewModel Settings => _settingsViewModel;

    internal ToolsViewModel Tools => _toolsViewModel;

    internal AccountsViewModel Accounts => _accountsViewModel;

    private string? PickSnapshotExport(string slot)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"导出账号 {slot} 加密快照",
            Filter = "Claude 加密快照 (*.csnap)|*.csnap",
            FileName = $"claude-slot-{slot}-{DateTime.Now:yyyyMMdd}.csnap"
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PickSnapshotImport(string slot)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"导入加密快照到空槽位 {slot}",
            Filter = "Claude 加密快照 (*.csnap)|*.csnap"
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PickProxyConfig()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择独立代理诊断私有配置文件",
            Filter = "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PickExportFile()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出脱敏诊断包",
            Filter = "ZIP 诊断包 (*.zip)|*.zip",
            FileName = $"claude-damn-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    internal ChecksViewModel Checks => _checksViewModel;

    internal void SetActivityOpen(bool open) => _viewModel.IsActivityOpen = open;

    private void Activity_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Let WPF finish applying collection changes before asking the virtualized list to scroll.
        if (e.Action != NotifyCollectionChangedAction.Add || !ActivityList.IsVisible) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (ActivityList.IsVisible && ActivityList.Items.Count > 0)
                ActivityList.ScrollIntoView(ActivityList.Items[^1]);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.Badge):
            case nameof(AppState.Trip):
            case nameof(AppState.StatusLine):
            case nameof(AppState.RenderRevision):
                UpdateCompactWindow();
                break;
        }
    }

    private void UpdateCompactWindow()
    {
        var state = _coordinator.State;
        var network = state.Presented?.Network;
        var tone = _viewModel.PillTone;
        var brush = (WpfBrush)FindResource(tone switch
        {
            Tone.Ok => "ShellOkBrush",
            Tone.Warn => "ShellWarnBrush",
            Tone.Error => "ShellErrorBrush",
            _ => "ShellNeutralBrush"
        });
        var exitIp = network is null ? "等待检查" : string.IsNullOrWhiteSpace(network.ExitIp) ? "未取得" : $"{network.ExitIp} · {network.ExitCountry}";
        var adapter = network is null || string.IsNullOrWhiteSpace(network.AdapterName) ? "未识别" : network.AdapterName;
        var wfp = (network?.WfpPolicyState?.Trim().ToLowerInvariant()) switch
        {
            "active" when state.Config.IndependentGatewayEnabled => "WFP：Claude 独立网关",
            "active" => state.Config.WfpAllowLoopback ? "WFP：TUN+回环" : "WFP：TUN-only",
            "stale" => "WFP：已过期",
            "unknown" or "unavailable" => "WFP：未验证",
            _ => state.Config.WfpStrictEnabled ? "WFP：待启用" : "WFP：未启用"
        };
        var summary = state.Trip?.Summary ?? state.StatusLine;
        _tray.UpdateCompact(window => window.UpdateStatus(_viewModel.PillText, brush, exitIp, adapter, summary, wfp, CurrentSlotText()));
    }

    private string CurrentSlotText()
    {
        try
        {
            var current = _coordinator.Accounts.ListSlots().FirstOrDefault(slot => slot.IsCurrent)?.Slot;
            return string.IsNullOrEmpty(current) ? "槽位：未绑定" : $"槽位：{current}";
        }
        catch (Exception)
        {
            return "槽位：未知";
        }
    }
}
