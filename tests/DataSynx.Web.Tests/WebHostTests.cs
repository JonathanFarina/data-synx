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
        File.WriteAllText(Path.Combine(_root, "verify.html"), "<!doctype html><title>verify</title>");
        File.WriteAllText(Path.Combine(_root, "app", "viewer.js"), "export {};");
        File.WriteAllText(Path.Combine(_root, "sw.js"), "void 0;");
        WriteManifest(_root);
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

    /// <summary>asset-hashes.json for a web root, as the build writes it (hashed here independently of the host).</summary>
    private static void WriteManifest(string root)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "asset-hashes.json")
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), f => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));
        File.WriteAllText(Path.Combine(root, "asset-hashes.json"), System.Text.Json.JsonSerializer.Serialize(new { algorithm = "sha256", files }));
    }

    [Fact]
    public void The_host_serves_only_the_builds_files_as_listed_with_their_hashes()
    {
        var root = Path.Combine(Path.GetTempPath(), "dsx-assets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "app"));
        try
        {
            File.WriteAllText(Path.Combine(root, "link.html"), "<!doctype html>");
            File.WriteAllText(Path.Combine(root, "app", "viewer.js"), "export {};");
            Assert.Contains("no asset-hashes.json", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
            WriteManifest(root);
            Assert.Equal(["app/viewer.js", "link.html"], WebSite.VerifyAssets(root).Keys.Order(StringComparer.Ordinal));

            // A file changed after the build, a file added, and a listed file gone: each stops the host.
            File.AppendAllText(Path.Combine(root, "app", "viewer.js"), "alert(1);");
            Assert.Contains("app/viewer.js doesn't match", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
            WriteManifest(root);
            File.WriteAllText(Path.Combine(root, "app", "extra.js"), "alert(2);");
            Assert.Contains("app/extra.js is in the web root but not in", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
            File.Delete(Path.Combine(root, "app", "extra.js"));
            File.Delete(Path.Combine(root, "link.html"));
            Assert.Contains("link.html is in asset-hashes.json but not in the web root", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(root, "asset-hashes.json"), "{\"algorithm\":\"md5\",\"files\":{}}");
            Assert.Contains("can't be read", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(root, "asset-hashes.json"), "{\"algorithm\":\"sha256\",\"files\":{\"../outside.txt\":\"00\"}}");
            Assert.Contains("not in the web root", Assert.Throws<InvalidOperationException>(() => WebSite.VerifyAssets(root)).Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Over_https_browsers_are_told_to_stay_on_https_and_other_sites_cant_embed_its_files()
    {
        using var plain = _factory.CreateClient();
        using var secure = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var overHttp = await plain.GetAsync(new Uri("/app/viewer.js", UriKind.Relative), Ct);
        using var overHttps = await secure.GetAsync(new Uri("/app/viewer.js", UriKind.Relative), Ct);
        Assert.False(overHttp.Headers.Contains("Strict-Transport-Security"));
        Assert.Equal("max-age=31536000; includeSubDomains", string.Join(",", overHttps.Headers.GetValues("Strict-Transport-Security")));
        Assert.Equal("same-origin", string.Join(",", overHttps.Headers.GetValues("Cross-Origin-Resource-Policy")));
        using var manifest = await secure.GetAsync(new Uri("/asset-hashes.json", UriKind.Relative), Ct);
        Assert.Equal(("no-cache", true), (manifest.Headers.CacheControl?.ToString(), (await manifest.Content.ReadAsStringAsync(Ct)).Contains("\"app/viewer.js\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_host_whose_files_changed_after_the_build_refuses_to_start()
    {
        File.AppendAllText(Path.Combine(_root, "sw.js"), "/* changed */");
        Assert.Throws<InvalidOperationException>(() => _factory.CreateClient());
        await Task.CompletedTask;
    }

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

    [Fact]
    public async Task The_email_verification_link_opens_a_page_that_may_call_only_the_api()
    {
        // The email's link (F-7.5): {App:PublicBaseUrl}/verify-email#<token>. The fragment never arrives, so one page serves all.
        using var client = _factory.CreateClient();
        using var page = await client.GetAsync(new Uri("/verify-email", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<title>verify</title>", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        var csp = string.Join(";", page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("connect-src 'self' https://api.example.com", csp, StringComparison.Ordinal); // where it posts the token
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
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
