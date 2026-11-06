using DataSynx.Core.Crypto;

namespace DataSynx.Storage.Tests;

public sealed class VerifyingReadStreamTests
{
    private static readonly byte[] Data = [1, 2, 3, 4, 5];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exact_matching_source_reads_through()
    {
        var s = new VerifyingReadStream(new MemoryStream(Data), 5, BlobChecksum.Compute(Data));
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, 2, Ct);
        Assert.Equal(Data, ms.ToArray());
    }

    [Fact]
    public async Task Short_source_fails() =>
        await Assert.ThrowsAsync<BlobIntegrityException>(() => new VerifyingReadStream(new MemoryStream([1, 2, 3]), 5, null).CopyToAsync(Stream.Null, Ct));

    [Fact]
    public async Task Long_source_fails_before_the_last_bytes_are_handed_over()
    {
        var s = new VerifyingReadStream(new MemoryStream([1, 2, 3, 4, 5, 6]), 5, null);
        var buffer = new byte[3];
        Assert.Equal(3, await s.ReadAsync(buffer, Ct));
        await Assert.ThrowsAsync<BlobIntegrityException>(async () => _ = await s.ReadAsync(buffer, Ct));

        var sync = new VerifyingReadStream(new MemoryStream([1, 2, 3, 4, 5, 6]), 5, null);
        Assert.Equal(3, sync.Read(buffer, 0, 3));
        Assert.Throws<BlobIntegrityException>(() => sync.Read(buffer, 0, 3));
    }

    [Fact]
    public async Task Wrong_content_fails_before_the_last_bytes_are_handed_over()
    {
        var s = new VerifyingReadStream(new MemoryStream([1, 2, 3, 4, 9]), 5, BlobChecksum.Compute(Data));
        var buffer = new byte[3];
        Assert.Equal(3, await s.ReadAsync(buffer, Ct));
        await Assert.ThrowsAsync<BlobIntegrityException>(async () => _ = await s.ReadAsync(buffer, Ct));
    }

    [Fact]
    public async Task Empty_source_verifies_on_first_read()
    {
        var ok = new VerifyingReadStream(new MemoryStream([]), 0, BlobChecksum.Compute([]));
        Assert.Equal(0, await ok.ReadAsync(new byte[4], Ct));
        var bad = new VerifyingReadStream(new MemoryStream([1]), 0, null);
        await Assert.ThrowsAsync<BlobIntegrityException>(async () => _ = await bad.ReadAsync(new byte[4], Ct));
    }
}
