using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using DataSynx.Desktop.Agent;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;

namespace DataSynx.Desktop;

/// <summary>The DataSynx desktop application: a window and a menu-bar / tray icon onto the background agent (D-61), which does all the work.</summary>
public sealed class App : Application
{
    private readonly Dictionary<string, WindowIcon> _icons = [];

    /// <inheritdoc />
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>A bundled image as an icon.</summary>
    public static WindowIcon LoadIcon(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://DataSynx.Desktop/Assets/{name}"));
        return new WindowIcon(stream);
    }

    private WindowIcon TrayImage(string kind)
    {
        if (!_icons.TryGetValue(kind, out var icon))
        {
            icon = _icons[kind] = LoadIcon($"tray-{kind}@2x.png");
        }

        return icon;
    }

    /// <inheritdoc />
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var location = Environment.GetEnvironmentVariable("DATASYNX_DATA") is { Length: > 0 } data ? new AgentLocation(data) : AgentLocation.ForCurrentUser();
            var connection = new AgentConnection(location);
            var window = new MainWindow { Icon = LoadIcon("app.png") };
            var vm = new MainWindowViewModel(connection.Client, window, ct => AgentLauncher.EnsureRunningAsync(connection, ct));
            window.DataContext = vm;
            desktop.MainWindow = window;

            void Show()
            {
                window.Show();
                window.Activate();
            }

            var quitting = false;
            var tray = new TrayMenu(vm, Show, () =>
            {
                quitting = true;
                desktop.Shutdown();
            });
            var icon = new TrayIcon { Menu = tray.Menu, ToolTipText = tray.ToolTip, Icon = TrayImage(tray.IconKind) };
            tray.Changed += (_, _) =>
            {
                icon.ToolTipText = tray.ToolTip;
                icon.Icon = TrayImage(tray.IconKind);
            };
            icon.Clicked += (_, _) => Show();
            TrayIcon.SetIcons(this, [icon]);

            // On macOS the app lives in the menu bar: closing the window hides it. Elsewhere (no tray host is
            // guaranteed) closing the window quits the app; the agent keeps syncing either way.
            if (OperatingSystem.IsMacOS())
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                window.Closing += (_, e) =>
                {
                    if (!quitting)
                    {
                        e.Cancel = true;
                        window.Hide();
                    }
                };
            }

            desktop.Exit += (_, _) =>
            {
                tray.Dispose();
                vm.Dispose();
                connection.Dispose();
            };
            _ = vm.StartAsync();

            // datasynx: links (F-8.7): on the command line (Linux's handler passes the URL, F-8.15), or from the OS when
            // the app is running (macOS, F-8.8).
            foreach (var arg in desktop.Args ?? [])
            {
                if (AppLink.Parse(arg).Kind != AppLinkKind.None)
                {
                    Show();
                    _ = vm.OpenLinkAsync(arg);
                }
            }

            if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
            {
                activatable.Activated += (_, e) =>
                {
                    if (e is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } p)
                    {
                        Show();
                        _ = vm.OpenLinkAsync(p.Uri.ToString());
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
