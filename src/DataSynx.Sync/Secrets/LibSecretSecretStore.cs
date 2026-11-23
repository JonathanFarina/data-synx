using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DataSynx.Core.Crypto;

namespace DataSynx.Sync.Secrets;

/// <summary>
/// Linux: each secret is an item in the user's Secret Service keyring (GNOME Keyring, KWallet, KeePassXC…) through
/// libsecret, under the schema <see cref="SecretStores.Service"/> with the attributes <c>scope</c> and <c>name</c>, in the
/// default collection (the login keyring, unlocked when the user signs in). Values are stored base64-encoded (the Secret
/// Service holds text); the encoded copy only ever lives in native memory that's cleared before it's freed. Without a
/// running Secret Service (a headless machine with no D-Bus session) every call fails with <see cref="SecretStoreException"/>:
/// the agent keeps secrets only where the OS protects them (G1.6, D-53).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe partial class LibSecretSecretStore : ISecretStore
{
    private const string ServiceLib = "libsecret-1.so.0";
    private const string GlibLib = "libglib-2.0.so.0";
    private static readonly Lazy<IntPtr> Schema = new(CreateSchema);
    private readonly string _scope;

    /// <summary>The store for <paramref name="scope"/>.</summary>
    public LibSecretSecretStore(string scope)
    {
        SecretStores.CheckName(scope);
        _scope = scope;
    }

    /// <inheritdoc />
    public void Store(string name, SecretBytes secret)
    {
        SecretStores.CheckName(name);
        ArgumentNullException.ThrowIfNull(secret);
        var encodedLength = Base64.GetMaxEncodedToUtf8Length(secret.Length);
        var buffer = (byte*)NativeMemory.AllocZeroed((nuint)encodedLength + 1);
        try
        {
            var span = new Span<byte>(buffer, encodedLength);
            if (Base64.EncodeToUtf8(secret.Span, span, out _, out var written) != System.Buffers.OperationStatus.Done)
            {
                throw new SecretStoreException("Couldn't encode the secret.");
            }

            buffer[written] = 0;
            using var attributes = new Attributes(_scope, name);
            using var label = new Utf8($"DataSynx {_scope} {name}");
            var ok = secret_password_storev_sync(Schema.Value, attributes.Table, IntPtr.Zero, label.Pointer, (IntPtr)buffer, IntPtr.Zero, out var error);
            Check(ok != 0, error, "store", name);
        }
        finally
        {
            NativeMemory.Clear(buffer, (nuint)encodedLength + 1);
            NativeMemory.Free(buffer);
        }
    }

    /// <inheritdoc />
    public SecretBytes? Read(string name)
    {
        SecretStores.CheckName(name);
        using var attributes = new Attributes(_scope, name);
        var value = secret_password_lookupv_sync(Schema.Value, attributes.Table, IntPtr.Zero, out var error);
        Check(error == IntPtr.Zero, error, "read", name);
        if (value == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var encoded = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)value);
            var max = Base64.GetMaxDecodedFromUtf8Length(encoded.Length);
            var decoded = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(max, 1));
            try
            {
                if (Base64.DecodeFromUtf8(encoded, new Span<byte>(decoded, max), out _, out var written) != System.Buffers.OperationStatus.Done)
                {
                    throw new SecretStoreException($"The stored secret \"{name}\" is damaged.");
                }

                return SecretBytes.CopyOf(new ReadOnlySpan<byte>(decoded, written));
            }
            finally
            {
                NativeMemory.Clear(decoded, (nuint)Math.Max(max, 1));
                NativeMemory.Free(decoded);
            }
        }
        finally
        {
            secret_password_free(value); // clears the memory, then frees it
        }
    }

    /// <inheritdoc />
    public bool Remove(string name)
    {
        SecretStores.CheckName(name);
        using var attributes = new Attributes(_scope, name);
        var removed = secret_password_clearv_sync(Schema.Value, attributes.Table, IntPtr.Zero, out var error);
        Check(error == IntPtr.Zero, error, "remove", name);
        return removed != 0;
    }

    private static void Check(bool ok, IntPtr error, string what, string name)
    {
        if (ok && error == IntPtr.Zero)
        {
            return;
        }

        var message = "unknown error";
        if (error != IntPtr.Zero)
        {
            // GError { GQuark domain; gint code; gchar *message; }
            message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? message;
            g_error_free(error);
        }

        throw new SecretStoreException($"Couldn't {what} \"{name}\" in the Secret Service keyring: {message}");
    }

    /// <summary>
    /// The schema, built in native memory (it lives for the process): <c>SecretSchema { const gchar *name; SecretSchemaFlags
    /// flags; SecretSchemaAttribute attributes[32]; gint reserved; gpointer reserved1..7; }</c> with two string attributes.
    /// </summary>
    private static IntPtr CreateSchema()
    {
        const int attributeSize = 16; // { const gchar *name; SecretSchemaAttributeType type; } + padding
        const int size = 8 + 8 + (32 * attributeSize) + 8 + (7 * 8);
        var schema = (byte*)NativeMemory.AllocZeroed(size);
        *(IntPtr*)schema = Marshal.StringToCoTaskMemUTF8(SecretStores.Service);
        *(int*)(schema + 8) = 0; // SECRET_SCHEMA_NONE: lookups must match the schema name too
        var attributes = schema + 16;
        *(IntPtr*)attributes = Marshal.StringToCoTaskMemUTF8("scope");
        *(int*)(attributes + 8) = 0; // SECRET_SCHEMA_ATTRIBUTE_STRING
        *(IntPtr*)(attributes + attributeSize) = Marshal.StringToCoTaskMemUTF8("name");
        *(int*)(attributes + attributeSize + 8) = 0;
        return (IntPtr)schema;
    }

    /// <summary>A GHashTable of the item's attributes, with the strings it points to.</summary>
    private sealed class Attributes : IDisposable
    {
        private readonly Utf8[] _strings;

        public Attributes(string scope, string name)
        {
            _strings = [new("scope"), new(scope), new("name"), new(name)];
            var glib = NativeLibrary.Load(GlibLib);
            Table = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
            g_hash_table_insert(Table, _strings[0].Pointer, _strings[1].Pointer);
            g_hash_table_insert(Table, _strings[2].Pointer, _strings[3].Pointer);
        }

        public IntPtr Table { get; }

        public void Dispose()
        {
            g_hash_table_unref(Table); // owns neither keys nor values
            foreach (var s in _strings)
            {
                s.Dispose();
            }
        }
    }

    /// <summary>A NUL-terminated UTF-8 copy of a (non-secret) string in native memory.</summary>
    private sealed class Utf8(string value) : IDisposable
    {
        public IntPtr Pointer { get; } = Marshal.StringToCoTaskMemUTF8(value);

        public void Dispose() => Marshal.FreeCoTaskMem(Pointer);
    }

    [LibraryImport(ServiceLib)]
    private static partial int secret_password_storev_sync(IntPtr schema, IntPtr attributes, IntPtr collection, IntPtr label, IntPtr password, IntPtr cancellable, out IntPtr error);

    [LibraryImport(ServiceLib)]
    private static partial IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [LibraryImport(ServiceLib)]
    private static partial int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [LibraryImport(ServiceLib)]
    private static partial void secret_password_free(IntPtr password);

    [LibraryImport(GlibLib)]
    private static partial IntPtr g_hash_table_new(IntPtr hashFunc, IntPtr keyEqualFunc);

    [LibraryImport(GlibLib)]
    private static partial void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

    [LibraryImport(GlibLib)]
    private static partial void g_hash_table_unref(IntPtr table);

    [LibraryImport(GlibLib)]
    private static partial void g_error_free(IntPtr error);
}
