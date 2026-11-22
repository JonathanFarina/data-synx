using System.Buffers;
using DataSynx.Core.Crypto;
using DataSynx.Sync.State;

namespace DataSynx.Sync.Local;

/// <summary>How a settle attempt ended.</summary>
public enum SettleOutcome
{
    /// <summary>Read in full while unchanged: <see cref="SettleResult.Entry"/> carries its content hash.</summary>
    Settled = 1,

    /// <summary>Nothing (or no longer a regular file) is at the path.</summary>
    Gone = 2,

    /// <summary>Another program has it open for writing (Windows) or it can't be opened right now: back off and retry.</summary>
    Busy = 3,

    /// <summary>It kept changing (still being written): retry later.</summary>
    Unstable = 4,

    /// <summary>This user can't read it: recorded as is and skipped until it changes.</summary>
    Inaccessible = 5,
}

/// <summary>The result of settling a file.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Entry">When settled: the file as read (size, modification time, identity and BLAKE3 content hash).</param>
public sealed record SettleResult(SettleOutcome Outcome, LocalEntry? Entry = null);

/// <summary>Tuning for <see cref="FileSettler"/>.</summary>
public sealed record SettleOptions
{
    /// <summary>How long a file must go unmodified before it's read (sync-and-transfer.md §1.5: 300 ms).</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>How long a file that keeps changing is waited for before giving up as <see cref="SettleOutcome.Unstable"/>.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How many times a file that changes while being read is read again before giving up.</summary>
    public int ReadAttempts { get; init; } = 3;
}

/// <summary>
/// Settling (sync-and-transfer.md §1.5): a file is only read once it's been stable for a short window (extended while
/// it's still being written), opened so that nobody can write to it meanwhile (share-deny-write; on Windows a file
/// another program is writing can't be opened that way, so it's reported busy for a back-off), hashed with BLAKE3 (the
/// manifest's whole-file hash), then stat'ed again: if its size, modification time or identity moved during the read,
/// the result is thrown away and it's read again.
/// </summary>
public sealed class FileSettler(string root, SettleOptions? options = null, TimeProvider? time = null)
{
    private const int BufferSize = 1 << 20;
    private readonly SettleOptions _options = options ?? new SettleOptions();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Tests only: runs between reading a file and stat'ing it again (to change it mid-read).</summary>
    internal Func<string, Task>? AfterRead { get; set; }

    /// <summary>Waits for the file at <paramref name="relativePath"/> to settle and hashes it.</summary>
    public async Task<SettleResult> SettleAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var osPath = LocalNames.Resolve(root, relativePath);
        var deadline = _time.GetUtcNow() + _options.MaxWait;
        var reads = 0;
        FileStat? seen = null;
        var seenAt = DateTimeOffset.MinValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = Stat(osPath);
            if (before is null)
            {
                return new SettleResult(SettleOutcome.Gone);
            }

            // Stable for the window yet: unmodified for that long, or seen unchanged that long apart (which also copes
            // with a modification time in the future)? If not, wait and look again; a growing file keeps extending it.
            var now = _time.GetUtcNow();
            var quiet = now - DateTimeOffset.FromUnixTimeMilliseconds(before.Value.ModifiedAt);
            if (quiet < _options.Window && !(seen == before && now - seenAt >= _options.Window))
            {
                if (seen != before)
                {
                    (seen, seenAt) = (before, now);
                }

                if (now >= deadline)
                {
                    return new SettleResult(SettleOutcome.Unstable);
                }

                var wait = _options.Window - (quiet < TimeSpan.Zero ? TimeSpan.Zero : quiet);
                await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            Hash256 hash;
            long read;
            try
            {
                (hash, read) = await HashAsync(osPath, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return new SettleResult(SettleOutcome.Gone);
            }
            catch (DirectoryNotFoundException)
            {
                return new SettleResult(SettleOutcome.Gone);
            }
            catch (UnauthorizedAccessException)
            {
                return new SettleResult(SettleOutcome.Inaccessible);
            }
            catch (IOException)
            {
                return new SettleResult(SettleOutcome.Busy); // locked by its writer (sharing violation) or similar
            }

            if (AfterRead is not null)
            {
                await AfterRead(osPath).ConfigureAwait(false);
            }

            var after = Stat(osPath);
            if (after == before && read == before.Value.Size)
            {
                return new SettleResult(SettleOutcome.Settled, new LocalEntry(relativePath, LocalKind.File, before.Value.FileId.Length == 0 ? null : before.Value.FileId.ToArray(), before.Value.Size, before.Value.ModifiedAt, hash.AsSpan().ToArray(), null));
            }

            // It changed under us: what we read is no good.
            if (++reads >= _options.ReadAttempts || _time.GetUtcNow() >= deadline)
            {
                return new SettleResult(SettleOutcome.Unstable);
            }
        }
    }

    /// <summary>
    /// Records a settled file's hash in the Local tree, if the entry there still describes the same (size, mtime,
    /// identity); returns whether it did. A file the scanner has since seen change keeps no hash.
    /// </summary>
    public static bool Record(SyncStateDb state, SettleResult settled)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settled);
        if (settled is not { Outcome: SettleOutcome.Settled, Entry: { } entry })
        {
            throw new ArgumentException("Only a settled file's hash can be recorded.", nameof(settled));
        }

        using var tx = state.Begin();
        var known = state.GetLocal(entry.Path);
        if (known is null || known.Kind != LocalKind.File || known.Size != entry.Size || known.ModifiedAt != entry.ModifiedAt
            || !(known.FileId ?? []).AsSpan().SequenceEqual(entry.FileId))
        {
            return false;
        }

        tx.UpsertLocal(known with { ContentHash = entry.ContentHash });
        tx.Commit();
        return true;
    }

    private static async Task<(Hash256 Hash, long Read)> HashAsync(string osPath, CancellationToken cancellationToken)
    {
        // FileShare.Read: nobody may open it for writing while we read (enforced on Windows; advisory elsewhere, where the
        // re-stat afterwards catches writers).
        await using var stream = new FileStream(osPath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        using var hasher = Blake3Hasher.Create();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.Append(buffer.AsSpan(0, n));
                total += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (hasher.GetHash(), total);
    }

    private readonly record struct FileStat(long Size, long ModifiedAt, ReadOnlyMemory<byte> FileId)
    {
        public bool Equals(FileStat other) => Size == other.Size && ModifiedAt == other.ModifiedAt && FileId.Span.SequenceEqual(other.FileId.Span);

        public override int GetHashCode() => HashCode.Combine(Size, ModifiedAt);
    }

    /// <summary>A regular file's (size, mtime, identity), or null if there's no regular file there.</summary>
    private static FileStat? Stat(string osPath)
    {
        var info = new FileInfo(osPath);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        byte[]? id;
        try
        {
            id = FileIdentity.Of(osPath);
        }
        catch (IOException)
        {
            id = []; // there, but its identity can't be read (as the scanner records it)
        }

        return id is null ? null : new FileStat(info.Length, LocalScanner.UnixMillis(info.LastWriteTimeUtc), id);
    }
}
