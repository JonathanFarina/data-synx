extern alias agent;

using DataSynx.Keys;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Secrets;
using Google.Protobuf;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>Public links made from the app through the background agent, against the real API (F-8.7).</summary>
public sealed partial class SignInTests
{
    private static async Task WaitForUploadAsync(AgentV1.AgentService.AgentServiceClient c, string name)
    {
        for (var i = 0; !(await c.ListActivityAsync(new AgentV1.ListActivityRequest(), cancellationToken: Ct)).Activity
            .Any(x => x.Kind == AgentV1.ActivityKind.Uploaded && x.Path.EndsWith(name, StringComparison.Ordinal)); i++)
        {
            Assert.True(i < 300, $"{name} never uploaded.");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Opens a link's URL the way the web viewer does: the secret from the fragment, the password if it has one.</summary>
    private async Task<(bool Folder, string Name)> OpenUrlAsync(string url, string? password = null)
    {
        var uri = new Uri(url);
        Assert.Equal("https://datasynx.test", uri.GetLeftPart(UriPartial.Authority)); // App:PublicBaseUrl, the web host
        var linkId = Guid.Parse(uri.AbsolutePath["/l/".Length..]);
        using var secret = LinkSecret.FromFragment(uri.Fragment);
        var info = await Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = IdOf(linkId) }, Anonymous(), cancellationToken: Ct);
        var kdf = info.Password is { } p ? new DataSynx.Core.Crypto.Argon2idParameters((int)p.MemoryKib, (int)p.Iterations) : null;
        using var access = PublicLinks.Derive(secret, linkId, password, info.Password?.Salt.ToByteArray(), kdf);
        var opened = await OpenAsync(linkId, access.Auth.ToArray());
        return PublicLinks.OpenMetadata(access, linkId, new Guid(opened.Node.NodeId.Span, bigEndian: true), opened.SealedMetadata.Span);
    }

    [Fact]
    public async Task Links_made_from_the_app_open_on_the_web_host_and_end_when_revoked_or_signed_out()
    {
        var a = await SyncAccountAsync("links-app@example.com");
        var secrets = new InMemorySecretStore();
        await using var d = await StartDaemonAsync(secrets: secrets);
        var c = d.Client;
        await c.SignInAsync(new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = a.Email, Password = Password }, cancellationToken: Ct);
        var folder = Path.Combine(Path.GetTempPath(), "dsx-links-" + Guid.NewGuid().ToString("N")[..8]);
        _cleanupDirectories.Add(folder);
        await c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder }, cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is not null ? "ok" : null);
        await c.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control?.Links is not null ? "ok" : null);
        Directory.CreateDirectory(Path.Combine(folder, "Photos"));
        File.WriteAllText(Path.Combine(folder, "Photos", "beach.jpg"), "sand");
        File.WriteAllText(Path.Combine(folder, "Report.pdf"), "numbers");
        await WaitForUploadAsync(c, "beach.jpg");
        await WaitForUploadAsync(c, "Report.pdf");

        // Refused: nothing chosen, a short password, an expiry in the past, something not synced.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "" }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "Report.pdf", Password = "short" }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "Report.pdf", ExpiresUnixSeconds = Now - 60 }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "nowhere.txt" }, cancellationToken: Ct).ResponseAsync));

        // A folder link with a password, a file link without; both open on the web host with their names.
        var photos = await c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "Photos", Password = "open sesame", DownloadOnly = true }, cancellationToken: Ct);
        var report = await c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "Report.pdf", ExpiresUnixSeconds = Now + 86_400 }, cancellationToken: Ct);
        Assert.Equal((true, "Photos"), await OpenUrlAsync(photos.Url, "open sesame"));
        Assert.Equal((false, "Report.pdf"), await OpenUrlAsync(report.Url));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenUrlAsync(photos.Url, "wrong password"))); // looks like no link at all

        var listed = (await c.ListLinksAsync(new AgentV1.ListLinksRequest(), cancellationToken: Ct)).Links;
        Assert.Equal([report.LinkId, photos.LinkId], listed.Select(l => l.LinkId)); // newest first
        Assert.Equal(("Report.pdf", false, report.Url, false, AgentV1.LinkStatus.Active, 1UL), (listed[0].Path, listed[0].Folder, listed[0].Url, listed[0].PasswordProtected, listed[0].Status, listed[0].Opens));
        Assert.Equal(("Photos", true, photos.Url, true, true), (listed[1].Path, listed[1].Folder, listed[1].Url, listed[1].PasswordProtected, listed[1].DownloadOnly));
        Assert.NotEmpty((await c.GetLinkAccessLogAsync(new AgentV1.GetLinkAccessLogRequest { LinkId = report.LinkId }, cancellationToken: Ct)).Entries);

        // Changed: no longer download-only, never expires; the address stays the same.
        await c.UpdateLinkAsync(new AgentV1.UpdateLinkRequest { LinkId = photos.LinkId, DownloadOnly = false }, cancellationToken: Ct);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.UpdateLinkAsync(new AgentV1.UpdateLinkRequest { LinkId = photos.LinkId, ExpiresUnixSeconds = Now - 1 }, cancellationToken: Ct).ResponseAsync));
        var updated = (await c.ListLinksAsync(new AgentV1.ListLinksRequest(), cancellationToken: Ct)).Links.Single(l => l.LinkId == photos.LinkId);
        Assert.Equal((false, photos.Url), (updated.DownloadOnly, updated.Url));

        // Revoked: it stops opening at once, and its secret leaves this device.
        await c.RevokeLinkAsync(new AgentV1.RevokeLinkRequest { LinkId = report.LinkId }, cancellationToken: Ct);
        Assert.Null(secrets.Read($"link-{new Guid(report.LinkId.Span, bigEndian: true):N}"));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenUrlAsync(report.Url)));
        var revoked = (await c.ListLinksAsync(new AgentV1.ListLinksRequest(), cancellationToken: Ct)).Links.Single(l => l.LinkId == report.LinkId);
        Assert.Equal((AgentV1.LinkStatus.Revoked, string.Empty), (revoked.Status, revoked.Url));

        // Revoked from another device: this one forgets its secret when it next lists the links.
        var other = await c.CreateLinkAsync(new AgentV1.CreateLinkRequest { Path = "Report.pdf" }, cancellationToken: Ct);
        var otherSecret = $"link-{new Guid(other.LinkId.Span, bigEndian: true):N}";
        Assert.NotNull(secrets.Read(otherSecret));
        var elsewhere = (await LoginAsync(a, NewDevice())).Session;
        await Links.RevokeLinkAsync(new RevokeLinkRequest { LinkId = other.LinkId }, Bearer(elsewhere.AccessToken), cancellationToken: Ct);
        var seen = (await c.ListLinksAsync(new AgentV1.ListLinksRequest(), cancellationToken: Ct)).Links.Single(l => l.LinkId == other.LinkId);
        Assert.Equal((AgentV1.LinkStatus.Revoked, string.Empty), (seen.Status, seen.Url));
        Assert.Null(secrets.Read(otherSecret));

        // Signing out removes the other link's secret too (the link itself keeps working for whoever has its URL).
        var photosSecret = $"link-{new Guid(photos.LinkId.Span, bigEndian: true):N}";
        Assert.NotNull(secrets.Read(photosSecret));
        await c.SignOutAsync(new AgentV1.SignOutRequest(), cancellationToken: Ct);
        Assert.Null(secrets.Read(photosSecret));
        Assert.Equal((true, "Photos"), await OpenUrlAsync(photos.Url, "open sesame"));
    }

    [Fact]
    public async Task The_app_is_put_in_the_linux_menus_and_handles_datasynx_links_even_signed_out()
    {
        await using var d = await StartDaemonAsync();
        var r = await d.Client.RegisterAppAsync(new AgentV1.RegisterAppRequest { AppPath = "/opt/datasynx/DataSynx.Desktop", IconPath = "/opt/datasynx/datasynx.png" }, cancellationToken: Ct);
        var entry = Path.Combine(d.Data, "home", ".local", "share", "applications", "com.datasynx.app.desktop");
        var mime = Path.Combine(d.Data, "home", ".config", "mimeapps.list");
        if (!OperatingSystem.IsLinux())
        {
            Assert.Equal((false, false), (r.Registered, r.Changed)); // macOS: the bundle registers the scheme
            Assert.False(File.Exists(entry));
            return;
        }

        Assert.Equal((true, true), (r.Registered, r.Changed));
        Assert.Contains("Exec=\"/opt/datasynx/DataSynx.Desktop\" %u", File.ReadAllText(entry), StringComparison.Ordinal);
        Assert.Contains("x-scheme-handler/datasynx=com.datasynx.app.desktop;", File.ReadAllText(mime), StringComparison.Ordinal);
        Assert.False((await d.Client.RegisterAppAsync(new AgentV1.RegisterAppRequest { AppPath = "/opt/datasynx/DataSynx.Desktop", IconPath = "/opt/datasynx/datasynx.png" }, cancellationToken: Ct)).Changed);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => d.Client.RegisterAppAsync(new AgentV1.RegisterAppRequest { AppPath = "relative/app" }, cancellationToken: Ct).ResponseAsync));
    }
}
