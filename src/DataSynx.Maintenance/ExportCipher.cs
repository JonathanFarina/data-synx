using System.Buffers.Binary;
using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Maintenance;

/// <summary>
/// The at-rest encryption of namespace exports (F-4.10), format <c>DSXE</c> v1:
/// <code>
/// file    = "DSXE" ‖ version(1) = 1 ‖ accountId(16, big-endian) ‖ envelopeLength(u32 LE) ‖ envelope ‖ frame*
/// frame   = sealedLength(u32 LE) ‖ AES-256-GCM(dek, plaintext ≤ 1 MiB, aad)
/// aad     = "dsx/ns-export/v1\0" ‖ accountId(16) ‖ frameIndex(u64 LE) ‖ last(1)
/// </code>
/// The data key is random per export and wrapped by the server master key (<c>ServerSecretProtector</c>, purpose
/// <c>namespace-export:&lt;account&gt;</c>), so an export is useless without the keyring. Binding the account, the frame's
/// position and the last-frame flag into each frame's associated data means frames can't be reordered, dropped, moved
/// between exports or cut off at the end without the restore failing.
/// </summary>
public static class ExportCipher
{
    /// <summary>Plaintext bytes per frame.</summary>
    public const int FrameSize = 1 << 20;

    private const byte Version = 1;
    private static ReadOnlySpan<byte> Magic => "DSXE"u8;
    private static readonly byte[] AadLabel = Encoding.ASCII.GetBytes("dsx/ns-export/v1\0");

    /// <summary>The purpose the data key is wrapped under.</summary>
    public static string Purpose(Guid accountId) => "namespace-export:" + accountId.ToString("D");

    /// <summary>Writes the header; returns a stream that encrypts what's written to it (dispose it to finish the file).</summary>
    public static async Task<Stream> EncryptAsync(Stream output, Guid accountId, SecretBytes dataKey, byte[] wrappedKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(wrappedKey);
        var header = new byte[4 + 1 + 16 + 4];
        Magic.CopyTo(header);
        header[4] = Version;
        accountId.TryWriteBytes(header.AsSpan(5, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(21), (uint)wrappedKey.Length);
        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(wrappedKey, cancellationToken).ConfigureAwait(false);
        return new EncryptingStream(output, accountId, dataKey);
    }

    /// <summary>Reads the header: the account the export is for, and its wrapped data key.</summary>
    /// <exception cref="InvalidDataException">Not a DSXE v1 file.</exception>
    public static async Task<(Guid AccountId, byte[] WrappedKey)> ReadHeaderAsync(Stream input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var header = new byte[25];
        await ReadExactlyOrThrowAsync(input, header, cancellationToken).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual(Magic) || header[4] != Version)
        {
            throw new InvalidDataException("Not a DataSynx namespace export (DSXE v1).");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(21));
        if (length is 0 or > 4096)
        {
            throw new InvalidDataException("The export's key envelope is malformed.");
        }

        var wrapped = new byte[length];
        await ReadExactlyOrThrowAsync(input, wrapped, cancellationToken).ConfigureAwait(false);
        return (new Guid(header.AsSpan(5, 16), bigEndian: true), wrapped);
    }

    /// <summary>
    /// Copies an export with its wrapped data key replaced (moving to another master key, F-2.10). Only the header changes:
    /// the frames are bound to the account and their positions, not to the wrapped key, so they're copied as they are and
    /// the export is never decrypted. Returns the old wrapped key.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a DSXE v1 file.</exception>
    public static async Task<byte[]> CopyWithKeyAsync(Stream input, Stream output, Func<byte[], ValueTask<byte[]>> rewrap, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(rewrap);
        var (accountId, wrapped) = await ReadHeaderAsync(input, cancellationToken).ConfigureAwait(false);
        var rewrapped = await rewrap(wrapped).ConfigureAwait(false);
        var header = new byte[4 + 1 + 16 + 4];
        Magic.CopyTo(header);
        header[4] = Version;
        accountId.TryWriteBytes(header.AsSpan(5, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(21), (uint)rewrapped.Length);
        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(rewrapped, cancellationToken).ConfigureAwait(false);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return wrapped;
    }

    /// <summary>A stream of the plaintext, read from the frames that follow the header.</summary>
    public static Stream Decrypt(Stream input, Guid accountId, SecretBytes dataKey) => new DecryptingStream(input, accountId, dataKey);

    private static byte[] Aad(Guid accountId, long index, bool last)
    {
        var aad = new byte[AadLabel.Length + 16 + 8 + 1];
        AadLabel.CopyTo(aad, 0);
        accountId.TryWriteBytes(aad.AsSpan(AadLabel.Length, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64LittleEndian(aad.AsSpan(AadLabel.Length + 16), index);
        aad[^1] = last ? (byte)1 : (byte)0;
        return aad;
    }

    private static async Task ReadExactlyOrThrowAsync(Stream input, Memory<byte> buffer, CancellationToken ct)
    {
        try
        {
            await input.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("The export is truncated.", e);
        }
    }

    private sealed class EncryptingStream(Stream output, Guid accountId, SecretBytes key) : Stream
    {
        private readonly byte[] _buffer = new byte[FrameSize];
        private int _filled;
        private long _index;
        private bool _finished;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => !_finished;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            while (buffer.Length > 0)
            {
                if (_filled == FrameSize)
                {
                    await SealAsync(last: false, cancellationToken).ConfigureAwait(false);
                }

                var n = Math.Min(buffer.Length, FrameSize - _filled);
                buffer[..n].CopyTo(_buffer.AsMemory(_filled));
                _filled += n;
                buffer = buffer[n..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (!_finished)
            {
                await SealAsync(last: true, CancellationToken.None).ConfigureAwait(false);
                _finished = true;
                await output.FlushAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_finished)
            {
                SealAsync(last: true, CancellationToken.None).GetAwaiter().GetResult();
                _finished = true;
                output.Flush();
            }

            base.Dispose(disposing);
        }

        private async Task SealAsync(bool last, CancellationToken ct)
        {
            var sealedFrame = new byte[4 + _filled + Aes256Gcm.Overhead];
            var n = Aes256Gcm.Seal(key, _buffer.AsSpan(0, _filled), Aad(accountId, _index, last), sealedFrame.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(sealedFrame, (uint)n);
            await output.WriteAsync(sealedFrame.AsMemory(0, 4 + n), ct).ConfigureAwait(false);
            _index++;
            _filled = 0;
        }
    }

    private sealed class DecryptingStream(Stream input, Guid accountId, SecretBytes key) : Stream
    {
        private byte[] _plain = [];
        private int _offset;
        private long _index;
        private bool _sawLast;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset == _plain.Length)
            {
                if (_sawLast)
                {
                    return 0;
                }

                await NextFrameAsync(cancellationToken).ConfigureAwait(false);
            }

            var n = Math.Min(buffer.Length, _plain.Length - _offset);
            _plain.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private async Task NextFrameAsync(CancellationToken ct)
        {
            var lengthBytes = new byte[4];
            await ReadExactlyOrThrowAsync(input, lengthBytes, ct).ConfigureAwait(false); // no last frame: truncated
            var length = BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
            if (length < Aes256Gcm.Overhead || length > FrameSize + Aes256Gcm.Overhead)
            {
                throw new InvalidDataException("The export is malformed.");
            }

            var sealedFrame = new byte[length];
            await ReadExactlyOrThrowAsync(input, sealedFrame, ct).ConfigureAwait(false);
            var plain = new byte[length - Aes256Gcm.Overhead];
            foreach (var last in new[] { false, true })
            {
                if (Aes256Gcm.TryOpen(key, sealedFrame, Aad(accountId, _index, last), plain, out var written))
                {
                    _plain = plain[..written];
                    _offset = 0;
                    _index++;
                    _sawLast = last;
                    if (last && await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                    {
                        throw new InvalidDataException("The export has data after its last frame.");
                    }

                    return;
                }
            }

            throw new InvalidDataException("The export is corrupt or was altered (a frame failed authentication).");
        }
    }
}
