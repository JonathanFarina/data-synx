using DataSynx.Core.Crypto;

namespace DataSynx.Transfer.Download;

/// <summary>
/// What an interrupted download already has (sync-and-transfer.md §2.4): a sidecar next to its temporary file listing
/// the chunks written. Chunks are recorded only after the data file has been flushed to disk, so the list never claims
/// more than the file holds; a torn last line is ignored. The whole-file hash at the end checks everything anyway: if
/// the record and the file ever disagree, the download fails verification and starts afresh.
/// </summary>
internal sealed class DownloadProgress : IDisposable
{
    private const string Format = "dsx-download-progress v1";
    private readonly FileStream _log;
    private readonly Lock _gate = new();

    private DownloadProgress(FileStream log, HashSet<Hash256> done, bool resumed)
    {
        _log = log;
        Done = done;
        Resumed = resumed;
    }

    /// <summary>Chunks already written (empty for a fresh start).</summary>
    public HashSet<Hash256> Done { get; }

    /// <summary>Whether this continues an earlier attempt (the data file is kept).</summary>
    public bool Resumed { get; }

    /// <summary>The sidecar's path for a temporary file.</summary>
    public static string PathFor(string tempPath) => tempPath + ".progress";

    /// <summary>Opens the record for <paramref name="tempPath"/>: the earlier attempt's if it was for this version, else a fresh one.</summary>
    public static DownloadProgress Open(string tempPath, Guid versionId, long size)
    {
        var path = PathFor(tempPath);
        var header = $"{Format} {versionId:N} {size}";
        var done = new HashSet<Hash256>();
        var resumed = false;
        if (File.Exists(path) && File.Exists(tempPath) && new FileInfo(tempPath).Length == size)
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length > 0 && lines[0] == header)
            {
                resumed = true;
                foreach (var line in lines.Skip(1))
                {
                    if (line.Length == Hash256.Size * 2)
                    {
                        try
                        {
                            done.Add(new Hash256(Convert.FromHexString(line)));
                        }
                        catch (FormatException)
                        {
                            // a torn line from a crash: that chunk is fetched again
                        }
                    }
                }
            }
        }

        var log = new FileStream(path, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
        if (!resumed)
        {
            using var writer = new StreamWriter(log, leaveOpen: true);
            writer.WriteLine(header);
            writer.Flush();
            log.Flush(flushToDisk: true);
        }

        return new DownloadProgress(log, done, resumed);
    }

    /// <summary>Records chunks whose data is already flushed to disk.</summary>
    public void Record(IEnumerable<Hash256> chunks)
    {
        var text = string.Concat(chunks.Select(c => Convert.ToHexString(c.AsSpan()) + "\n"));
        if (text.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            _log.Write(System.Text.Encoding.ASCII.GetBytes(text));
            _log.Flush(flushToDisk: true);
        }
    }

    /// <summary>Removes the record (the download finished, or was abandoned).</summary>
    public void Delete()
    {
        _log.Dispose();
        try
        {
            File.Delete(_log.Name);
        }
        catch (IOException)
        {
        }
    }

    /// <inheritdoc />
    public void Dispose() => _log.Dispose();
}
