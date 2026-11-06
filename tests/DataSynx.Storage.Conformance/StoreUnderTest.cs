namespace DataSynx.Storage.Conformance;

/// <summary>A provider instance prepared for the conformance suite.</summary>
public interface IStoreUnderTest : IAsyncDisposable
{
    /// <summary>The store. Each instance must be isolated (its own bucket, container or prefix).</summary>
    IBlobStore Store { get; }

    /// <summary>Prefix under which this instance's keys live (e.g. <c>conformance/&lt;guid&gt;/</c>).</summary>
    string Prefix { get; }

    /// <summary>The client the suite uses to execute tickets (as a DataSynx client would).</summary>
    HttpClient Http { get; }

    /// <summary>The clock the store and the executor agree on.</summary>
    TimeProvider Time { get; }

    /// <summary>The page size the provider was configured to list with (small, so paging is exercised).</summary>
    int ListPageSize { get; }

    /// <summary>Shortest ticket lifetime to use for expiry checks.</summary>
    TimeSpan ShortTicketTtl { get; }

    /// <summary>Size used for the large-object checks (default 96 MiB: above any pack or chunk size).</summary>
    long LargeObjectBytes => 96L * 1024 * 1024;

    /// <summary>Returns once <paramref name="instant"/> has passed for the store (waits for real clocks; advances fake ones).</summary>
    Task WaitUntilAsync(DateTimeOffset instant, CancellationToken cancellationToken);
}
