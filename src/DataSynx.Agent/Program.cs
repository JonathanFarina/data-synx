using System.Runtime.InteropServices;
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
//   serve                                          (the background agent the desktop app drives, D-61)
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
            // One scope per data folder: the shared Keychain / Secret Service mustn't mix two agents' secrets.
            secrets = SecretStores.ForCurrentPlatform(data, SecretStores.ScopeFor("agent", data, DefaultDataDirectory()));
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

        // SIGTERM (launchd at logout, systemd, `kill`) stops the agent as Ctrl+C does. Without this, the local API's
        // Kestrel host took the signal, stopped itself, and left `serve` waiting (found by the macOS app's wire tests).
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancel.Cancel();
        });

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

                case "serve":
                {
                    // The background agent the desktop app talks to (D-61): onboarding while signed out, then syncing.
                    using var logging = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information));
                    try
                    {
                        await new DataSynx.Agent.Daemon.AgentDaemon(new AgentHostOptions(data, data) { DeviceName = options.GetValueOrDefault("name") ?? Environment.MachineName }, secrets, logging)
                            .RunAsync(cancel.Token).ConfigureAwait(false);
                    }
                    catch (DataSynx.Agent.Daemon.AgentAlreadyRunningException e)
                    {
                        await error.WriteLineAsync(e.Message).ConfigureAwait(false);
                        return 1;
                    }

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
                    var (client, channel) = IpcEndpoint.Connect(IpcAddress.ForCurrentUser(data));
                    using (channel)
                    {
                        var status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancel.Token).ConfigureAwait(false);
                        await output.WriteLineAsync($"{status.State}: {status.FilesPending} files pending, {status.Conflicts} conflicts, {status.Unsyncable} can't sync" +
                            (status.Error.Length > 0 ? $" ({status.Error})" : string.Empty)).ConfigureAwait(false);
                        foreach (var m in status.Mounts)
                        {
                            await output.WriteLineAsync($"  {m.Path} — shared by {m.OwnerEmail}{(m.ReadOnly ? ", view only" : string.Empty)}: {m.State}").ConfigureAwait(false);
                        }

                        foreach (var n in status.Notices)
                        {
                            await output.WriteLineAsync($"  ! {n}").ConfigureAwait(false);
                        }
                    }

                    return 0;
                }

                case "shares":
                case "accept":
                case "decline":
                case "trust-keys":
                case "share":
                case "shared":
                case "revoke":
                {
                    var (client, channel) = IpcEndpoint.Connect(IpcAddress.ForCurrentUser(data));
                    using (channel)
                    {
                        await SharesAsync(args[0], options, client, output, cancel.Token).ConfigureAwait(false);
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
        catch (Exception e) when (e is SignInFailedException or ArgumentException or InvalidOperationException or Grpc.Core.RpcException or DataSynx.Sync.Local.SyncRootMissingException or UriFormatException or FormatException)
        {
            await error.WriteLineAsync(e is Grpc.Core.RpcException r && r.Status.Detail.Length > 0 ? r.Status.Detail : e.Message).ConfigureAwait(false);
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
        datasynx-agent serve [--name <device name>] [--data <dir>]   (the background agent the desktop app uses)
        datasynx-agent status [--data <dir>]
        datasynx-agent shares [--data <dir>]
        datasynx-agent accept --share <id> [--name <folder name>] [--data <dir>]
        datasynx-agent decline --share <id> [--data <dir>]
        datasynx-agent trust-keys --share <id> [--data <dir>]
        datasynx-agent share --path <folder in the sync folder> --email <address> [--edit] [--reshare] [--days <n>] [--data <dir>]
        datasynx-agent shared [--data <dir>]
        datasynx-agent revoke --share <id> [--data <dir>]
        datasynx-agent signout [--data <dir>]
        """;

    /// <summary>The share commands (F-6.5), through the running agent's local API.</summary>
    private static async Task SharesAsync(string command, Dictionary<string, string> options, AgentService.AgentServiceClient client, TextWriter output, CancellationToken cancellationToken)
    {
        Google.Protobuf.ByteString ShareId() => Google.Protobuf.ByteString.CopyFrom(Guid.Parse(Required(options, "share")).ToByteArray(bigEndian: true));
        switch (command)
        {
            case "shares":
                var list = await client.ListSharesAsync(new ListSharesRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (list.Shares.Count == 0)
                {
                    await output.WriteLineAsync("Nobody has shared anything with you yet.").ConfigureAwait(false);
                }

                foreach (var s in list.Shares)
                {
                    var id = new Guid(s.ShareId.Span, bigEndian: true);
                    var what = s.Folder ? "folder" : "file (not synced by the agent)";
                    var via = s.GranterEmail.Length > 0 && s.GranterEmail != s.OwnerEmail ? $" via {s.GranterEmail}" : string.Empty;
                    var expires = s.ExpiresUnixSeconds == 0 ? string.Empty : $", until {DateTimeOffset.FromUnixTimeSeconds(s.ExpiresUnixSeconds):yyyy-MM-dd HH:mm} UTC";
                    await output.WriteLineAsync($"{id}  {s.Status.ToString().ToLowerInvariant()}  a {what} from {s.OwnerEmail}{via}, {(s.CanEdit ? "can edit" : "view only")}{expires}" +
                        (s.MountPath.Length > 0 ? $" — in {s.MountPath}" : string.Empty)).ConfigureAwait(false);
                    await output.WriteLineAsync($"    safety number {s.SafetyNumber}{(s.Verified ? " (verified)" : string.Empty)}" +
                        (s.KeysChanged ? " — THEIR KEYS HAVE CHANGED: compare safety numbers, then run trust-keys" : string.Empty)).ConfigureAwait(false);
                }

                break;
            case "accept":
                var accepted = await client.AcceptShareAsync(new AcceptShareRequest { ShareId = ShareId(), Name = options.GetValueOrDefault("name") ?? string.Empty }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"Accepted: it will appear in {accepted.MountPath}.").ConfigureAwait(false);
                break;
            case "decline":
                await client.DeclineShareAsync(new DeclineShareRequest { ShareId = ShareId() }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync("Declined.").ConfigureAwait(false);
                break;
            case "share":
                var days = options.TryGetValue("days", out var d) ? int.Parse(d, System.Globalization.CultureInfo.InvariantCulture) : 0;
                var folder = Required(options, "path");
                if (Path.IsPathFullyQualified(folder))
                {
                    // The agent takes paths inside the sync folder; a full path is made relative to it (F-9.1).
                    var root = (await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancellationToken).ConfigureAwait(false)).SyncRoot;
                    folder = SyncRelative(root, folder)
                        ?? throw new InvalidOperationException($"{folder} isn't inside your DataSynx folder ({(root.Length > 0 ? root : "not set up yet")}).");
                }

                var shared = await client.ShareFolderAsync(new ShareFolderRequest
                {
                    Path = folder,
                    Email = Required(options, "email"),
                    CanEdit = options.ContainsKey("edit"),
                    CanReshare = options.ContainsKey("reshare"),
                    ExpiresUnixSeconds = days > 0 ? DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeSeconds() : 0,
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync(shared.Invited
                    ? $"Invited (share {new Guid(shared.ShareId.Span, bigEndian: true)}). They'll get it once they sign up; keep this agent running to complete it."
                    : $"Shared (share {new Guid(shared.ShareId.Span, bigEndian: true)}). Safety number with them: {shared.SafetyNumber}").ConfigureAwait(false);
                break;
            case "shared":
                var owned = await client.ListOwnedSharesAsync(new ListOwnedSharesRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (owned.Shares.Count == 0)
                {
                    await output.WriteLineAsync("You haven't shared anything yet.").ConfigureAwait(false);
                }

                foreach (var s in owned.Shares)
                {
                    await output.WriteLineAsync($"{new Guid(s.ShareId.Span, bigEndian: true)}  {s.Status.ToString().ToLowerInvariant()}  {(s.Path.Length > 0 ? s.Path : "(not in this folder)")} with {s.RecipientEmail}, " +
                        $"{(s.CanEdit ? "can edit" : "view only")}{(s.CanReshare ? ", can share onward" : string.Empty)}{(s.ByMe ? string.Empty : ", shared onward by a recipient")}").ConfigureAwait(false);
                }

                break;
            case "revoke":
                var revoked = await client.RevokeShareAsync(new RevokeShareRequest { ShareId = ShareId() }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync("Revoked." + (revoked.Rekeyed ? $" The folder has a new key; {revoked.Renewed} other share{(revoked.Renewed == 1 ? " was" : "s were")} given it." : string.Empty)).ConfigureAwait(false);
                foreach (var n in revoked.Notes)
                {
                    await output.WriteLineAsync($"  ! {n}").ConfigureAwait(false);
                }

                break;
            default:
                var trusted = await client.TrustNewKeysAsync(new TrustNewKeysRequest { ShareId = ShareId() }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"Trusted their new keys. Safety number now: {trusted.SafetyNumber}").ConfigureAwait(false);
                break;
        }
    }

    /// <summary><paramref name="path"/> relative to the sync folder <paramref name="root"/>, or null when it isn't inside it.</summary>
    internal static string? SyncRelative(string root, string path)
    {
        if (root.Length == 0)
        {
            return null;
        }

        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? null
            : relative.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
    }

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
