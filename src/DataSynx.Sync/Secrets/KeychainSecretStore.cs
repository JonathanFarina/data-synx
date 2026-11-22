using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Sync.Secrets;

/// <summary>
/// macOS: each secret is a generic-password item in the user's Keychain (service <see cref="SecretStores.Service"/>,
/// account <c>&lt;scope&gt;/&lt;name&gt;</c>), readable after the first unlock since boot and never migrated to another
/// device (<c>kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly</c>), so the agent can sync after a reboot without a
/// password prompt but a backup restored elsewhere doesn't carry the secrets. Calls Security.framework directly.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class KeychainSecretStore : ISecretStore
{
    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private const int ErrSecDuplicateItem = -25299;
    private const uint Utf8 = 0x08000100;

    private static readonly Lazy<Constants> Names = new(Constants.Load);
    private readonly string _service;
    private readonly string _scope;

    /// <summary>Creates the store for <paramref name="scope"/> under <paramref name="service"/>.</summary>
    public KeychainSecretStore(string service, string scope)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        SecretStores.CheckName(scope);
        _service = service;
        _scope = scope;
    }

    /// <inheritdoc />
    public void Store(string name, SecretBytes secret)
    {
        SecretStores.CheckName(name);
        ArgumentNullException.ThrowIfNull(secret);
        var k = Names.Value;
        using var cf = new CfScope();
        var data = cf.Data(secret.Span);
        var add = cf.Dictionary(
            (k.Class, k.ClassGenericPassword), (k.Service, cf.String(_service)), (k.Account, cf.String(Account(name))),
            (k.ValueData, data), (k.Accessible, k.AccessibleAfterFirstUnlockThisDeviceOnly));
        var status = SecItemAdd(add, IntPtr.Zero);
        if (status == ErrSecDuplicateItem)
        {
            var query = cf.Dictionary((k.Class, k.ClassGenericPassword), (k.Service, cf.String(_service)), (k.Account, cf.String(Account(name))));
            var update = cf.Dictionary((k.ValueData, data), (k.Accessible, k.AccessibleAfterFirstUnlockThisDeviceOnly));
            status = SecItemUpdate(query, update);
        }

        Check(status, "store", name);
    }

    /// <inheritdoc />
    public SecretBytes? Read(string name)
    {
        SecretStores.CheckName(name);
        var k = Names.Value;
        using var cf = new CfScope();
        var query = cf.Dictionary(
            (k.Class, k.ClassGenericPassword), (k.Service, cf.String(_service)), (k.Account, cf.String(Account(name))),
            (k.ReturnData, k.True), (k.MatchLimit, k.MatchLimitOne));
        var status = SecItemCopyMatching(query, out var result);
        if (status == ErrSecItemNotFound)
        {
            return null;
        }

        Check(status, "read", name);
        try
        {
            var copy = new byte[(int)CFDataGetLength(result)];
            Marshal.Copy(CFDataGetBytePtr(result), copy, 0, copy.Length);
            try
            {
                return SecretBytes.CopyOf(copy);
            }
            finally
            {
                Array.Clear(copy);
            }
        }
        finally
        {
            CFRelease(result);
        }
    }

    /// <inheritdoc />
    public bool Remove(string name)
    {
        SecretStores.CheckName(name);
        var k = Names.Value;
        using var cf = new CfScope();
        var query = cf.Dictionary((k.Class, k.ClassGenericPassword), (k.Service, cf.String(_service)), (k.Account, cf.String(Account(name))));
        var status = SecItemDelete(query);
        if (status == ErrSecItemNotFound)
        {
            return false;
        }

        Check(status, "delete", name);
        return true;
    }

    private string Account(string name) => _scope + "/" + name;

    private static void Check(int status, string action, string name)
    {
        if (status != ErrSecSuccess)
        {
            throw new SecretStoreException($"The Keychain couldn't {action} the secret '{name}' (OSStatus {status}).");
        }
    }

    [LibraryImport(SecurityLib)]
    private static partial int SecItemAdd(IntPtr attributes, IntPtr result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemDelete(IntPtr query);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFStringCreateWithBytes(IntPtr allocator, IntPtr bytes, nint numBytes, uint encoding, byte isExternalRepresentation);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataCreate(IntPtr allocator, IntPtr bytes, nint length);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetLength(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataGetBytePtr(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr keys, IntPtr values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(IntPtr cf);

    /// <summary>The Security.framework and CoreFoundation constants used (exported globals).</summary>
    private sealed record Constants(
        IntPtr Class, IntPtr ClassGenericPassword, IntPtr Service, IntPtr Account, IntPtr ValueData, IntPtr ReturnData,
        IntPtr MatchLimit, IntPtr MatchLimitOne, IntPtr Accessible, IntPtr AccessibleAfterFirstUnlockThisDeviceOnly, IntPtr True,
        IntPtr KeyCallBacks, IntPtr ValueCallBacks)
    {
        public static Constants Load()
        {
            var security = NativeLibrary.Load(SecurityLib);
            var cf = NativeLibrary.Load(CoreFoundationLib);
            IntPtr Ref(IntPtr lib, string symbol) => Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, symbol));
            return new Constants(
                Ref(security, "kSecClass"), Ref(security, "kSecClassGenericPassword"), Ref(security, "kSecAttrService"), Ref(security, "kSecAttrAccount"),
                Ref(security, "kSecValueData"), Ref(security, "kSecReturnData"), Ref(security, "kSecMatchLimit"), Ref(security, "kSecMatchLimitOne"),
                Ref(security, "kSecAttrAccessible"), Ref(security, "kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"), Ref(cf, "kCFBooleanTrue"),
                NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"), NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks"));
        }
    }

    /// <summary>CoreFoundation objects created for one call, released together; secret buffers are zeroed.</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<IntPtr> _objects = [];
        private readonly List<(IntPtr Buffer, int Length)> _buffers = [];

        public IntPtr String(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var buffer = Buffer(bytes);
            return Track(CFStringCreateWithBytes(IntPtr.Zero, buffer, bytes.Length, Utf8, 0));
        }

        public IntPtr Data(ReadOnlySpan<byte> bytes)
        {
            var copy = bytes.ToArray();
            try
            {
                return Track(CFDataCreate(IntPtr.Zero, Buffer(copy), copy.Length));
            }
            finally
            {
                Array.Clear(copy);
            }
        }

        public IntPtr Dictionary(params (IntPtr Key, IntPtr Value)[] pairs)
        {
            var keys = Marshal.AllocHGlobal(IntPtr.Size * pairs.Length);
            var values = Marshal.AllocHGlobal(IntPtr.Size * pairs.Length);
            _buffers.Add((keys, IntPtr.Size * pairs.Length));
            _buffers.Add((values, IntPtr.Size * pairs.Length));
            for (var i = 0; i < pairs.Length; i++)
            {
                Marshal.WriteIntPtr(keys, i * IntPtr.Size, pairs[i].Key);
                Marshal.WriteIntPtr(values, i * IntPtr.Size, pairs[i].Value);
            }

            var k = Names.Value;
            return Track(CFDictionaryCreate(IntPtr.Zero, keys, values, pairs.Length, k.KeyCallBacks, k.ValueCallBacks));
        }

        public void Dispose()
        {
            foreach (var o in _objects)
            {
                CFRelease(o);
            }

            foreach (var (buffer, length) in _buffers)
            {
                Marshal.Copy(new byte[length], 0, buffer, length); // zero (secret bytes pass through here)
                Marshal.FreeHGlobal(buffer);
            }
        }

        private IntPtr Buffer(byte[] bytes)
        {
            var buffer = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            _buffers.Add((buffer, Math.Max(1, bytes.Length)));
            return buffer;
        }

        private IntPtr Track(IntPtr o)
        {
            if (o == IntPtr.Zero)
            {
                throw new SecretStoreException("CoreFoundation couldn't allocate an object.");
            }

            _objects.Add(o);
            return o;
        }
    }
}
