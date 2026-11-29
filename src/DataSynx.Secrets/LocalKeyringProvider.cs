using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;

namespace DataSynx.Secrets;

/// <summary>
/// The portable master-key provider: a keyring of 256-bit AES keys, from a file (on disk, or a mounted
/// Kubernetes secret) or inline from configuration / environment. Format:
/// <c>{ "active": "2026-11", "keys": { "2026-11": "&lt;base64 32 bytes&gt;", "2025-05": "…" } }</c>.
/// Rotation: add a key, make it active, re-wrap (<see cref="ServerSecretProtector.RewrapAsync"/>), and only
/// then remove the old one.
/// </summary>
public sealed partial class LocalKeyringProvider : IServerKeyProvider, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Dictionary<string, SecretBytes> _keys;

    private LocalKeyringProvider(string active, Dictionary<string, SecretBytes> keys)
    {
        ActiveKeyId = active;
        _keys = keys;
    }

    /// <inheritdoc />
    public string Name => "local";

    /// <inheritdoc />
    public string ActiveKeyId { get; }

    /// <inheritdoc />
    public bool Owns(string keyId) => _keys.ContainsKey(keyId);

    /// <summary>IDs of all keys in the ring.</summary>
    public IReadOnlyCollection<string> KeyIds => _keys.Keys;

    /// <summary>Parses a keyring.</summary>
    /// <exception cref="ArgumentException">Malformed keyring (the message never contains key material).</exception>
    public static LocalKeyringProvider FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        KeyringDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<KeyringDocument>(json, JsonOptions);
        }
        catch (JsonException)
        {
            // Deliberately not chained: the inner message could quote the document, which holds key material.
            throw new ArgumentException("Master keyring is not valid JSON.");
        }

        if (doc?.Active is not { } active || doc.Keys is not { Count: > 0 } entries)
        {
            throw new ArgumentException("Master keyring needs \"active\" and at least one entry in \"keys\".");
        }

        var keys = new Dictionary<string, SecretBytes>(StringComparer.Ordinal);
        try
        {
            foreach (var (id, value) in entries)
            {
                if (!KeyIdPattern().IsMatch(id))
                {
                    throw new ArgumentException("Master key IDs are 1–64 characters of a–z, 0–9, '.', '_' and '-'.");
                }

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(value ?? string.Empty);
                }
                catch (FormatException)
                {
                    throw new ArgumentException($"Master key '{id}' is not base64.");
                }

                try
                {
                    if (bytes.Length != 32)
                    {
                        throw new ArgumentException($"Master key '{id}' must be 32 bytes (256 bits), not {bytes.Length}.");
                    }

                    keys.Add(id, SecretBytes.CopyOf(bytes));
                }
                finally
                {
                    Array.Clear(bytes);
                }
            }

            if (!keys.ContainsKey(active))
            {
                throw new ArgumentException($"Active master key '{active}' is not in the keyring.");
            }

            if (keys.Values.Select(k => Convert.ToBase64String(k.Span)).Distinct(StringComparer.Ordinal).Count() != keys.Count)
            {
                throw new ArgumentException("Two master keys in the keyring are identical.");
            }

            return new LocalKeyringProvider(active, keys);
        }
        catch
        {
            foreach (var k in keys.Values)
            {
                k.Dispose();
            }

            throw;
        }
    }

    /// <summary>Loads a keyring file (e.g. a mounted Kubernetes secret).</summary>
    public static LocalKeyringProvider FromFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"Can't read the master keyring file '{path}': {e.GetType().Name}.", e);
        }

        return FromJson(json);
    }

    /// <summary>A new keyring with one random key (for <c>scripts/new-master-keyring</c> and tests).</summary>
    public static string NewKeyringJson(string keyId)
    {
        using var key = SecretBytes.Random(32);
        return JsonSerializer.Serialize(new KeyringDocument { Active = keyId, Keys = new() { [keyId] = Convert.ToBase64String(key.Span) } });
    }

    /// <inheritdoc />
    public ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataKey);
        var output = new byte[dataKey.Length + Aes256Gcm.Overhead];
        Aes256Gcm.Seal(_keys[ActiveKeyId], dataKey.Span, Aad(ActiveKeyId, context), output);
        return ValueTask.FromResult(new WrappedDataKey(ActiveKeyId, output));
    }

    /// <inheritdoc />
    public ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        if (!_keys.TryGetValue(wrapped.KeyId, out var master))
        {
            throw new ServerSecretException($"Master key '{wrapped.KeyId}' is not in the keyring. Was it removed before every secret was re-wrapped?");
        }

        if (!Aes256Gcm.TryOpenSecret(master, wrapped.Ciphertext, Aad(wrapped.KeyId, context), out var dataKey))
        {
            throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).");
        }

        return ValueTask.FromResult(dataKey);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var k in _keys.Values)
        {
            k.Dispose();
        }
    }

    /// <summary>Never reveals key material.</summary>
    public override string ToString() => $"LocalKeyringProvider(active={ActiveKeyId}, keys={_keys.Count})";

    private static byte[] Aad(string keyId, string context) =>
        [.. "dsx/server-kek/local/v1\0"u8, .. Encoding.ASCII.GetBytes(keyId), 0, .. Encoding.UTF8.GetBytes(context)];

    [GeneratedRegex("^[a-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();

    private sealed class KeyringDocument
    {
        public string? Active { get; set; }

        public Dictionary<string, string?>? Keys { get; set; }
    }
}
