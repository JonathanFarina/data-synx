using DataSynx.Agent;
using DataSynx.Agent.Ipc;
using DataSynx.Agent.Session;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Secrets;
using Microsoft.Extensions.Logging;

// datasynx-agent: the headless sync agent (F-5.14).
//   signup --server <url> --email <email>          (password read from the terminal; prints the recovery key once)
//   verify-email --server <url> --token <token>    (the part after '#' in the verification link)
//   signin --server <url> --email <email> [--name <device name>]   (password and any MFA code are read from the terminal)
//   run --folder <path>
//   status
//   signout
// Every command takes --data <dir> (default: the user's application-data folder).
return await AgentCli.MainAsync(args, Console.In, Console.Out, Console.Error).ConfigureAwait(false);

/// <summary>The command line.</summary>
internal static class AgentCli
{
    public static async Task<int> MainAsync(string[] args, TextReader input, TextWriter output, TextWriter error)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return args.Length == 0 ? 2 : 0;
        }

        var options = Options(args.Skip(1));
        var data = options.GetValueOrDefault("data") ?? DefaultDataDirectory();
        Directory.CreateDirectory(data);
        ISecretStore secrets;
        try
        {
            secrets = SecretStores.ForCurrentPlatform(data, "agent");
        }
        catch (PlatformNotSupportedException e)
        {
            await error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            switch (args[0])
            {
                case "signup":
                {
                    var server = new Uri(Required(options, "server"));
                    var email = Required(options, "email");
                    var host = new AgentHost(new AgentHostOptions(data, data), secrets);
                    using var channel = host.Channel(server);
                    await output.WriteAsync("New password: ").ConfigureAwait(false);
                    var password = ReadSecret(input);
                    await output.WriteAsync("Again: ").ConfigureAwait(false);
                    if (ReadSecret(input) != password)
                    {
                        await error.WriteLineAsync("The passwords don't match.").ConfigureAwait(false);
                        return 1;
                    }

                    var words = await AgentSignUp.SignUpAsync(new AccountService.AccountServiceClient(channel), email, password, cancellationToken: cancel.Token).ConfigureAwait(false);
                    await output.WriteLineAsync($"""
                        Account created for {email}.

                        Your recovery key (write it down and keep it safe; it's shown only now, and it's the only way back in
                        if you forget your password):

                            {words}

                        Then confirm your email: open the link we sent, or run
                            datasynx-agent verify-email --server {server} --token <the part after '#' in the link>
                        """).ConfigureAwait(false);
                    return 0;
                }

                case "verify-email":
                {
                    var host = new AgentHost(new AgentHostOptions(data, data), secrets);
                    using var channel = host.Channel(new Uri(Required(options, "server")));
                    await AgentSignUp.VerifyEmailAsync(new AccountService.AccountServiceClient(channel), Required(options, "token"), cancel.Token).ConfigureAwait(false);
                    await output.WriteLineAsync("Email confirmed.").ConfigureAwait(false);
                    return 0;
                }

                case "signin":
                {
                    var server = new Uri(Required(options, "server"));
                    var email = Required(options, "email");
                    var host = new AgentHost(new AgentHostOptions(data, data), secrets);
                    using var channel = host.Channel(server);
                    await output.WriteAsync("Password: ").ConfigureAwait(false);
                    var password = ReadSecret(input);
                    var (session, account, _) = await AgentSignIn.SignInAsync(new AccountService.AccountServiceClient(channel), new DeviceService.DeviceServiceClient(channel), server, email, password,
                        options.GetValueOrDefault("name") ?? Environment.MachineName,
                        async ct =>
                        {
                            await output.WriteAsync("Authentication code (or a backup code): ").ConfigureAwait(false);
                            var code = (input.ReadLine() ?? string.Empty).Trim();
                            return code.Length == 6 && code.All(char.IsAsciiDigit) ? new SecondFactor { TotpCode = code } : new SecondFactor { BackupCode = code };
                        },
                        host.Sessions, cancellationToken: cancel.Token).ConfigureAwait(false);
                    account.Dispose();
                    await output.WriteLineAsync($"Signed in as {session.Email}.").ConfigureAwait(false);
                    return 0;
                }

                case "run":
                {
                    using var logging = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information));
                    var host = new AgentHost(new AgentHostOptions(data, Path.GetFullPath(Required(options, "folder"))), secrets, logging);
                    if (!await host.RunAsync(cancel.Token).ConfigureAwait(false))
                    {
                        await error.WriteLineAsync("Not signed in (or the session ended). Run: datasynx-agent signin --server <url> --email <email>").ConfigureAwait(false);
                        return 1;
                    }

                    return 0;
                }

                case "status":
                {
                    var (client, channel) = IpcEndpoint.Connect(IpcAddress.ForCurrentUser(data), secrets);
                    using (channel)
                    {
                        var status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancel.Token).ConfigureAwait(false);
                        await output.WriteLineAsync($"{status.State}: {status.FilesPending} files pending, {status.Conflicts} conflicts, {status.Unsyncable} can't sync" +
                            (status.Error.Length > 0 ? $" ({status.Error})" : string.Empty)).ConfigureAwait(false);
                    }

                    return 0;
                }

                case "signout":
                {
                    var host = new AgentHost(new AgentHostOptions(data, data), secrets);
                    if (host.Sessions.Load() is var (session, sessionSecrets))
                    {
                        using (sessionSecrets)
                        using (var device = sessionSecrets.Device())
                        using (var channel = host.Channel(session.Server))
                        {
                            var account = new AccountService.AccountServiceClient(channel);
                            var tokens = new AccessTokens(account, host.Sessions, session.DeviceId, device, sessionSecrets.RefreshTokenText());
                            string? access = null;
                            try
                            {
                                await tokens.RefreshAsync(cancel.Token).ConfigureAwait(false);
                                access = tokens.Current;
                            }
                            catch (Exception e) when (e is SessionEndedException or Grpc.Core.RpcException)
                            {
                                // already ended, or offline: sign out locally anyway
                            }

                            await AgentSignIn.SignOutAsync(account, access, host.Sessions, cancel.Token).ConfigureAwait(false);
                        }
                    }

                    await output.WriteLineAsync("Signed out.").ConfigureAwait(false);
                    return 0;
                }

                default:
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        catch (Exception e) when (e is SignInFailedException or ArgumentException or InvalidOperationException or Grpc.Core.RpcException or DataSynx.Sync.Local.SyncRootMissingException or UriFormatException)
        {
            await error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }

    private const string Usage = """
        datasynx-agent signup --server <url> --email <email> [--data <dir>]
        datasynx-agent verify-email --server <url> --token <token>
        datasynx-agent signin --server <url> --email <email> [--name <device name>] [--data <dir>]
        datasynx-agent run --folder <path> [--data <dir>]
        datasynx-agent status [--data <dir>]
        datasynx-agent signout [--data <dir>]
        """;

    internal static Dictionary<string, string> Options(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? key = null;
        foreach (var a in args)
        {
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                key = a[2..];
                result[key] = string.Empty;
            }
            else if (key is not null)
            {
                result[key] = a;
                key = null;
            }
            else
            {
                throw new ArgumentException($"Unexpected argument: {a}");
            }
        }

        return result;
    }

    private static string Required(Dictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var v) && v.Length > 0 ? v : throw new ArgumentException($"--{name} is required.");

    /// <summary>A line from the terminal without echo (or a plain line when input is redirected).</summary>
    private static string ReadSecret(TextReader input)
    {
        if (!Console.IsInputRedirected && ReferenceEquals(input, Console.In))
        {
            var chars = new System.Text.StringBuilder();
            for (var key = Console.ReadKey(intercept: true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(intercept: true))
            {
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (chars.Length > 0)
                    {
                        chars.Length--;
                    }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    chars.Append(key.KeyChar);
                }
            }

            Console.WriteLine();
            return chars.ToString();
        }

        return input.ReadLine() ?? string.Empty;
    }

    /// <summary>The user's application-data folder for the agent.</summary>
    internal static string DefaultDataDirectory() =>
        OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "DataSynx")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "DataSynx");
}
