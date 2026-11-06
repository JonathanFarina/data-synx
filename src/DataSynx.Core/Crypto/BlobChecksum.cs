using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// Transport-integrity checksums for a stored object: SHA-256 and MD5, computed in one pass. Every
/// provider can verify at least one of them on upload (S3 <c>x-amz-checksum-sha256</c> or
/// <c>Content-MD5</c>; Azure and GCS <c>Content-MD5</c>), so the client never needs to know which
/// provider it is talking to. These protect against corruption in transit and at rest; they are not a
/// security boundary (content is already authenticated by AES-GCM and the pack index hash).
/// </summary>
/// <param name="Sha256">SHA-256 digest (32 bytes).</param>
/// <param name="Md5">MD5 digest (16 bytes).</param>
public sealed record BlobChecksum(byte[] Sha256, byte[] Md5)
{
    /// <summary>Base64 SHA-256 (the form HTTP headers use).</summary>
    public string Sha256Base64 => Convert.ToBase64String(Sha256);

    /// <summary>Base64 MD5 (the form <c>Content-MD5</c> uses).</summary>
    public string Md5Base64 => Convert.ToBase64String(Md5);

    /// <summary>Checksums of <paramref name="data"/>.</summary>
    public static BlobChecksum Compute(ReadOnlySpan<byte> data)
    {
        using var h = new BlobChecksumHasher();
        h.Append(data);
        return h.Finish();
    }

    /// <summary>Checksums of a stream, read to the end.</summary>
    public static async Task<(BlobChecksum Checksum, long Length)> ComputeAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var h = new BlobChecksumHasher();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                h.Append(buffer.AsSpan(0, n));
                total += n;
            }

            return (h.Finish(), total);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Constant-time equality.</summary>
    public bool Matches(BlobChecksum other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return ConstantTime.Equals(Sha256, other.Sha256) & ConstantTime.Equals(Md5, other.Md5);
    }

    /// <summary>Validates sizes.</summary>
    public BlobChecksum Validate()
    {
        if (Sha256 is not { Length: 32 } || Md5 is not { Length: 16 })
        {
            throw new ArgumentException("Checksum must be SHA-256 (32 bytes) and MD5 (16 bytes).");
        }

        return this;
    }
}

/// <summary>Incremental <see cref="BlobChecksum"/>.</summary>
public sealed class BlobChecksumHasher : IDisposable
{
    private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

#pragma warning disable CA5351 // MD5 is required by cloud upload APIs for transport integrity, not used for security.
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
#pragma warning restore CA5351

    /// <summary>Adds bytes.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        _sha256.AppendData(data);
        _md5.AppendData(data);
    }

    /// <summary>Returns the checksum and resets.</summary>
    public BlobChecksum Finish() => new(_sha256.GetHashAndReset(), _md5.GetHashAndReset());

    /// <inheritdoc />
    public void Dispose()
    {
        _sha256.Dispose();
        _md5.Dispose();
    }
}
