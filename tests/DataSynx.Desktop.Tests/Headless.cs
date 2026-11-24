using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace DataSynx.Desktop.Tests;

/// <summary>The app's styles and views, headless (no display), on one UI thread shared by the tests.</summary>
public static class Headless
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(Headless)));

    /// <summary>The app as the tests run it: the real <see cref="App"/> (its styles), with no window of its own.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });

    /// <summary>Runs <paramref name="test"/> on the UI thread.</summary>
    public static Task RunAsync(Func<Task> test) => Session.Value.Dispatch(async () =>
    {
        await test();
        return true;
    }, TestContext.Current.CancellationToken);

    /// <summary>Lets queued UI work run.</summary>
    public static void Pump() => Dispatcher.UIThread.RunJobs();

    /// <summary>Waits (on the UI thread) until <paramref name="condition"/> holds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 500, $"Timed out waiting for {what}.");
            await Task.Delay(10);
            Pump();
        }
    }
}
