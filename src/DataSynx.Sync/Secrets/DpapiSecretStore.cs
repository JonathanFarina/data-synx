using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Sync.Secrets;

/// <summary>
/// Windows: each secret is a small file of DPAPI-protected bytes (current user scope) under the user's local app data.
/// Only the same Windows user on the same machine can open it. Each blob is bound to its scope and name, so files
/// swapped or copied between names (or accounts) don't open. Writes replace the file atomically.
/// <code>file = "DSXS" ‖ version(1) = 1 ‖ DPAPI(secret, purpose = "dsx/device-secret/v1\0" ‖ scope ‖ "\0" ‖ name)</code>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Magic = "DSXS"u8.ToArray();
    private readonly string _directory;
    private readonly string _scope;

    /// <summary>Creates the store over <paramref name="directory"/> (created if needed).</summary>
    public DpapiSecretStore(string directory, string scope)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        SecretStores.CheckName(scope);
        _directory = directory;
        _scope = scope;
        Directory.CreateDirectory(directory);
    }

    /// <inheritdoc />
    public void Store(string name, SecretBytes secret)
    {
        SecretStores.CheckName(name);
        ArgumentNullException.ThrowIfNull(secret);
        var blob = WindowsDataProtection.Protect(secret, Purpose(name));
        var path = PathOf(name);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Magic);
            file.WriteByte(1);
            file.Write(blob);
            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <inheritdoc />
    public SecretBytes? Read(string name)
    {
        SecretStores.CheckName(name);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(PathOf(name));
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        if (bytes.Length < 6 || !bytes.AsSpan(0, 4).SequenceEqual(Magic) || bytes[4] != 1)
        {
            throw new SecretStoreException($"The stored secret '{name}' is damaged.");
        }

        try
        {
            return WindowsDataProtection.Unprotect(bytes.AsSpan(5), Purpose(name));
        }
        catch (CryptographicException e)
        {
            throw new SecretStoreException($"The stored secret '{name}' can't be opened by this Windows user (damaged, or copied from elsewhere).", e);
        }
    }

    /// <inheritdoc />
    public bool Remove(string name)
    {
        SecretStores.CheckName(name);
        var path = PathOf(name);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private string PathOf(string name) => Path.Combine(_directory, name + ".dsxs");

    private byte[] Purpose(string name) => Encoding.UTF8.GetBytes("dsx/device-secret/v1\0" + _scope + "\0" + name);
}
