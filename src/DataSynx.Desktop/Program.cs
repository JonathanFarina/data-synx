using Avalonia;
using DataSynx.Desktop.Agent;

namespace DataSynx.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // The Windows installer's hooks (F-8.16): handled here first; on an uninstall the app removes its registrations
        // and exits. Elsewhere (and when not installed by it) this does nothing.
        if (OperatingSystem.IsWindows())
        {
            Velopack.VelopackApp.Build()
                .OnBeforeUninstallFastCallback(_ =>
                {
                    if (OperatingSystem.IsWindows())
                    {
                        WindowsInstall.RemoveRegistrations();
                    }

                    AgentLauncher.StopForUninstall(App.Location());
                })
                .Run();
        }

        // One app per user: a second start hands its link (or "show the window") to the running one and exits (F-8.15).
        var options = StartupOptions.Parse(args);
        var data = App.Location().DataDirectory;
        var socket = Path.Combine(data, AppInstance.SocketFileName);
        if (AppInstance.TryForward(socket, options.Links.Count > 0 ? options.Links[0] : options.Background ? string.Empty : AppInstance.Show))
        {
            return 0;
        }

        // A crash leaves a sanitized report for the agent to send, if the user opted in (F-8.14).
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                AppCrashes.Save(data, exception, DateTimeOffset.UtcNow);
            }
        };
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Avalonia app builder (also used by the designer).</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
