using System.Diagnostics;
using DataSynx.Core.Crypto;

namespace DataSynx.Storage.Registry;

/// <summary>One step of a probe.</summary>
/// <param name="Name">What was tried.</param>
/// <param name="Ok">Whether it worked.</param>
/// <param name="Milliseconds">How long it took.</param>
/// <param name="Error">Why it failed (no secrets), or null.</param>
public sealed record ProbeStep(string Name, bool Ok, long Milliseconds, string? Error);

/// <summary>A probe's outcome: every step that ran, in order.</summary>
public sealed record ProbeResult(IReadOnlyList<ProbeStep> Steps)
{
    /// <summary>Whether every step worked.</summary>
    public bool Ok => Steps.Count > 0 && Steps.All(s => s.Ok);

    /// <summary>The first failure, if any, as one line.</summary>
    public string? FirstError => Steps.FirstOrDefault(s => !s.Ok) is { } f ? $"{f.Name}: {f.Error}" : null;
}

/// <summary>
/// The connectivity and permission check run before a store is saved (F-2.7): write a small object, read its
/// metadata and bytes back, find it by listing, sign an upload and a download ticket, delete it, and confirm it's gone.
/// Uses the same <see cref="IBlobStore"/> calls the server does, so a store that passes can do its job. The object
/// lives under <c>datasynx-probe/</c> and is removed whatever happens.
/// </summary>
public static class StoreProbe
{
    /// <summary>Key prefix of probe objects.</summary>
    public const string Prefix = "datasynx-probe/";

    /// <summary>Runs the probe (each step bounded by <paramref name="stepTimeout"/>, default 20 s).</summary>
    public static async Task<ProbeResult> RunAsync(IBlobStore store, CancellationToken cancellationToken, TimeSpan? stepTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var timeout = stepTimeout ?? TimeSpan.FromSeconds(20);
        var key = new BlobKey(Prefix + Guid.NewGuid().ToString("N"));
        var data = SecureRandom.GetBytes(4096);
        var checksum = BlobChecksum.Compute(data);
        var steps = new List<ProbeStep>();

        async Task<bool> Step(string name, Func<CancellationToken, Task<string?>> run)
        {
            var sw = Stopwatch.StartNew();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            string? error;
            try
            {
                error = await run(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                error = $"timed out after {timeout.TotalSeconds:0} s";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                error = Describe(e);
            }

            steps.Add(new ProbeStep(name, error is null, sw.ElapsedMilliseconds, error));
            return error is null;
        }

        try
        {
            if (!await Step("write", async ct =>
                {
                    using var content = new MemoryStream(data, writable: false);
                    await store.WriteAsync(key, content, data.Length, checksum, ct).ConfigureAwait(false);
                    return null;
                }).ConfigureAwait(false))
            {
                return new ProbeResult(steps);
            }

            _ = await Step("head", async ct => await store.HeadAsync(key, ct).ConfigureAwait(false) is { } info && info.Length == data.Length ? null : "the object's size is wrong or it's missing").ConfigureAwait(false)
                && await Step("read", async ct =>
                {
                    await using var s = await store.OpenReadAsync(key, null, ct).ConfigureAwait(false);
                    using var copy = new MemoryStream();
                    await s.CopyToAsync(copy, ct).ConfigureAwait(false);
                    return copy.ToArray().AsSpan().SequenceEqual(data) ? null : "the bytes read back differ from those written";
                }).ConfigureAwait(false)
                && await Step("list", async ct =>
                {
                    await foreach (var b in store.ListAsync(Prefix, ct).ConfigureAwait(false))
                    {
                        if (b.Key == key)
                        {
                            return null;
                        }
                    }

                    return "the object isn't listed";
                }).ConfigureAwait(false)
                && await Step("tickets", async ct =>
                {
                    _ = await store.CreateUploadTicketAsync(new BlobKey(Prefix + "ticket-check"), data.Length, checksum, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                    _ = await store.CreateDownloadTicketAsync(key, null, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                    return null;
                }).ConfigureAwait(false);

            _ = await Step("delete", async ct =>
            {
                await store.DeleteAsync(key, ct).ConfigureAwait(false);
                return await store.HeadAsync(key, ct).ConfigureAwait(false) is null ? null : "the object is still there after deleting it";
            }).ConfigureAwait(false);
            return new ProbeResult(steps);
        }
        finally
        {
            try
            {
                await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Best effort: the bucket's lifecycle rule (datasynx-probe/) removes leftovers.
            }
        }
    }

    /// <summary>A one-line reason for a failure. Storage errors never carry credentials or ticket URLs; others are trimmed.</summary>
    internal static string Describe(Exception e)
    {
        var inner = e is AggregateException { InnerException: { } i } ? i : e;
        var message = inner.Message.ReplaceLineEndings(" ");
        if (message.Length > 300)
        {
            message = message[..300] + "…";
        }

        return inner.GetType().Name + ": " + message;
    }
}
