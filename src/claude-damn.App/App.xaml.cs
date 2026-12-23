using System.Windows;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.App.Shell;
using ClaudeDamn.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace ClaudeDamn.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\claude-damn.SingleInstance";
    private const string ActivateEventName = @"Local\claude-damn.ActivateWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateListenerCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is [GatewaySetup.Configure, ..])
        {
            Shutdown(GatewaySetup.ConfigureElevated(e.Args));
            return;
        }
        _instanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ActivateEventName);
                signal.Set();
            }
            catch
            {
            }

            Shutdown(0);
            return;
        }

        // Claude and T3 Code inherit the priority when they are started from here.
        ProcessPriority.UseNormal();
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateListenerCts = new CancellationTokenSource();
        StartActivateListener(_activateListenerCts.Token);

        base.OnStartup(e);

        Window window;
        if (UseLegacyUi(e.Args))
        {
            // The legacy window keeps its own implicit controls and light appearance.
            AddShellTheme(Resources).SetDark(false);
            window = new MainWindow();
        }
        else
        {
            UseNewUiResources(Resources);
            window = new ShellWindow();
        }

        MainWindow = window;
        window.Show();
    }

    /// <summary>
    /// The new UI is the default. <c>--legacy-ui</c> opens the old window for one more release, as a fallback;
    /// <c>--new-ui</c> is still accepted from shortcuts made while the new UI was opt-in.
    /// </summary>
    internal static bool UseLegacyUi(IEnumerable<string> args) =>
        args.Any(arg => string.Equals(arg, "--legacy-ui", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The legacy look sets implicit TextBox, ScrollBar and ListView styles on the application.
    /// They would override WPF-UI's, so the new UI drops them and loads WPF-UI and the shared shell palette.
    /// </summary>
    internal static void UseNewUiResources(ResourceDictionary resources, bool? dark = null)
    {
        foreach (var type in new[] { typeof(System.Windows.Controls.TextBox), typeof(System.Windows.Controls.Primitives.ScrollBar), typeof(System.Windows.Controls.ListView), typeof(System.Windows.Controls.ListViewItem) })
        {
            resources.Remove(type);
        }

        var useDark = dark ?? ShellPalette.ReadDark();
        resources.MergedDictionaries.Add(new ThemesDictionary { Theme = useDark ? ApplicationTheme.Dark : ApplicationTheme.Light });
        resources.MergedDictionaries.Add(new ControlsDictionary());
        AddShellTheme(resources).Apply(useDark);
    }

    internal static ShellPalette AddShellTheme(ResourceDictionary resources)
    {
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/claude-damn.App;component/Shell/ShellTheme.xaml", UriKind.Absolute) });
        return (ShellPalette)resources["ShellPalette"];
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateListenerCts?.Cancel(); } catch { }
        try { _activateEvent?.Set(); } catch { }
        _activateEvent?.Dispose();
        _activateListenerCts?.Dispose();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private void StartActivateListener(CancellationToken token)
    {
        var waitHandle = _activateEvent;
        if (waitHandle is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!waitHandle.WaitOne())
                    {
                        break;
                    }

                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindow is IMainWindowHost main)
                        {
                            main.BringToFrontFromExternalSignal();
                        }
                    });
                }
                catch
                {
                    break;
                }
            }
        }, token);
    }
}
