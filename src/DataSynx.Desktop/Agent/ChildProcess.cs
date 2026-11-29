using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DataSynx.Desktop.Agent;

/// <summary>
/// Starting another program from the app without handing it the app's open files (F-8.17). On Linux a child inherits
/// every descriptor not marked close-on-exec, and the app has some that aren't: the AppImage runtime's keep-alive pipe
/// (held, it keeps the app's mount alive after the app quits, for as long as the agent runs), and pipes and files that
/// native libraries open. So before each start every descriptor above stderr is marked close-on-exec; that changes
/// nothing for the app itself.
/// </summary>
public static partial class ChildProcess
{
    private const int GetFlags = 1; // F_GETFD
    private const int SetFlags = 2; // F_SETFD
    private const int CloseOnExecFlag = 1; // FD_CLOEXEC

    /// <summary><see cref="Process.Start(ProcessStartInfo)"/>, after <see cref="CloseOnExec"/> on Linux.</summary>
    public static Process? Start(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (OperatingSystem.IsLinux())
        {
            CloseOnExec();
        }

        return Process.Start(start);
    }

    /// <summary>Marks this process's descriptors above stderr close-on-exec (Linux); returns how many weren't already.</summary>
    public static int CloseOnExec()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Linux only.");
        }

        var marked = 0;
        foreach (var entry in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            if (!int.TryParse(Path.GetFileName(entry), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var fd) || fd <= 2)
            {
                continue;
            }

            var flags = Fcntl(fd, GetFlags, 0);
            if (flags >= 0 && (flags & CloseOnExecFlag) == 0 && Fcntl(fd, SetFlags, flags | CloseOnExecFlag) == 0)
            {
                marked++;
            }
        }

        return marked;
    }

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Fcntl(int fd, int command, int argument);
}
