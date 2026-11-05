using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace DataSynx.Core.Crypto;

/// <summary>A 256-bit hash value (e.g. a BLAKE3 content hash or keyed chunk ID). Value type, no allocation.</summary>
public readonly struct Hash256 : IEquatable<Hash256>
{
    /// <summary>Size in bytes.</summary>
    public const int Size = 32;

    private readonly Bytes32 _bytes;

    /// <summary>Creates a hash from exactly <see cref="Size"/> bytes.</summary>
    public Hash256(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new ArgumentException($"A Hash256 needs exactly {Size} bytes.", nameof(bytes));
        }

        bytes.CopyTo(_bytes);
    }

    /// <summary>The hash bytes (a view of this value; don't keep it beyond the value's lifetime).</summary>
    [UnscopedRef]
    public ReadOnlySpan<byte> AsSpan() => _bytes;

    /// <summary>Copies the hash into <paramref name="destination"/>.</summary>
    public void CopyTo(Span<byte> destination) => AsSpan().CopyTo(destination);

    /// <summary>Lower-case hex representation.</summary>
    public override string ToString() => Convert.ToHexStringLower(AsSpan());

    /// <summary>Parses a 64-character hex string.</summary>
    public static Hash256 Parse(string hex) => new(Convert.FromHexString(hex));

    /// <inheritdoc />
    public bool Equals(Hash256 other) => AsSpan().SequenceEqual(other.AsSpan());

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Hash256 other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => BitConverter.ToInt32(AsSpan());

    /// <summary>Equality.</summary>
    public static bool operator ==(Hash256 left, Hash256 right) => left.Equals(right);

    /// <summary>Inequality.</summary>
    public static bool operator !=(Hash256 left, Hash256 right) => !left.Equals(right);

    [InlineArray(Size)]
    private struct Bytes32
    {
        private byte _element0;
    }
}
