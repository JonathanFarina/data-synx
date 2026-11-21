using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Storage.FileSystem;

/// <summary>Resolves the catalog at start-up so invalid store settings fail fast.</summary>
internal sealed class FileSystemStoreStartup(FileSystemStoreCatalog catalog) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = catalog.Stores.Count;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Somewhere the ticket endpoint can find file-system stores: configuration, or the admin store registry (F-2.7).</summary>
public interface IFileSystemStoreSource
{
    /// <summary>The store with this ID, or null.</summary>
    FileSystemBlobStore? Find(string id);
}

/// <summary>The file-system stores this process serves from configuration, by ID.</summary>
public sealed class FileSystemStoreCatalog(IEnumerable<FileSystemBlobStore> stores) : IFileSystemStoreSource
{
    private readonly Dictionary<StoreId, FileSystemBlobStore> _stores = stores.ToDictionary(s => s.Id);

    /// <summary>All stores.</summary>
    public IReadOnlyCollection<FileSystemBlobStore> Stores => _stores.Values;

    /// <summary>The store with this ID, or null.</summary>
    public FileSystemBlobStore? Find(string id)
    {
        try
        {
            return _stores.GetValueOrDefault(new StoreId(id));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Registration and the server-proxied ticket endpoint for file-system stores.</summary>
public static class FileSystemBlobEndpoints
{
    /// <summary>The <c>Authorization</c> scheme file-system tickets use.</summary>
    public const string AuthorizationScheme = "DataSynx-Ticket";

    /// <summary>
    /// Registers a file-system store for each entry under <paramref name="section"/> (an array of
    /// <see cref="FileSystemStoreOptions"/>). Settings are read when the catalog is first resolved, which
    /// happens at host start-up, so configuration added late (e.g. by test hosts) is seen and invalid
    /// settings stop the host from starting.
    /// </summary>
    public static IServiceCollection AddFileSystemBlobStores(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.AddSingleton(sp => new FileSystemStoreCatalog(section.GetChildren().Select(child =>
            new FileSystemBlobStore(
                child.Get<FileSystemStoreOptions>() ?? throw new InvalidOperationException($"Invalid file-system store settings at '{child.Path}'."),
                sp.GetService<TimeProvider>())).ToList()));
        services.AddSingleton<IFileSystemStoreSource>(sp => sp.GetRequiredService<FileSystemStoreCatalog>());
        services.AddHostedService<FileSystemStoreStartup>();
        return services;
    }

    /// <summary>
    /// Maps <c>PUT|GET /blob/fs/{storeId}</c> with <c>Authorization: DataSynx-Ticket {token}</c>: executes a
    /// file-system ticket. The token is the
    /// only authorisation; it fixes the method, key, expiry, length and checksum (uploads) or range
    /// (downloads), and the request can't change any of them.
    /// </summary>
    public static IEndpointConventionBuilder MapFileSystemBlobEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapMethods("/blob/fs/{storeId}", ["PUT", "GET"], HandleAsync);
    }

    private static async Task HandleAsync(HttpContext c, string storeId, IEnumerable<IFileSystemStoreSource> sources)
    {
        // Ticket responses must never be cached by proxies or browsers.
        c.Response.Headers.CacheControl = "no-store";
        var store = sources.Select(s => s.Find(storeId)).FirstOrDefault(s => s is not null);
        var authorization = c.Request.Headers.Authorization.ToString();
        var token = authorization.StartsWith(AuthorizationScheme + " ", StringComparison.Ordinal) ? authorization[(AuthorizationScheme.Length + 1)..] : null;
        var grant = store?.VerifyTicket(token);
        if (store is null || grant is null || grant.IsUpload != HttpMethods.IsPut(c.Request.Method) || store.Time.GetUtcNow() >= grant.ExpiresAt)
        {
            // Unknown store, forged/altered token, wrong method or expired: all look the same to the caller.
            c.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (grant.IsUpload)
        {
            await UploadAsync(c, store, grant).ConfigureAwait(false);
        }
        else
        {
            await DownloadAsync(c, store, grant).ConfigureAwait(false);
        }
    }

    private static async Task UploadAsync(HttpContext c, FileSystemBlobStore store, TicketGrant g)
    {
        if (c.Request.ContentLength is { } declared && declared != g.Length)
        {
            c.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (c.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = g.Length + 1;
        }

        string? problem;
        try
        {
            problem = await store.StoreAsync(g.Key, c.Request.Body, g.Length, g.Checksum!, c.RequestAborted).ConfigureAwait(false);
        }
        catch (BadHttpRequestException)
        {
            problem = "Request body exceeds the ticket's length.";
        }
        catch (BlobBusyException)
        {
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = "1";
            return;
        }

        c.Response.StatusCode = problem is null ? StatusCodes.Status201Created : StatusCodes.Status400BadRequest;
    }

    private static async Task DownloadAsync(HttpContext c, FileSystemBlobStore store, TicketGrant g)
    {
        Stream body;
        try
        {
            body = await store.OpenReadAsync(g.Key, g.Range, c.RequestAborted).ConfigureAwait(false);
        }
        catch (BlobNotFoundException)
        {
            c.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        catch (BlobRangeException)
        {
            c.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return;
        }

        await using (body.ConfigureAwait(false))
        {
            c.Response.ContentType = "application/octet-stream";
            if (g.Range is { } r)
            {
                var total = (await store.HeadAsync(g.Key, c.RequestAborted).ConfigureAwait(false))?.Length;
                c.Response.StatusCode = StatusCodes.Status206PartialContent;
                c.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {r.Offset}-{r.Last}/{(total is { } t ? t.ToString(CultureInfo.InvariantCulture) : "*")}");
                c.Response.ContentLength = r.Length;
            }
            else
            {
                c.Response.StatusCode = StatusCodes.Status200OK;
                c.Response.ContentLength = body.Length;
            }

            await body.CopyToAsync(c.Response.Body, 1 << 20, c.RequestAborted).ConfigureAwait(false);
        }
    }
}
