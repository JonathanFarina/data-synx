using DataSynx.Core.Chunking;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;

namespace DataSynx.Transfer.Tests;

/// <summary>
/// Resume after a crash or network loss (F-5.8): an interrupted upload, run again, sends only what the server is still
/// missing (at most the packs that were in flight are redone); an interrupted download, called again with the same
/// temporary file, fetches only what it doesn't have; expired tickets are renewed instead of failing.
/// </summary>
public sealed class ResumeTests : IDisposable
{
    private static readonly ManifestMetadata Meta = new(new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero), 0);
    private static readonly ChunkerParameters Small = new(16 * 1024, 64 * 1024, 256 * 1024, 2);
    private static readonly TicketExecutorOptions OneTry = new() { MaxAttempts = 1 };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-resume-" + Guid.NewGuid().ToString("N"));
    private readonly NodeKey _node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
    private readonly FileKeys _keys;
    private readonly FakeTransferService _service = new();
    private readonly HttpClient _http;

    public ResumeTests()
    {
        Directory.CreateDirectory(_dir);
        _keys = _node.DeriveFileKeys();
        _http = new HttpClient(_service, disposeHandler: false);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _http.Dispose();
        _keys.Dispose();
        _node.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static byte[] Content(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private UploadPipeline Uploader(int workers = 2) =>
        new(_service, new TicketExecutor(_http, options: OneTry), new UploadOptions { Chunker = Small, PackBytes = 256 * 1024, Workers = workers });

    private DownloadPipeline Downloader() => new(_service, new TicketExecutor(_http, options: OneTry), new DownloadOptions { Workers = 2 });

    private async Task<UploadedVersion> UploadAsync(byte[] data)
    {
        using var up = Uploader();
        var version = await up.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        _service.Commit(version);
        return version;
    }

    [Fact]
    public async Task An_interrupted_upload_run_again_sends_only_what_the_server_is_missing()
    {
        var data = Content(4 * 1024 * 1024, 1);
        var versionId = Guid.CreateVersion7();
        using var up = Uploader(workers: 2);

        _service.PutsBeforeOutage = 6; // the network goes after six packs
        await Assert.ThrowsAsync<TransferException>(() => up.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, versionId, Meta, cancellationToken: Ct));
        var before = _service.PutBytes;
        Assert.InRange(before, 1, data.Length - 1);

        _service.PutsBeforeOutage = null; // back
        var version = await up.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, versionId, Meta, cancellationToken: Ct);

        // Altogether a little over the file: what was redone is at most the packs in flight when it failed.
        var total = _service.PutBytes;
        Assert.True(total < data.Length + (2 * 300 * 1024) + (data.Length / 20), $"{total} bytes sent for a {data.Length}-byte file across the interruption");
        Assert.True(version.BytesUploaded <= data.Length - before + (2 * 300 * 1024), $"The second run sent {version.BytesUploaded} bytes; {before} had arrived before.");
        _service.Commit(version);
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Path.Combine(_dir, "up"), cancellationToken: Ct);
        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
    }

    [Fact]
    public async Task An_interrupted_download_called_again_fetches_only_what_it_doesnt_have()
    {
        var data = Content(4 * 1024 * 1024, 2);
        var version = await UploadAsync(data);
        var temp = Path.Combine(_dir, ".dsx-download-r");
        var gets = _service.GetBytes;

        _service.GetsBeforeOutage = 8;
        await Assert.ThrowsAsync<TransferException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct));
        Assert.True(File.Exists(temp) && File.Exists(DownloadProgress.PathFor(temp)), "An interrupted download keeps its file and its record.");
        var first = _service.GetBytes - gets;

        _service.GetsBeforeOutage = null;
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct);

        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
        Assert.False(File.Exists(DownloadProgress.PathFor(temp)));
        Assert.True(first > 0 && got.BytesDownloaded < version.BytesUploaded - first + (2 * 300 * 1024), $"Resumed with {got.BytesDownloaded} bytes after {first}.");
    }

    [Fact]
    public async Task A_record_left_by_another_version_or_a_damaged_file_means_starting_afresh()
    {
        // The new version shares most chunks with the old one, at other offsets (something was inserted at the front),
        // so the old record would be wrong about where they are.
        var oldData = Content(1024 * 1024, 3);
        var old = await UploadAsync(oldData);
        var data = Content(20_000, 4).Concat(oldData).ToArray()[..oldData.Length];
        var version = await UploadAsync(data);
        var temp = Path.Combine(_dir, ".dsx-download-s");

        // Interrupted while downloading the old version.
        _service.GetsBeforeOutage = 2;
        await Assert.ThrowsAsync<TransferException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, old.VersionId, temp, cancellationToken: Ct));
        _service.GetsBeforeOutage = null;

        // Now the new one, into the same temporary file: the old record doesn't apply.
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct);
        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));

        // A record that claims more than the file holds (the file was damaged): the hash check refuses it and nothing is
        // left behind, so the next attempt starts clean.
        _service.GetsBeforeOutage = 3;
        await Assert.ThrowsAsync<TransferException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct));
        _service.GetsBeforeOutage = null;
        await using (var f = new FileStream(temp, FileMode.Open, FileAccess.Write))
        {
            f.Write(new byte[f.Length]);
        }

        var e = await Assert.ThrowsAsync<DownloadVerificationException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct));
        Assert.Contains("file hash", e.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(temp) || File.Exists(DownloadProgress.PathFor(temp)));
        got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct);
        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
    }

    [Fact]
    public async Task Expired_tickets_are_renewed_instead_of_failing()
    {
        var data = Content(2 * 1024 * 1024, 5);
        _service.ExpiredTickets = 3; // pack tickets
        var version = await UploadAsync(data);
        Assert.Equal(0, _service.ExpiredTickets);

        _service.ExpiredTickets = 3; // range tickets
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Path.Combine(_dir, "exp"), cancellationToken: Ct);
        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
        Assert.Equal(0, _service.ExpiredTickets);
    }

    [Fact]
    public async Task Transfers_interrupted_again_and_again_always_finish_correct_with_bounded_rework()
    {
        var random = new Random(6);
        for (var round = 0; round < 6; round++)
        {
            var data = Content(1024 * 1024 + random.Next(1024 * 1024), 100 + round);
            var versionId = Guid.CreateVersion7();
            using var up = Uploader();
            var putsBefore = _service.PutBytes;
            UploadedVersion? version = null;
            for (var attempt = 0; version is null; attempt++)
            {
                Assert.True(attempt < 50, "The upload never finished.");
                _service.PutsBeforeOutage = attempt < 4 ? random.Next(0, 4) : null;
                try
                {
                    version = await up.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, versionId, Meta, cancellationToken: Ct);
                }
                catch (TransferException)
                {
                }
            }

            _service.PutsBeforeOutage = null;
            _service.Commit(version);
            Assert.True(_service.PutBytes - putsBefore < data.Length * 2.5, $"Round {round}: {_service.PutBytes - putsBefore} bytes sent for {data.Length}.");

            var temp = Path.Combine(_dir, $".dsx-download-{round}");
            DownloadedVersion? got = null;
            for (var attempt = 0; got is null; attempt++)
            {
                Assert.True(attempt < 50, "The download never finished.");
                _service.GetsBeforeOutage = attempt < 4 ? random.Next(0, 4) : null;
                try
                {
                    got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct);
                }
                catch (TransferException)
                {
                }
            }

            _service.GetsBeforeOutage = null;
            Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
        }
    }
}
