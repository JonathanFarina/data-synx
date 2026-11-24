using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// macOS's view of the current network path (F-8.8): whether it's "expensive" (a cellular link or a personal hotspot)
/// or "constrained" (Low Data Mode), from Network.framework's path monitor. Either counts as metered.
/// </summary>
/// <remarks>
/// The monitor's update handler is an Objective-C block. It's built here as a global block literal (no captures, never
/// freed: one per process) whose invoke function is an unmanaged-callable static method, so no Swift or Objective-C
/// helper has to be shipped.
/// </remarks>
[SupportedOSPlatform("macos")]
internal static partial class MacNetworkPath
{
    private const string NetworkLib = "/System/Library/Frameworks/Network.framework/Network";
    private const string SystemLib = "/usr/lib/libSystem.B.dylib";
    private const int BlockIsGlobal = 1 << 28;

    private static readonly Lock Gate = new();
    private static readonly TaskCompletionSource FirstUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static nint _monitor;
    private static volatile int _state = -1; // -1 unknown, 0 not metered, 1 metered

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct BlockLiteral
    {
        public nint Isa;
        public int Flags;
        public int Reserved;
        public delegate* unmanaged<BlockLiteral*, nint, void> Invoke;
        public BlockDescriptor* Descriptor;
    }

    /// <summary>
    /// Whether the current path is metered: null until the monitor's first answer (waited for up to
    /// <paramref name="wait"/>), or if the monitor can't start.
    /// </summary>
    public static async Task<bool?> MeteredAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        if (!Start())
        {
            return null;
        }

        if (_state < 0)
        {
            try
            {
                await FirstUpdate.Task.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        return _state switch
        {
            0 => false,
            1 => true,
            _ => null,
        };
    }

    /// <summary>Starts the monitor once per process. False if Network.framework isn't usable.</summary>
    private static unsafe bool Start()
    {
        lock (Gate)
        {
            if (_monitor != 0)
            {
                return true;
            }

            try
            {
                var system = NativeLibrary.Load(SystemLib);
                var descriptor = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));
                descriptor->Size = (nuint)sizeof(BlockLiteral);
                var block = (BlockLiteral*)NativeMemory.AllocZeroed((nuint)sizeof(BlockLiteral));
                block->Isa = NativeLibrary.GetExport(system, "_NSConcreteGlobalBlock");
                block->Flags = BlockIsGlobal;
                block->Invoke = &OnPath;
                block->Descriptor = descriptor;

                var label = "com.datasynx.agent.network-path\0"u8;
                nint queue;
                fixed (byte* l = label)
                {
                    queue = dispatch_queue_create(l, 0);
                }

                var monitor = nw_path_monitor_create();
                if (monitor == 0 || queue == 0)
                {
                    return false;
                }

                nw_path_monitor_set_queue(monitor, queue);
                nw_path_monitor_set_update_handler(monitor, block);
                nw_path_monitor_start(monitor);
                _monitor = monitor;
                return true;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe void OnPath(BlockLiteral* block, nint path)
    {
        _state = OsPowerState.MacMetered(nw_path_is_expensive(path) != 0, nw_path_is_constrained(path) != 0) ? 1 : 0;
        FirstUpdate.TrySetResult();
    }

    [LibraryImport(NetworkLib)]
    private static partial nint nw_path_monitor_create();

    [LibraryImport(NetworkLib)]
    private static partial void nw_path_monitor_set_queue(nint monitor, nint queue);

    [LibraryImport(NetworkLib)]
    private static unsafe partial void nw_path_monitor_set_update_handler(nint monitor, BlockLiteral* handler);

    [LibraryImport(NetworkLib)]
    private static partial void nw_path_monitor_start(nint monitor);

    [LibraryImport(NetworkLib)]
    private static partial byte nw_path_is_expensive(nint path);

    [LibraryImport(NetworkLib)]
    private static partial byte nw_path_is_constrained(nint path);

    [LibraryImport(SystemLib)]
    private static unsafe partial nint dispatch_queue_create(byte* label, nint attributes);
}
