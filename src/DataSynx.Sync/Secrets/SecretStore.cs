using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;

namespace DataSynx.Sync.Secrets;

/// <summary>
/// Where the agent keeps device secrets (GUARDRAILS G1.6: on devices, secrets live only in the OS keychain or DPAPI):
/// the account master key, the device's private keys and the refresh token. One store per account (its scope).
/// </summary>
public interface ISecretStore
{
    /// <summary>Stores (or replaces) a secret.</summary>
    void Store(string name, SecretBytes secret);

    /// <summary>A stored secret, or null if there's none by that name.</summary>
    /// <exception cref="SecretStoreException">It's there but can't be read (damaged, or not this user's).</exception>
    SecretBytes? Read(string name);

    /// <summary>Removes a secret. Returns whether there was one.</summary>
    bool Remove(string name);
}

/// <summary>A secret store failed. Messages never contain secret values.</summary>
public sealed class SecretStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The secret store for the platform the agent runs on.</summary>
public static partial class SecretStores
{
    /// <summary>The Keychain service (macOS) and the folder name (Windows) secrets are kept under.</summary>
    public const string Service = "com.wckdrzr.datasynx";

    /// <summary>
    /// The store for <paramref name="scope"/> (normally the account ID) on this platform: the macOS Keychain, DPAPI files
    /// under <paramref name="appDataDirectory"/> on Windows, or the Secret Service keyring on Linux (D-53).
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Any other platform: the agent keeps secrets only where the OS protects them.</exception>
    /// <remarks>On Linux a missing Secret Service shows up on first use, as a <see cref="SecretStoreException"/>.</remarks>
    public static ISecretStore ForCurrentPlatform(string appDataDirectory, string scope)
    {
        CheckName(scope);
        if (OperatingSystem.IsMacOS())
        {
            return new KeychainSecretStore(Service, scope);
        }

        if (OperatingSystem.IsWindows())
        {
            return new DpapiSecretStore(Path.Combine(appDataDirectory, "secrets", scope), scope);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LibSecretSecretStore(scope);
        }

        throw new PlatformNotSupportedException("DataSynx keeps device secrets only in the macOS Keychain, Windows DPAPI or a Linux Secret Service keyring; this platform has none of them.");
    }

    /// <summary>Checks a secret's (or scope's) name: 1–64 of a–z, 0–9, '-' and '.', starting with a letter or digit.</summary>
    internal static void CheckName(string name)
    {
        if (name is null || !NamePattern().IsMatch(name))
        {
            throw new ArgumentException("Secret names are 1–64 characters of a–z, 0–9, '-' and '.', starting with a letter or digit.", nameof(name));
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}

/// <summary>Secrets in memory only, for tests (never used by the agent).</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _secrets = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>The names stored (for tests).</summary>
    public IReadOnlyCollection<string> Names
    {
        get
        {
            lock (_gate)
            {
                return [.. _secrets.Keys];
            }
        }
    }

    /// <inheritdoc />
    public void Store(string name, SecretBytes secret)
    {
        SecretStores.CheckName(name);
        ArgumentNullException.ThrowIfNull(secret);
        lock (_gate)
        {
            _secrets[name] = secret.Span.ToArray();
        }
    }

    /// <inheritdoc />
    public SecretBytes? Read(string name)
    {
        SecretStores.CheckName(name);
        lock (_gate)
        {
            return _secrets.TryGetValue(name, out var v) ? SecretBytes.CopyOf(v) : null;
        }
    }

    /// <inheritdoc />
    public bool Remove(string name)
    {
        SecretStores.CheckName(name);
        lock (_gate)
        {
            return _secrets.Remove(name);
        }
    }
}
