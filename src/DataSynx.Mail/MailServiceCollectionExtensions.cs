using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DataSynx.Mail;

/// <summary>Registers email sending.</summary>
public static class MailServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SMTP sender from <c>Email:Smtp</c> (validated at start-up). With <paramref name="runDispatcher"/>, also runs the
    /// outbox dispatcher in this host (the Workers host always does; the API does when <c>Email:DispatchInProcess</c> is set,
    /// for single-host self-hosting).
    /// </summary>
    public static IServiceCollection AddDataSynxMail(this IServiceCollection services, IConfiguration emailSection, bool runDispatcher) =>
        services.AddDataSynxMail(emailSection, () => runDispatcher);

    /// <summary>
    /// As <see cref="AddDataSynxMail(IServiceCollection, IConfiguration, bool)"/>, deciding whether to run the dispatcher when the
    /// host starts rather than now (configuration added after registration, as test hosts do, still counts).
    /// </summary>
    public static IServiceCollection AddDataSynxMail(this IServiceCollection services, IConfiguration emailSection, Func<bool> runDispatcher)
    {
        ArgumentNullException.ThrowIfNull(runDispatcher);
        ArgumentNullException.ThrowIfNull(emailSection);
        services.AddOptions<SmtpOptions>().Bind(emailSection.GetSection("Smtp")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SmtpOptions>, SmtpOptionsValidator>();
        services.AddOptions<EmailDispatchOptions>().Bind(emailSection.GetSection("Dispatch"));
        services.TryAddSingletonTimeProvider();
        services.AddSingleton<IEmailSender>(sp => new SmtpEmailSender(sp.GetRequiredService<IOptions<SmtpOptions>>().Value));
        services.AddSingleton(sp => new EmailDispatcher(
            sp.GetRequiredService<NpgsqlDataSource>(),
            sp.GetRequiredService<IEmailSender>(),
            sp.GetRequiredService<IOptions<EmailDispatchOptions>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<EmailDispatcher>>()));
        services.AddSingleton<IHostedService>(sp => runDispatcher() ? sp.GetRequiredService<EmailDispatcher>() : new NotRunning());

        return services;
    }

    private static void TryAddSingletonTimeProvider(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }

    private sealed class NotRunning : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal static bool IsLocal(string host) =>
        host is "localhost" or "127.0.0.1" or "::1" or "mailpit" || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Validates <see cref="SmtpOptions"/> at start-up (messages never include the password).</summary>
internal sealed class SmtpOptionsValidator : IValidateOptions<SmtpOptions>
{
    public ValidateOptionsResult Validate(string? name, SmtpOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            errors.Add("Email:Smtp:Host is required.");
        }

        if (options.Port is < 1 or > 65535)
        {
            errors.Add("Email:Smtp:Port must be 1–65535.");
        }

        if (!MimeKit.MailboxAddress.TryParse(options.From ?? string.Empty, out _))
        {
            errors.Add("Email:Smtp:From must be an address, e.g. 'DataSynx <no-reply@example.com>'.");
        }

        if (options.Security == SmtpSecurity.None && !MailServiceCollectionExtensions.IsLocal(options.Host ?? string.Empty))
        {
            errors.Add("Email:Smtp:Security=None is only allowed for a local relay (localhost / Mailpit).");
        }

        if (string.IsNullOrEmpty(options.Username) != string.IsNullOrEmpty(options.Password))
        {
            errors.Add("Email:Smtp:Username and Password go together.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
