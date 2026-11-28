using System.Globalization;
using System.Net;
using System.Text;

namespace DataSynx.Mail;

/// <summary>The brand in HTML email: the app icon, embedded in the message (never loaded from a server).</summary>
public static class MailBrand
{
    /// <summary>The icon's content ID: HTML refers to it as <c>cid:datasynx-icon@datasynx</c>.</summary>
    public const string IconContentId = "datasynx-icon@datasynx";

    /// <summary>The icon (PNG, 128×128).</summary>
    public static byte[] IconPng()
    {
        using var stream = typeof(MailBrand).Assembly.GetManifestResourceStream("DataSynx.Mail.datasynx-icon.png")
            ?? throw new InvalidOperationException("The DataSynx icon isn't embedded in DataSynx.Mail.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}

/// <summary>
/// The account deletion emails (F-3.9, D-69), as approved in the mockup: a coloured panel saying what happened and when,
/// then a few short lines. Each has a plain-text body too. The server can't read file or folder names, so none appear;
/// dates are in UTC, the only time zone the server knows.
/// </summary>
public sealed class AccountDeletionEmails(Uri? publicBaseUrl)
{
    private static readonly CultureInfo English = CultureInfo.InvariantCulture;

    private string Host => (publicBaseUrl ?? throw new InvalidOperationException("App:PublicBaseUrl is required to send email.")).Host;

    /// <summary>To the account, when it asks to be deleted.</summary>
    public EmailMessage Requested(string to, DateTimeOffset requestedAt, DateTimeOffset deletesAt) => new(
        to,
        $"Your DataSynx account will be deleted on {Day(deletesAt)}",
        $"""
        You asked to delete your DataSynx account on {Day(requestedAt)} at {requestedAt.UtcDateTime.ToString("HH:mm", English)} UTC.

        We've signed you out on every device and paused your shares and links. On {Weekday(deletesAt)} {Day(deletesAt)} your files in DataSynx are deleted for good.

        To keep your account, open DataSynx and sign in before then, and choose Keep My Account.

        Files already on your computers aren't touched.

        Didn't ask for this? Sign in, choose Keep My Account, then change your password.
        """,
        Page(
            Panel(Amber, Calendar(deletesAt, "#e08a00"), "7 days to change your mind", "Your account is set to be deleted"),
            [
                $"You asked to delete your DataSynx account on {Day(requestedAt)} at {requestedAt.UtcDateTime.ToString("HH:mm", English)} UTC.",
                $"We've signed you out everywhere and paused your shares and links. On {Weekday(deletesAt)} {Day(deletesAt)} your files in DataSynx are deleted for good.",
                "Files already on your computers aren't touched.",
            ],
            Action("Open DataSynx and sign in to keep your account", "#2a5bd7"),
            "Didn't ask for this? Sign in, choose <strong>Keep My Account</strong>, then change your password.",
            "About your account; you can't unsubscribe."));

    /// <summary>To someone the account shared with: what it shared with them stops being shared when the account goes.</summary>
    public EmailMessage SharedWithYouGoing(string to, string ownerEmail, DateTimeOffset deletesAt) => new(
        to,
        $"What {ownerEmail} shared with you stops being shared on {Day(deletesAt)}",
        $"""
        {ownerEmail} is deleting their DataSynx account. Until {Weekday(deletesAt)} {Day(deletesAt)}, what they shared with you stays on your computer but doesn't sync.

        On {Day(deletesAt)} it's removed from your DataSynx folder. Copy anything you want to keep into your own folders before then.

        If {ownerEmail} keeps their account, it carries on as before and we'll tell you.
        """,
        Page(
            Panel(Blue, Avatar(ownerEmail), "A shared folder is going away", $"{Html(ownerEmail)} is deleting their account"),
            [
                $"Until {Weekday(deletesAt)} {Day(deletesAt)}, what {Html(ownerEmail)} shared with you stays on your computer but doesn't sync.",
                $"On {Day(deletesAt)} it's removed from your DataSynx folder. <strong>Copy anything you want to keep</strong> into your own folders before then.",
            ],
            null,
            $"If {Html(ownerEmail)} keeps their account, it carries on as before and we'll tell you.",
            "About something shared with you."));

    /// <summary>To the account, a day before it's deleted.</summary>
    public EmailMessage Reminder(string to, DateTimeOffset deletesAt) => new(
        to,
        "Your DataSynx account will be deleted tomorrow",
        $"""
        Your DataSynx account and your files in it are deleted on {Weekday(deletesAt)} {Day(deletesAt)}. After that they can't be recovered.

        To keep your account, open DataSynx and sign in today, and choose Keep My Account.

        Still want it gone? There's nothing to do.
        """,
        Page(
            Panel(Red, Countdown(), "Last chance", $"Deleted tomorrow, {Weekday(deletesAt)} {Day(deletesAt)}"),
            [
                "After tomorrow your account and the files in it <strong>can't be recovered</strong>.",
                "To keep it, open DataSynx and sign in today, and choose Keep My Account.",
            ],
            Action("Open DataSynx and sign in to keep your account", "#c4271c"),
            "Still want it gone? There's nothing to do.",
            "About your account; you can't unsubscribe."));

    /// <summary>To the address the account had, once nothing of it is left.</summary>
    public EmailMessage Deleted(string to) => new(
        to,
        "Your DataSynx account has been deleted",
        $"""
        Your DataSynx account and the files in it have been deleted from {Host}, and your shares and links have ended.

        Files on your computers are still there; you can remove the DataSynx app.

        You're welcome back any time: sign up again with this address as a new account.
        """,
        Page(
            Panel(Dark, Tick("rgba(255,255,255,.14)"), "Done", "Your account is gone"),
            [
                $"Your account and its files have been deleted from {Html(Host)}, and your shares and links have ended.",
                "Files on your computers are still there; you can remove the DataSynx app.",
                "You're welcome back any time: sign up again with this address as a new account.",
            ],
            null,
            null,
            "The last email about this account."));

    /// <summary>To the account, when it's kept (by its owner signing in, or an administrator at their request).</summary>
    public EmailMessage Kept(string to) => new(
        to,
        "Welcome back: your DataSynx account is staying",
        """
        You cancelled the deletion of your DataSynx account. Your files, shares and links are back as they were.

        Sign in again on your other devices.
        """,
        Page(
            Panel(Green, Tick("#1f8a43"), "Welcome back", "Your account is staying"),
            ["The deletion is cancelled. Your files, shares and links are back as they were.", "Sign in again on your other devices."],
            null,
            null,
            "About your account; you can't unsubscribe."));

    /// <summary>To someone the account shared with, when it's kept after all.</summary>
    public EmailMessage SharedWithYouStaying(string to, string ownerEmail) => new(
        to,
        $"What {ownerEmail} shared with you is staying",
        $"""
        {ownerEmail} kept their DataSynx account, so what they shared with you carries on as before and syncs again.
        """,
        Page(
            Panel(Green, Avatar(ownerEmail), "Good news", $"{Html(ownerEmail)} kept their account"),
            ["What they shared with you carries on as before and syncs again."],
            null,
            null,
            "About something shared with you."));

    // ---- Layout: tables and inline styles, which every mail app understands ----

    private sealed record Palette(string Background, string Text, string PillBackground, string PillText);

    private static readonly Palette Amber = new("#fff4e0", "#5c3000", "#ffe2ad", "#6e3a00");
    private static readonly Palette Blue = new("#eaf0ff", "#1b3c94", "#d3defd", "#1b3c94");
    private static readonly Palette Red = new("#fdecea", "#6e140c", "#f8cdc7", "#7d1a11");
    private static readonly Palette Dark = new("#2b2d33", "#ffffff", "#4a4c53", "#ffffff");
    private static readonly Palette Green = new("#e6f5eb", "#173f24", "#c9ead3", "#173f24");

    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    private static string Day(DateTimeOffset t) => t.UtcDateTime.ToString("d MMMM", English);

    private static string Weekday(DateTimeOffset t) => t.UtcDateTime.ToString("dddd", English);

    private static string Html(string text) => WebUtility.HtmlEncode(text);

    private static string Panel(Palette p, string badge, string pill, string headline) =>
        $"""
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{p.Background};border-radius:10px"><tr>
        <td width="76" style="padding:16px 0 16px 16px;vertical-align:middle">{badge}</td>
        <td style="padding:16px;vertical-align:middle;font-family:{Font}">
        <span style="display:inline-block;background:{p.PillBackground};color:{p.PillText};font-size:11px;font-weight:700;letter-spacing:.06em;text-transform:uppercase;padding:2px 8px;border-radius:999px">{Html(pill)}</span>
        <div style="font-size:18px;font-weight:700;line-height:1.3;color:{p.Text};margin-top:6px">{headline}</div>
        </td></tr></table>
        """;

    private static string Calendar(DateTimeOffset day, string colour) =>
        $"""
        <table role="presentation" width="60" cellpadding="0" cellspacing="0" style="background:#ffffff;border-radius:9px;text-align:center;font-family:{Font}"><tr>
        <td style="background:{colour};color:#ffffff;font-size:11px;font-weight:800;letter-spacing:.08em;padding:3px 0;border-radius:9px 9px 0 0">{day.UtcDateTime.ToString("MMM", English).ToUpperInvariant()}</td></tr>
        <tr><td style="font-size:26px;font-weight:800;line-height:1.1;color:#1c1c1e;padding-top:3px">{day.UtcDateTime.Day.ToString(English)}</td></tr>
        <tr><td style="font-size:10px;color:#5f5f66;padding-bottom:5px">{Weekday(day)}</td></tr></table>
        """;

    private static string Countdown() =>
        $"""<div style="width:60px;height:60px;border-radius:30px;background:#ffffff;text-align:center;font-family:{Font}"><div style="font-size:24px;font-weight:800;color:#a1261b;padding-top:9px;line-height:1">1</div><div style="font-size:10px;color:#5f5f66">day left</div></div>""";

    private static string Tick(string background) =>
        $"""<div style="width:44px;height:44px;border-radius:22px;background:{background};color:#ffffff;text-align:center;font:700 24px/44px {Font}">&#10003;</div>""";

    private static string Avatar(string email) =>
        $"""<div style="width:44px;height:44px;border-radius:22px;background:#7a4fd1;color:#ffffff;text-align:center;font:700 20px/44px {Font}">{Html(email[..1].ToUpperInvariant())}</div>""";

    private static string Action(string text, string colour) =>
        $"""<div style="margin:6px 22px 0;padding:11px 14px;border-radius:8px;background:{colour};color:#ffffff;text-align:center;font:600 14px {Font}">{Html(text)}</div>""";

    private string Page(string panel, IReadOnlyList<string> paragraphs, string? action, string? fine, string footer)
    {
        var body = new StringBuilder();
        foreach (var p in paragraphs)
        {
            body.Append(CultureInfo.InvariantCulture, $"""<p style="margin:0 0 10px">{p}</p>""");
        }

        return $"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><meta name="color-scheme" content="light"></head>
            <body style="margin:0;padding:0;background:#f3f4f8">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f3f4f8"><tr><td align="center" style="padding:24px 12px">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:520px;background:#ffffff;border:1px solid #e2e2e6;border-radius:12px">
            <tr><td style="padding:18px 22px 0;font:700 15px {Font};color:#1c1c1e">
            <img src="cid:{MailBrand.IconContentId}" width="28" height="28" alt="" style="vertical-align:middle;border-radius:6px;margin-right:8px">DataSynx</td></tr>
            <tr><td style="padding:14px 14px 0">{panel}</td></tr>
            <tr><td style="padding:16px 22px 4px;font:14px/1.55 {Font};color:#2c2c30">{body}</td></tr>
            {(action is null ? "" : $"<tr><td>{action}</td></tr>")}
            {(fine is null ? "" : $"""<tr><td style="padding:12px 22px 0;font:12px/1.5 {Font};color:#6b6b70">{fine}</td></tr>""")}
            <tr><td style="padding:16px 22px 18px"><div style="border-top:1px solid #ececf0;padding-top:12px;font:11px {Font};color:#6b6b70">{Html(Host)} · {Html(footer)}</div></td></tr>
            </table></td></tr></table></body></html>
            """;
    }
}
