using DataSynx.Data.Admin;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Testing;
using Grpc.Core;
using AdminEmpty = DataSynx.Protocol.Admin.V1.Empty;

namespace DataSynx.Api.Tests;

/// <summary>Abuse reports on public links (F-7.4): anyone with the link reports it; operators take it down or dismiss.</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Anyone_can_report_a_link_and_operators_take_it_down_or_dismiss_the_reports()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("report-owner@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var (bad, badSecret, badRecord) = NewLink(folder, folder: true);
        var (fine, _, _) = NewLink(folder, folder: true);
        await Links.CreateLinkAsync(bad, ownerAuth, cancellationToken: Ct);
        await Links.CreateLinkAsync(fine, ownerAuth, cancellationToken: Ct);
        var badId = new Guid(bad.LinkId.Span, bigEndian: true);

        // Reports are anonymous, need a reason, keep details short, and only name links that exist.
        await Links.ReportLinkAsync(new ReportLinkRequest { LinkId = bad.LinkId, Reason = LinkReportReason.Phishing, Details = "  asks for bank logins  " }, Anonymous("203.0.113.5"), cancellationToken: Ct);
        await Links.ReportLinkAsync(new ReportLinkRequest { LinkId = bad.LinkId, Reason = LinkReportReason.Malware }, Anonymous("203.0.113.6"), cancellationToken: Ct);
        await Links.ReportLinkAsync(new ReportLinkRequest { LinkId = fine.LinkId, Reason = LinkReportReason.Other, Details = "I don't like it" }, Anonymous(), cancellationToken: Ct);
        foreach (var (request, code) in new[]
        {
            (new ReportLinkRequest { LinkId = bad.LinkId }, StatusCode.InvalidArgument),
            (new ReportLinkRequest { LinkId = bad.LinkId, Reason = (LinkReportReason)9 }, StatusCode.InvalidArgument),
            (new ReportLinkRequest { LinkId = bad.LinkId, Reason = LinkReportReason.Other, Details = new string('x', 1001) }, StatusCode.InvalidArgument),
            (new ReportLinkRequest { LinkId = IdOf(Guid.CreateVersion7()), Reason = LinkReportReason.Other }, StatusCode.NotFound),
            (new ReportLinkRequest { LinkId = Google.Protobuf.ByteString.CopyFrom(new byte[3]), Reason = LinkReportReason.Other }, StatusCode.InvalidArgument),
        })
        {
            Assert.Equal(code, await Status(() => Links.ReportLinkAsync(request, Anonymous(), cancellationToken: Ct).ResponseAsync));
        }

        // Support reads the queue (newest first, with the reporter's network and whether the link still opens).
        var support = await NewAdminAsync(AdminRole.Support);
        var queue = await Admin.ListLinkReportsAsync(new ListLinkReportsRequest(), AdminBearer(support.Session), cancellationToken: Ct);
        Assert.Equal(3, queue.Reports.Count);
        var first = queue.Reports.Single(r => r.Reason == (uint)LinkReportReason.Phishing);
        Assert.Equal(("asks for bank logins", "203.0.113.0/24", true, 0L), (first.Details, first.Network, first.LinkLive, first.ResolvedUnixSeconds));
        Assert.True(queue.Reports[0].ReportId > queue.Reports[1].ReportId);
        var page = await Admin.ListLinkReportsAsync(new ListLinkReportsRequest { PageSize = 2 }, AdminBearer(support.Session), cancellationToken: Ct);
        Assert.Equal(2, page.Reports.Count);
        Assert.Single((await Admin.ListLinkReportsAsync(new ListLinkReportsRequest { PageToken = page.NextPageToken }, AdminBearer(support.Session), cancellationToken: Ct)).Reports);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() =>
            Admin.ResolveLinkReportsAsync(new ResolveLinkReportsRequest { LinkId = bad.LinkId, TakeDown = true, Reason = "phishing" }, AdminBearer(support.Session), cancellationToken: Ct).ResponseAsync));

        // An operator takes the reported link down: it stops opening and both its reports are resolved.
        var operatorAdmin = await NewAdminAsync(AdminRole.Operator);
        var op = AdminBearer(operatorAdmin.Session);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.ResolveLinkReportsAsync(new ResolveLinkReportsRequest { LinkId = bad.LinkId, TakeDown = true }, op, cancellationToken: Ct).ResponseAsync));
        await Admin.ResolveLinkReportsAsync(new ResolveLinkReportsRequest { LinkId = bad.LinkId, TakeDown = true, Reason = "phishing kit" }, op, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(badId, AuthOf(badSecret, badRecord))));
        Assert.Equal(2L, await Count("SELECT count(*) FROM link_reports WHERE link_id = @l AND resolution = 1 AND resolved_by = @a", ("l", badId), ("a", operatorAdmin.Id)));

        // The other is dismissed; dismissing again finds nothing open. The open queue is empty; the full history isn't.
        await Admin.ResolveLinkReportsAsync(new ResolveLinkReportsRequest { LinkId = fine.LinkId, Reason = "not abuse" }, op, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.ResolveLinkReportsAsync(new ResolveLinkReportsRequest { LinkId = fine.LinkId, Reason = "again" }, op, cancellationToken: Ct).ResponseAsync));
        Assert.Empty((await Admin.ListLinkReportsAsync(new ListLinkReportsRequest(), op, cancellationToken: Ct)).Reports);
        var all = await Admin.ListLinkReportsAsync(new ListLinkReportsRequest { IncludeResolved = true }, op, cancellationToken: Ct);
        Assert.Equal([1u, 1u, 2u], all.Reports.Select(r => r.Resolution).Order());
        Assert.False(all.Reports.First(r => r.Resolution == 1).LinkLive);
        Assert.Equal((1L, 1L), (await AuditCount("links.reports.takedown"), await AuditCount("links.reports.dismiss")));

        // A plain takedown resolves open reports too; reports are rate-limited per network.
        var (third, _, _) = NewLink(folder, folder: true);
        await Links.CreateLinkAsync(third, ownerAuth, cancellationToken: Ct);
        await Links.ReportLinkAsync(new ReportLinkRequest { LinkId = third.LinkId, Reason = LinkReportReason.Illegal }, Anonymous(), cancellationToken: Ct);
        await Admin.TakedownLinkAsync(new TakedownLinkRequest { LinkId = third.LinkId, Reason = "illegal" }, op, cancellationToken: Ct);
        Assert.Equal(1L, await Count("SELECT count(*) FROM link_reports WHERE link_id = @l AND resolution = 1", ("l", new Guid(third.LinkId.Span, bigEndian: true))));
        await using var limited = Abuse();
        for (var i = 0; i < 10; i++)
        {
            await limited.Links.ReportLinkAsync(new ReportLinkRequest { LinkId = fine.LinkId, Reason = LinkReportReason.Other }, Anonymous("198.51.100.77"), cancellationToken: Ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, await Status(() => limited.Links.ReportLinkAsync(new ReportLinkRequest { LinkId = fine.LinkId, Reason = LinkReportReason.Other }, Anonymous("198.51.100.77"), cancellationToken: Ct).ResponseAsync));
        _ = new AdminEmpty();
    }
}
