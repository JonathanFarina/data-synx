using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>Parsed header of a chunk envelope.</summary>
/// <param name="Compressed">Payload is zstd-compressed (flag bit 0).</param>
/// <param name="KeyGeneration">Generation of the file key the chunk key was derived from.</param>
public readonly record struct ChunkEnvelopeHeader(bool Compressed, byte KeyGeneration);

/// <summary>
/// Chunk envelope v1 (docs/architecture/encryption.md §4.1): one encrypted chunk, self-contained so
/// packs can be compacted without keys.
/// <code>
/// envelope = header(8) ‖ nonce(12) ‖ ciphertext ‖ tag(16)
/// header   = "DSXC" ‖ version(1) = 1 ‖ algorithm(1) = 1 (AES-256-GCM) ‖ flags(1) ‖ keyGeneration(1)
/// AAD      = header ‖ chunkId(32)
/// </code>
/// Binding the chunk ID into the AAD means a server can't substitute one stored chunk for another.
/// </summary>
public static class ChunkEnvelope
{
    /// <summary>Header size.</summary>
    public const int HeaderSize = 8;

    /// <summary>Bytes added to the payload.</summary>
    public const int Overhead = HeaderSize + Aes256Gcm.Overhead;

    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Algorithm ID for AES-256-GCM.</summary>
    public const byte AlgorithmAes256Gcm = 1;

    private const byte FlagCompressed = 0x01;
    private const byte KnownFlags = FlagCompressed;
    private static ReadOnlySpan<byte> Magic => "DSXC"u8;

    /// <summary>Encrypts a chunk payload (already compressed, if <paramref name="compressed"/>).</summary>
    /// <param name="chunkKey">Per-chunk key (from the file's content key and the chunk ID).</param>
    /// <param name="chunkId">The chunk's ID (keyed BLAKE3 of its plaintext).</param>
    /// <param name="keyGeneration">File key generation.</param>
    /// <param name="compressed">Whether <paramref name="payload"/> is zstd-compressed.</param>
    /// <param name="payload">Bytes to encrypt.</param>
    /// <param name="destination">At least <c>payload.Length + Overhead</c> bytes.</param>
    /// <returns>Envelope length.</returns>
    public static int Seal(SecretBytes chunkKey, Hash256 chunkId, byte keyGeneration, bool compressed, ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        var length = payload.Length + Overhead;
        if (destination.Length < length)
        {
            throw new ArgumentException($"Destination needs {length} bytes.", nameof(destination));
        }

        WriteHeader(destination, compressed, keyGeneration);
        Aes256Gcm.Seal(chunkKey, payload, Aad(destination[..HeaderSize], chunkId), destination[HeaderSize..length]);
        return length;
    }

    /// <summary>Reads and validates the header (magic, version, algorithm, no unknown flags).</summary>
    /// <exception cref="InvalidDataException">Not a v1 chunk envelope.</exception>
    public static ChunkEnvelopeHeader ReadHeader(ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < Overhead)
        {
            throw new InvalidDataException("Chunk envelope is too short.");
        }

        if (!envelope[..4].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a chunk envelope.");
        }

        if (envelope[4] != Version)
        {
            throw new InvalidDataException($"Unsupported chunk envelope version {envelope[4]}.");
        }

        if (envelope[5] != AlgorithmAes256Gcm)
        {
            throw new InvalidDataException($"Unsupported chunk envelope algorithm {envelope[5]}.");
        }

        if ((envelope[6] & ~KnownFlags) != 0)
        {
            throw new InvalidDataException("Chunk envelope has unknown flags set.");
        }

        return new ChunkEnvelopeHeader((envelope[6] & FlagCompressed) != 0, envelope[7]);
    }

    /// <summary>Decrypts and authenticates an envelope.</summary>
    /// <param name="chunkKey">Per-chunk key.</param>
    /// <param name="chunkId">The ID the chunk is expected to have.</param>
    /// <param name="envelope">The envelope.</param>
    /// <param name="payload">At least <c>envelope.Length - Overhead</c> bytes.</param>
    /// <param name="written">Payload length.</param>
    /// <param name="header">Parsed header (tells the caller whether to decompress).</param>
    /// <returns><c>false</c> if authentication fails (wrong key, wrong chunk ID, tampered).</returns>
    /// <exception cref="InvalidDataException">Not a valid v1 envelope.</exception>
    public static bool TryOpen(SecretBytes chunkKey, Hash256 chunkId, ReadOnlySpan<byte> envelope, Span<byte> payload, out int written, out ChunkEnvelopeHeader header)
    {
        header = ReadHeader(envelope);
        return Aes256Gcm.TryOpen(chunkKey, envelope[HeaderSize..], Aad(envelope[..HeaderSize], chunkId), payload, out written);
    }

    /// <summary>Deterministic sealing with a fixed nonce: golden vectors only (internal by design).</summary>
    internal static int SealWithNonce(SecretBytes chunkKey, Hash256 chunkId, byte keyGeneration, bool compressed, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        var length = payload.Length + Overhead;
        WriteHeader(destination, compressed, keyGeneration);
        nonce.CopyTo(destination[HeaderSize..]);
        var start = HeaderSize + Aes256Gcm.NonceSize;
        Aes256Gcm.SealWithNonce(chunkKey, nonce, payload, Aad(destination[..HeaderSize], chunkId), destination.Slice(start, payload.Length), destination.Slice(start + payload.Length, Aes256Gcm.TagSize));
        return length;
    }

    private static void WriteHeader(Span<byte> destination, bool compressed, byte keyGeneration)
    {
        Magic.CopyTo(destination);
        destination[4] = Version;
        destination[5] = AlgorithmAes256Gcm;
        destination[6] = compressed ? FlagCompressed : (byte)0;
        destination[7] = keyGeneration;
    }

    private static byte[] Aad(ReadOnlySpan<byte> header, Hash256 chunkId)
    {
        var aad = new byte[HeaderSize + Hash256.Size];
        header.CopyTo(aad);
        chunkId.CopyTo(aad.AsSpan(HeaderSize));
        return aad;
    }
}
