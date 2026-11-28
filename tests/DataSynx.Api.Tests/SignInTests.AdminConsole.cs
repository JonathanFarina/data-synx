extern alias agent;
extern alias web;

using System.Diagnostics;
using agent::DataSynx.Agent.Session;
using System.Net;
using System.Net.Sockets;
using DataSynx.Data.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DataSynx.Api.Tests;

/// <summary>
/// The admin console (F-7.3) in a real browser: the real API and the real web host, each on a loopback port, and
/// web/test/admin-e2e.ts clicking through every page. Then the server is checked for what the clicks changed. Needs the
/// built pages and Playwright (scripts/check.sh builds the pages first and sets DSX_PLAYWRIGHT where it's installed).
/// </summary>
public sealed partial class SignInTests
{
    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "DataSynx.slnx")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("The repository root wasn't found.");
    }

    [Fact]
    public async Task The_admin_console_works_page_by_page_in_a_browser_against_the_real_api()
    {
        var repo = RepoRoot();
        var script = Path.Combine(repo, "web", "dist", "test", "admin-e2e.mjs");
        var wwwroot = Path.Combine(repo, "src", "DataSynx.Web", "wwwroot");
        var playwright = Environment.GetEnvironmentVariable("DSX_PLAYWRIGHT");
        if (string.IsNullOrEmpty(playwright) || !File.Exists(script) || !File.Exists(Path.Combine(wwwroot, "admin.html")))
        {
            Assert.Skip("Needs the built web pages (npm test in web/) and Playwright (DSX_PLAYWRIGHT).");
        }

        await AddFileSystemStoreAsync("fs-console");
        var (user, userAuth, userRoot) = await NamespaceUserAsync("console-user@example.com");
        var reported = NewLink(await DataSynx.Testing.TestNamespace.AddFolderAsync(_db.DataSource, user.AccountId, userRoot), folder: true).Request;
        await Links.CreateLinkAsync(reported, userAuth, cancellationToken: Ct);
        await Links.ReportLinkAsync(new DataSynx.Protocol.Sharing.V1.ReportLinkRequest { LinkId = reported.LinkId, Reason = DataSynx.Protocol.Sharing.V1.LinkReportReason.Phishing, Details = "asks for bank logins" }, Anonymous(), cancellationToken: Ct);
        var (leaving, leavingAuth, _) = await NamespaceUserAsync("console-leaving@example.com");
        await DeleteAsync(leavingAuth, leaving); // asked to delete their account (F-3.9)
        var created = await AdminProvisioning.CreateAsync(_db.DataSource, "console-owner@example.com", "Console Owner", AdminRole.Owner, null, _time, Ct);

        var (apiPort, webPort) = (FreePort(), FreePort());
        var (apiUrl, webUrl) = ($"http://127.0.0.1:{apiPort}", $"http://127.0.0.1:{webPort}");
        using var api = Factory(new Dictionary<string, string?> { ["Web:Origins:0"] = webUrl });
        api.UseKestrel(k => k.Listen(IPAddress.Loopback, apiPort, l => l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2));
        api.StartServer();
        using var site = new WebApplicationFactory<web::Program>().WithWebHostBuilder(w =>
        {
            w.UseWebRoot(wwwroot);
            w.UseSetting("Web:ApiUrl", apiUrl);
        });
        site.UseKestrel(k => k.Listen(IPAddress.Loopback, webPort));
        site.StartServer();

        using var node = Process.Start(new ProcessStartInfo("node", [script, webUrl, created.Token, "console-user@example.com", "chromium", "console-leaving@example.com"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DSX_PLAYWRIGHT"] = playwright },
        })!;
        var output = node.StandardOutput.ReadToEndAsync(Ct);
        var errors = node.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        await node.WaitForExitAsync(timeout.Token);
        Assert.True(node.ExitCode == 0, $"admin-e2e failed:\n{await output}\n{await errors}");

        // What the clicks did, as the server has it.
        Assert.Equal(200_000_000_000L, await Count("SELECT quota_bytes_override FROM accounts WHERE id = @a", ("a", user.AccountId)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM accounts WHERE id = @a AND tier_id = 'console-pro' AND suspended_at IS NULL", ("a", user.AccountId)));
        Assert.Equal(1_000_000_000_000L, await Count("SELECT quota_bytes FROM tiers WHERE id = 'console-pro'"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM storage_profiles WHERE id = 'console-profile'"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admins WHERE email_normalized = 'console-support@example.com'"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM links WHERE link_id = @l AND taken_down_at IS NOT NULL", ("l", new Guid(reported.LinkId.Span, bigEndian: true))));
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE id = @a AND deletion_requested_at IS NOT NULL", ("a", leaving.AccountId)));
        foreach (var action in new[] { "links.reports.takedown", "users.suspend", "users.unsuspend", "users.set_quota", "stores.probe", "admins.create", "users.cancel_deletion" })
        {
            Assert.True(await AuditCount(action) >= 1, $"no {action} in the audit trail");
        }
    }

    [Fact]
    public async Task The_emailed_verification_link_confirms_the_address_in_a_browser()
    {
        // F-7.5: the link opens the web host's page, which posts the token to the API cross-origin.
        var repo = RepoRoot();
        var script = Path.Combine(repo, "web", "dist", "test", "verify-e2e.mjs");
        var wwwroot = Path.Combine(repo, "src", "DataSynx.Web", "wwwroot");
        var playwright = Environment.GetEnvironmentVariable("DSX_PLAYWRIGHT");
        if (string.IsNullOrEmpty(playwright) || !File.Exists(script) || !File.Exists(Path.Combine(wwwroot, "verify.html")))
        {
            Assert.Skip("Needs the built web pages (npm test in web/) and Playwright (DSX_PLAYWRIGHT).");
        }

        await AgentSignUp.SignUpAsync(Client, "verify-page@example.com", "a long enough passphrase", DataSynx.Core.Crypto.Argon2idParameters.Minimum, Ct);
        string body;
        await using (var outbox = _db.DataSource.CreateCommand("SELECT text_body FROM email_outbox ORDER BY id DESC LIMIT 1"))
        {
            body = (string)(await outbox.ExecuteScalarAsync(Ct))!;
        }

        var token = System.Text.RegularExpressions.Regex.Match(body, @"/verify-email#([A-Za-z0-9_-]{43})").Groups[1].Value;
        Assert.NotEmpty(token);
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE email_normalized = 'verify-page@example.com' AND email_verified_at IS NOT NULL"));

        var (apiPort, webPort) = (FreePort(), FreePort());
        var (apiUrl, webUrl) = ($"http://127.0.0.1:{apiPort}", $"http://127.0.0.1:{webPort}");
        using var api = Factory(new Dictionary<string, string?> { ["Web:Origins:0"] = webUrl });
        api.UseKestrel(k => k.Listen(IPAddress.Loopback, apiPort, l => l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2));
        api.StartServer();
        using var site = new WebApplicationFactory<web::Program>().WithWebHostBuilder(w =>
        {
            w.UseWebRoot(wwwroot);
            w.UseSetting("Web:ApiUrl", apiUrl);
        });
        site.UseKestrel(k => k.Listen(IPAddress.Loopback, webPort));
        site.StartServer();

        using var node = Process.Start(new ProcessStartInfo("node", [script, $"{webUrl}/verify-email#{token}", "chromium"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DSX_PLAYWRIGHT"] = playwright },
        })!;
        var output = node.StandardOutput.ReadToEndAsync(Ct);
        var errors = node.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        await node.WaitForExitAsync(timeout.Token);
        Assert.True(node.ExitCode == 0, $"verify-e2e failed:\n{await output}\n{await errors}");

        Assert.Equal(1L, await Count("SELECT count(*) FROM accounts WHERE email_normalized = 'verify-page@example.com' AND email_verified_at IS NOT NULL"));
    }
}
