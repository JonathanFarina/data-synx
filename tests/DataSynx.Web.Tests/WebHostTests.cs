using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace DataSynx.Web.Tests;

/// <summary>The web host (F-7.2): the link page, its configuration and the headers every response carries.</summary>
public sealed class WebHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsx-web-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public WebHostTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        File.WriteAllText(Path.Combine(_root, "link.html"), "<!doctype html><title>link</title>");
        File.WriteAllText(Path.Combine(_root, "admin.html"), "<!doctype html><title>admin</title>");
        File.WriteAllText(Path.Combine(_root, "app", "viewer.js"), "export {};");
        File.WriteAllText(Path.Combine(_root, "sw.js"), "void 0;");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(w =>
        {
            w.UseWebRoot(_root);
            w.UseSetting("Web:ApiUrl", "https://api.example.com/");
            w.UseSetting("Web:StorageOrigins:0", "https://bucket.s3.example.com");
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_link_url_serves_the_same_page_with_a_strict_policy()
    {
        using var client = _factory.CreateClient();
        using var page = await client.GetAsync(new Uri("/l/018f2c1e-0000-7000-8000-000000000001", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<title>link</title>", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var csp = string.Join(";", page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self' 'wasm-unsafe-eval';", csp, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self' https://api.example.com https://bucket.s3.example.com;", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());

        // Not a link ID: not the page.
        using var other = await client.GetAsync(new Uri("/l/not-a-link", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task The_page_learns_the_api_from_config_and_the_worker_is_never_cached_long()
    {
        using var client = _factory.CreateClient();
        Assert.Equal("{\"api\":\"https://api.example.com\"}", await client.GetStringAsync(new Uri("/config.json", UriKind.Relative), Ct));
        using var sw = await client.GetAsync(new Uri("/sw.js", UriKind.Relative), Ct);
        Assert.Equal("no-cache", sw.Headers.CacheControl?.ToString());
        using var js = await client.GetAsync(new Uri("/app/viewer.js", UriKind.Relative), Ct);
        Assert.Contains("Content-Security-Policy", js.Headers.Select(h => h.Key));
    }

    [Fact]
    public async Task The_admin_console_is_one_page_never_cached_under_the_same_policy()
    {
        using var client = _factory.CreateClient();
        using var page = await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<title>admin</title>", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
        var csp = string.Join(";", page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://api.example.com")]
    [InlineData("not a url")]
    public void The_api_must_be_https(string? url)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Web:ApiUrl"] = url }).Build();
        Assert.Throws<InvalidOperationException>(() => WebSite.ApiOrigin(config));
    }
}
