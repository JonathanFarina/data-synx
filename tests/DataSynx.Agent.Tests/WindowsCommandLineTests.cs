using System.Runtime.InteropServices;
using DataSynx.Agent.Daemon;

namespace DataSynx.Agent.Tests;

/// <summary>
/// F-8.10: the command lines DataSynx writes for Windows (login items, the link handler) split back into exactly the
/// arguments they were made from. On Windows, Windows' own parser checks every case.
/// </summary>
public sealed partial class WindowsCommandLineTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "plain", "\"plain\"" },
        { @"C:\Program Files\DataSynx\DataSynx.exe", "\"C:\\Program Files\\DataSynx\\DataSynx.exe\"" },
        { @"C:\Users\Jo\Data Folder\", "\"C:\\Users\\Jo\\Data Folder\\\\\"" },       // a trailing backslash is doubled before the quote
        { "say \"hi\"", "\"say \\\"hi\\\"\"" },
        { @"a\""b", "\"a\\\\\\\"b\"" },                                               // backslash then quote: both escaped
        { @"\\server\share", "\"\\\\server\\share\"" },                               // backslashes elsewhere stay as they are
        { "", "\"\"" },
        { "100% %USERPROFILE%", "\"100% %USERPROFILE%\"" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_argument_is_quoted_so_windows_reads_it_back_unchanged(string argument, string quoted)
    {
        Assert.Equal(quoted, WindowsCommandLine.Quote(argument));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(["C:\\x.exe", argument], Split(WindowsCommandLine.Join(["C:\\x.exe", argument])));
        }
    }

    [Fact]
    public void A_whole_login_item_splits_back_into_its_arguments()
    {
        string[] command = [@"C:\Users\Jo Smith\AppData\Local\DataSynx\agent\datasynx-agent.exe", "serve", "--data", @"C:\Users\Jo Smith\AppData\Local\DataSynx\"];
        var line = WindowsCommandLine.Join(command);
        Assert.Equal("\"C:\\Users\\Jo Smith\\AppData\\Local\\DataSynx\\agent\\datasynx-agent.exe\" \"serve\" \"--data\" \"C:\\Users\\Jo Smith\\AppData\\Local\\DataSynx\\\\\"", line);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(command, Split(line));
        }

        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Quote("two\nlines"));
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.Quote("nul\0"));
    }

    private static string[] Split(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        Assert.NotEqual(IntPtr.Zero, argv);
        try
        {
            return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!)];
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [LibraryImport("shell32.dll", EntryPoint = "CommandLineToArgvW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CommandLineToArgvW(string commandLine, out int count);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
