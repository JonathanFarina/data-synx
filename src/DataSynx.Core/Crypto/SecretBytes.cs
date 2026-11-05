using System.Diagnostics;
using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// Holds key material in pinned memory that is zeroed on disposal (GUARDRAILS G1.6). The content is
/// never exposed through <see cref="ToString"/>, the debugger display or serialisation.
/// </summary>
[DebuggerDisplay("{ToString(),nq}")]
public sealed class SecretBytes : IDisposable
{
    private readonly byte[] _buffer;
    private bool _disposed;

    /// <summary>Creates zero-filled secret storage of <paramref name="length"/> bytes.</summary>
    public SecretBytes(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _buffer = GC.AllocateArray<byte>(length, pinned: true);
    }

    /// <summary>Finalizer: zeroes the buffer if the owner forgot to dispose.</summary>
    ~SecretBytes() => CryptographicOperations.ZeroMemory(_buffer);

    /// <summary>Copies <paramref name="source"/> into new secret storage.</summary>
    public static SecretBytes CopyOf(ReadOnlySpan<byte> source)
    {
        var s = new SecretBytes(source.Length);
        source.CopyTo(s._buffer);
        return s;
    }

    /// <summary>Creates secret storage filled from the operating system's CSPRNG.</summary>
    public static SecretBytes Random(int length)
    {
        var s = new SecretBytes(length);
        SecureRandom.Fill(s._buffer);
        return s;
    }

    /// <summary>Length in bytes.</summary>
    public int Length => _buffer.Length;

    /// <summary>Read-only view of the secret. Don't copy it into unmanaged or long-lived storage.</summary>
    public ReadOnlySpan<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _buffer;
        }
    }

    /// <summary>Writable view, for code in this assembly that fills the secret.</summary>
    internal Span<byte> WritableSpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _buffer;
        }
    }

    /// <summary>The underlying buffer, so tests can prove it is zeroed after disposal.</summary>
    internal byte[] BufferForTests => _buffer;

    /// <summary>Constant-time comparison with <paramref name="other"/> (GUARDRAILS G1.8).</summary>
    public bool FixedTimeEquals(ReadOnlySpan<byte> other) => ConstantTime.Equals(Span, other);

    /// <summary>Never reveals the content.</summary>
    public override string ToString() => _disposed ? "SecretBytes(disposed)" : $"SecretBytes({_buffer.Length} bytes)";

    /// <summary>Zeroes and releases the secret.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            CryptographicOperations.ZeroMemory(_buffer);
            _disposed = true;
            GC.SuppressFinalize(this);
        }
    }
}
