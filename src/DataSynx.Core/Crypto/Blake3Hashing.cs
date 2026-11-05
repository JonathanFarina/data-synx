namespace DataSynx.Core.Crypto;

/// <summary>
/// BLAKE3 hashing: plain (content hashes) and keyed (chunk IDs, which must not be computable without
/// the key; see docs/architecture/encryption.md §3). Backed by the managed SIMD Blake3 library.
/// </summary>
public static class Blake3Hashing
{
    /// <summary>Key size for keyed hashing.</summary>
    public const int KeySize = 32;

    /// <summary>Hashes <paramref name="data"/> in one call.</summary>
    public static Hash256 Hash(ReadOnlySpan<byte> data) => new(global::Blake3.Hasher.Hash(data).AsSpan());

    /// <summary>Keyed hash of <paramref name="data"/> with a 32-byte <paramref name="key"/>.</summary>
    public static Hash256 KeyedHash(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        using var hasher = Blake3Hasher.CreateKeyed(key);
        hasher.Append(data);
        return hasher.GetHash();
    }
}

/// <summary>
/// Incremental BLAKE3 hasher, for streaming whole-file hashes of any size with constant memory.
/// Not thread-safe; dispose after use.
/// </summary>
public sealed class Blake3Hasher : IDisposable
{
    private global::Blake3.Hasher _hasher;
    private bool _disposed;

    private Blake3Hasher(global::Blake3.Hasher hasher) => _hasher = hasher;

    /// <summary>Creates an unkeyed hasher.</summary>
    public static Blake3Hasher Create() => new(global::Blake3.Hasher.New());

    /// <summary>Creates a keyed hasher; <paramref name="key"/> must be 32 bytes.</summary>
    public static Blake3Hasher CreateKeyed(ReadOnlySpan<byte> key)
    {
        if (key.Length != Blake3Hashing.KeySize)
        {
            throw new ArgumentException($"BLAKE3 keys are {Blake3Hashing.KeySize} bytes.", nameof(key));
        }

        return new(global::Blake3.Hasher.NewKeyed(key));
    }

    /// <summary>Adds data. Large inputs (≥ 128 KiB) are hashed on multiple threads.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.Length >= 128 * 1024)
        {
            _hasher.UpdateWithJoin(data);
        }
        else
        {
            _hasher.Update(data);
        }
    }

    /// <summary>Returns the 256-bit hash of everything appended so far (the hasher can keep being used).</summary>
    public Hash256 GetHash()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new(_hasher.Finalize().AsSpan());
    }

    /// <summary>Writes extended output (XOF) of any length, starting at offset 0.</summary>
    public void GetOutput(Span<byte> output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasher.Finalize(output);
    }

    /// <summary>Resets to the initial state (keeping the key, if any).</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasher.Reset();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _hasher.Dispose();
            _disposed = true;
        }
    }
}
