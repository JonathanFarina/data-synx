using Avalonia;
using DataSynx.Desktop.Agent;

namespace DataSynx.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // One app per user: a second start hands its link (or "show the window") to the running one and exits (F-8.15).
        var options = StartupOptions.Parse(args);
        var socket = Path.Combine(App.Location().DataDirectory, AppInstance.SocketFileName);
        if (!OperatingSystem.IsWindows() && AppInstance.TryForward(socket, options.Links.Count > 0 ? options.Links[0] : options.Background ? string.Empty : AppInstance.Show))
        {
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Avalonia app builder (also used by the designer).</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
