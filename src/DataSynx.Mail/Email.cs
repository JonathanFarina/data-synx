using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DataSynx.Mail;

/// <summary>An email to send.</summary>
/// <param name="To">Recipient address.</param>
/// <param name="Subject">Subject line.</param>
/// <param name="TextBody">Plain-text body.</param>
/// <param name="HtmlBody">HTML body (optional).</param>
public sealed record EmailMessage(string To, string Subject, string TextBody, string? HtmlBody);

/// <summary>Sends one email now. Implementations must not log addresses or bodies (G1).</summary>
public interface IEmailSender
{
    /// <summary>Sends <paramref name="message"/>.</summary>
    /// <exception cref="EmailSendException">The relay refused it or couldn't be reached.</exception>
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>Sending failed. <see cref="Permanent"/> means retrying won't help (e.g. the relay rejected the recipient).</summary>
public sealed class EmailSendException : Exception
{
    /// <summary>Creates the exception.</summary>
    public EmailSendException(string message, bool permanent, Exception? innerException = null)
        : base(message, innerException) => Permanent = permanent;

    /// <summary>Creates the exception.</summary>
    public EmailSendException()
        : this("Email could not be sent.", false)
    {
    }

    /// <summary>Creates the exception.</summary>
    public EmailSendException(string message)
        : this(message, false)
    {
    }

    /// <summary>Creates the exception.</summary>
    public EmailSendException(string message, Exception innerException)
        : this(message, false, innerException)
    {
    }

    /// <summary>Whether retrying is pointless.</summary>
    public bool Permanent { get; }
}

/// <summary>How to connect to the SMTP relay.</summary>
public enum SmtpSecurity
{
    /// <summary>Upgrade with STARTTLS; fail if the relay doesn't offer it (default).</summary>
    StartTls,

    /// <summary>TLS from the first byte (port 465).</summary>
    Tls,

    /// <summary>No encryption: only for a local relay or Mailpit in development.</summary>
    None,
}

/// <summary>SMTP settings (<c>Email:Smtp</c>).</summary>
public sealed class SmtpOptions
{
    /// <summary>Relay host.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>Relay port (587 for STARTTLS, 465 for TLS, 1025 for Mailpit).</summary>
    public int Port { get; set; } = 587;

    /// <summary>Transport security.</summary>
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    /// <summary>User name, if the relay needs authentication.</summary>
    public string? Username { get; set; }

    /// <summary>Password (a secret: user secrets, environment or a mounted secret only).</summary>
    public string? Password { get; set; }

    /// <summary>From address, e.g. <c>DataSynx &lt;no-reply@example.com&gt;</c>.</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>Connection and command timeout.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Sends email through any SMTP relay (SES, ACS, SendGrid, Postfix, Mailpit…) using MailKit.</summary>
public sealed class SmtpEmailSender(SmtpOptions options) : IEmailSender
{
    /// <inheritdoc />
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(options.From));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        var body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody };
        if (message.HtmlBody?.Contains("cid:" + MailBrand.IconContentId, StringComparison.Ordinal) == true)
        {
            var icon = body.LinkedResources.Add("datasynx-icon.png", MailBrand.IconPng(), new ContentType("image", "png"));
            icon.ContentId = MailBrand.IconContentId;
        }

        mime.Body = body.ToMessageBody();

        using var client = new SmtpClient { Timeout = (int)options.Timeout.TotalMilliseconds };
        try
        {
            var security = options.Security switch
            {
                SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
                SmtpSecurity.None => SecureSocketOptions.None,
                _ => SecureSocketOptions.StartTls,
            };
            await client.ConnectAsync(options.Host, options.Port, security, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(options.Username))
            {
                await client.AuthenticateAsync(options.Username, options.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
            }

            await client.SendAsync(mime, cancellationToken).ConfigureAwait(false);
            await client.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);
        }
        catch (SmtpCommandException e)
        {
            // 5xx replies are permanent (bad recipient, rejected); 4xx are temporary.
            var permanent = (int)e.StatusCode >= 500;
            throw new EmailSendException($"SMTP relay replied {(int)e.StatusCode}.", permanent, e);
        }
        catch (Exception e) when (e is SmtpProtocolException or System.Net.Sockets.SocketException or IOException or AuthenticationException or SslHandshakeException or TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new EmailSendException($"SMTP relay unavailable ({e.GetType().Name}).", permanent: false, e);
        }
    }
}
