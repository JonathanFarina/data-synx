using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DataSynx.Sync.Local;

/// <summary>
/// A file's identity on its volume, which survives renames and moves within the volume: the device and inode on macOS
/// (APFS) and Linux, the volume serial number and 128-bit file ID on Windows (NTFS, ReFS). Matching on it is how the
/// agent recognises a move as a move, never a delete plus an upload (sync-and-transfer.md §1.5). It doesn't follow
/// symbolic links: a link's own identity is returned.
/// </summary>
public static partial class FileIdentity
{
    /// <summary>The identity of the file or folder at <paramref name="path"/>, or null if nothing is there.</summary>
    /// <exception cref="IOException">It's there but can't be inspected.</exception>
    public static byte[]? Of(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows())
        {
            return Windows(path);
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            return Unix(path);
        }

        throw new PlatformNotSupportedException("File identities are read on Windows, macOS and Linux only.");
    }

    // ---- macOS and Linux: lstat ----

    private const int Enoent = 2;
    private const int Enotdir = 20;

    private static byte[]? Unix(string path)
    {
        // struct stat starts with the device and inode on both: Linux has dev_t (8 bytes) then ino_t (8) at offset 8;
        // macOS (64-bit inodes) has dev_t (4), mode_t (2), nlink_t (2), then ino_t (8) at offset 8.
        var buffer = new byte[512];
        var nativePath = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        var result = OperatingSystem.IsMacOS()
            ? (RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacLstatInode64(nativePath, buffer) : MacLstat(nativePath, buffer))
            : LinuxLstat(nativePath, buffer);
        if (result != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is Enoent or Enotdir)
            {
                return null;
            }

            throw new IOException($"Couldn't read the file identity of '{path}' (errno {errno}).", new Win32Exception(errno));
        }

        var id = new byte[16];
        var device = OperatingSystem.IsMacOS() ? BinaryPrimitives.ReadUInt32LittleEndian(buffer) : BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        BinaryPrimitives.WriteUInt64BigEndian(id, device);
        BinaryPrimitives.WriteUInt64BigEndian(id.AsSpan(8), BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8)));
        return id;
    }

    [LibraryImport("libc.so.6", EntryPoint = "lstat", SetLastError = true)]
    private static partial int LinuxLstat([In] byte[] path, [Out] byte[] buffer);

    // Apple silicon: lstat is already the 64-bit-inode variant.
    [LibraryImport("/usr/lib/libSystem.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static partial int MacLstat([In] byte[] path, [Out] byte[] buffer);

    // Intel Macs: the 64-bit-inode variant has its own symbol.
    [LibraryImport("/usr/lib/libSystem.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static partial int MacLstatInode64([In] byte[] path, [Out] byte[] buffer);

    // ---- Windows: FILE_ID_INFO ----

    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;   // needed to open folders
    private const uint FlagOpenReparsePoint = 0x00200000;  // the link itself, not its target
    private const int FileIdInfoClass = 18;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorDirectory = 267; // a file where a folder was expected

    private static byte[]? Windows(string path)
    {
        using var handle = CreateFileW(Win32Path(path), FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ErrorFileNotFound or ErrorPathNotFound or ErrorDirectory)
            {
                return null;
            }

            throw new IOException($"Couldn't open '{path}' to read its file identity (error {error}).", new Win32Exception(error));
        }

        // FILE_ID_INFO: ULONGLONG VolumeSerialNumber; FILE_ID_128 FileId (16 bytes).
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, info, (uint)info.Length))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"Couldn't read the file identity of '{path}' (error {error}).", new Win32Exception(error));
        }

        return info;
    }

    /// <summary>
    /// The path as Win32 takes it: past 260 characters, only with the <c>\\?\</c> prefix (.NET's own file APIs add it
    /// themselves; a direct call has to).
    /// </summary>
    internal static string Win32Path(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 260 || full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return full;
        }

        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, [Out] byte[] fileInformation, uint bufferSize);
}
