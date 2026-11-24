using System.Net.Sockets;
using DataSynx.Desktop.Agent;
using DataSynx.Desktop.ViewModels;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.Tests;

/// <summary>Starting the app (F-8.15): options, one app per user, and the desktop entry.</summary>
public sealed class DesktopIntegrationTests : IDisposable
{
    // Short: a Unix socket's path has a length limit (104 bytes on macOS).
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-" + Guid.NewGuid().ToString("N")[..6]);

    private string Socket => Path.Combine(_dir, AppInstance.SocketFileName);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void The_command_line_says_whether_to_show_the_window_and_which_links_to_open()
    {
        Assert.Equal((false, 0), (StartupOptions.Parse(null).Background, StartupOptions.Parse(null).Links.Count));
        var login = StartupOptions.Parse(["--background"]);
        Assert.True(login.Background);
        var handler = StartupOptions.Parse(["datasynx://shares", "--unknown", "https://x.example/l/0195f0a2-0000-7000-8000-000000000001#AAAA", "plain words"]);
        Assert.False(handler.Background);
        Assert.Equal(["datasynx://shares", "https://x.example/l/0195f0a2-0000-7000-8000-000000000001#AAAA"], handler.Links);
    }

    [Fact]
    public async Task A_second_start_hands_its_link_to_the_running_app()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The Windows client is deferred (D-53, D-61).");
        Assert.False(AppInstance.TryForward(Socket, "datasynx://shares")); // nothing running yet
        var received = new List<string>();
        var arrived = new SemaphoreSlim(0);
        using (var running = AppInstance.Listen(Socket, m =>
        {
            lock (received)
            {
                received.Add(m);
            }

            arrived.Release();
        }))
        {
            Assert.NotNull(running);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir)); // this user's alone
            }

            Assert.Null(AppInstance.Listen(Socket, _ => { })); // one app per user
            Assert.True(AppInstance.TryForward(Socket, "datasynx://share?path=Projects"));
            Assert.True(AppInstance.TryForward(Socket, AppInstance.Show));
            Assert.True(AppInstance.TryForward(Socket, "two\nlines")); // made one line
            for (var i = 0; i < 3; i++)
            {
                Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }

            // A message cut short (no line end) and one too long are ignored; the app keeps listening.
            using (var raw = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                raw.Connect(new UnixDomainSocketEndPoint(Socket));
                raw.Send("datasynx://shar"u8.ToArray());
            }

            Assert.True(AppInstance.TryForward(Socket, new string('x', 5000)));
            Assert.True(AppInstance.TryForward(Socket, "datasynx://shares"));
            Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            lock (received)
            {
                Assert.Equal(["datasynx://share?path=Projects", AppInstance.Show, "twolines", "datasynx://shares"], received);
            }
        }

        Assert.False(File.Exists(Socket)); // removed on exit
        Assert.False(AppInstance.TryForward(Socket, "datasynx://shares"));
    }

    [Fact]
    public void A_socket_left_by_an_app_that_crashed_is_taken_over()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The Windows client is deferred (D-53, D-61).");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Socket, string.Empty); // what's left when an app is killed: a path nothing answers at
        Assert.True(File.Exists(Socket));
        using var running = AppInstance.Listen(Socket, _ => { });
        Assert.NotNull(running);
        Assert.True(AppInstance.TryForward(Socket, AppInstance.Show));
    }

    [Fact]
    public Task The_app_registers_with_the_desktop_once_connected_and_carries_on_if_it_cant() => Headless.RunAsync(async () =>
    {
        foreach (var refused in (bool[])[false, true])
        {
            var agent = new FakeAgent { RegisterRefused = refused };
            var vm = new MainWindowViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(agent)), new NoPicker(), _ => Task.FromResult(true))
            {
                AppPath = "/opt/datasynx/DataSynx.Desktop",
                IconPath = "/opt/datasynx/datasynx.png",
                RegisterWithDesktop = true,
            };
            await vm.StartAsync();
            Assert.Contains("RegisterApp /opt/datasynx/DataSynx.Desktop icon=/opt/datasynx/datasynx.png", agent.Calls);
            Assert.IsType<OnboardingViewModel>(vm.Page);
            vm.Dispose();
        }

        var quiet = new FakeAgent();
        using var mac = new MainWindowViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(quiet)), new NoPicker(), _ => Task.FromResult(true)) { RegisterWithDesktop = false };
        await mac.StartAsync();
        Assert.DoesNotContain(quiet.Calls, c => c.StartsWith("RegisterApp", StringComparison.Ordinal));
    });

    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);
    }
}
