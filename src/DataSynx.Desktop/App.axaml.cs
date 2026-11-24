using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DataSynx.Desktop.Agent;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;

namespace DataSynx.Desktop;

/// <summary>The DataSynx desktop application: a window onto the background agent (D-61), which does all the work.</summary>
public sealed class App : Application
{

    /// <inheritdoc />
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <inheritdoc />
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var location = Environment.GetEnvironmentVariable("DATASYNX_DATA") is { Length: > 0 } data ? new AgentLocation(data) : AgentLocation.ForCurrentUser();
            var connection = new AgentConnection(location);
            var window = new MainWindow();
            var vm = new MainWindowViewModel(connection.Client, window, ct => AgentLauncher.EnsureRunningAsync(connection, ct));
            window.DataContext = vm;
            desktop.MainWindow = window;
            desktop.Exit += (_, _) =>
            {
                vm.Dispose();
                connection.Dispose();
            };
            _ = vm.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
