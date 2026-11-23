using DataSynx.Api.Accounts;
using DataSynx.Mail;

namespace DataSynx.Api.Sharing;

/// <summary>
/// Sharing emails (F-6.2). The server can't read names, so they say who shared and whether it's a file or a folder, never
/// what it is called.
/// </summary>
public sealed class ShareEmails(AppOptions app)
{
    /// <summary>To an address with no account: someone shared something; sign up to see it.</summary>
    public EmailMessage Invite(string to, string ownerEmail, bool folder) => new(
        to,
        $"{ownerEmail} shared a {Kind(folder)} with you on DataSynx",
        $"{ownerEmail} shared a {Kind(folder)} with you on DataSynx, an end-to-end encrypted file service.\n\nCreate an account with this address to see it: {Url("/")}\nOnce you have, {ownerEmail}'s DataSynx app finishes sharing it with you; that can take until they're next online.\n\nIf you don't know {ownerEmail}, you can ignore this email.\n",
        null);

    /// <summary>To an account: someone shared something; accept it in the app.</summary>
    public EmailMessage Received(string to, string ownerEmail, bool folder) => new(
        to,
        $"{ownerEmail} shared a {Kind(folder)} with you",
        $"{ownerEmail} shared a {Kind(folder)} with you on DataSynx. Open DataSynx to accept or decline it.\n\nBefore you accept, your app checks {ownerEmail}'s keys. Compare safety numbers with them if you haven't yet.\n",
        null);

    private static string Kind(bool folder) => folder ? "folder" : "file";

    private string Url(string path) =>
        (app.PublicBaseUrl ?? throw new InvalidOperationException("App:PublicBaseUrl is required to send email links.")).GetLeftPart(UriPartial.Path).TrimEnd('/') + path;
}
