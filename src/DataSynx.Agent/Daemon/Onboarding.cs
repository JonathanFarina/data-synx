using DataSynx.Agent.Ipc;
using DataSynx.Agent.Session;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Secrets;
using Grpc.Core;
using Grpc.Net.Client;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// The first-run calls of the background agent (F-8.2, D-61): sign up (with the recovery key shown, then confirmed),
/// confirm the email, sign in with MFA in two steps, choose the folder, and sign out. The desktop app drives them; the
/// keys are made and kept here, as with the CLI.
/// </summary>
/// <param name="dataDirectory">The agent's data folder (settings and session).</param>
/// <param name="sessions">Where the session goes.</param>
/// <param name="channel">A channel to a server (tests: an in-process one).</param>
/// <param name="time">The clock.</param>
public sealed class Onboarding(string dataDirectory, SessionStore sessions, Func<Uri, GrpcChannel> channel, TimeProvider? time = null)
{
    private readonly Lock _gate = new();
    private string[]? _recoveryWords;
    private PendingSignIn? _pending;

    private sealed record PendingSignIn(TaskCompletionSource<SecondFactor> Factor, Task<SignInResponse> Done, CancellationTokenSource Abandon);

    /// <summary>Told when setup changes (signed in or out, folder chosen, selection done).</summary>
    public AgentSupervisor? Supervisor { get; set; }

    /// <summary>Signs out the running session (set by the host while it runs: it holds the access token).</summary>
    public Func<CancellationToken, Task>? SignOutRunning { get; set; }

    /// <summary>The password-hashing cost for new accounts (tests: the minimum). Null: the default.</summary>
    public DataSynx.Core.Crypto.Argon2idParameters? Kdf { get; set; }

    /// <summary>The folder the app suggests: DataSynx in the user's home.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DataSynx");

    /// <summary>Where setup is.</summary>
    public Setup Setup()
    {
        var settings = AgentSettings.Load(dataDirectory);
        var session = SessionInfo();
        lock (_gate)
        {
            return new Setup
            {
                Server = (session?.Server ?? settings.Server)?.ToString() ?? string.Empty,
                SignedIn = session is not null,
                AccountEmail = session?.Email ?? string.Empty,
                Folder = settings.Folder ?? string.Empty,
                SelectionPending = session is not null && settings.Folder is not null && !settings.SelectionDone,
                RecoveryKeyPending = _recoveryWords is not null,
                MfaPending = _pending is not null,
                DefaultFolder = DefaultFolder,
            };
        }
    }

    private AgentSession? SessionInfo()
    {
        if (sessions.Load() is not var (session, secrets))
        {
            return null;
        }

        secrets.Dispose();
        return session;
    }

    /// <summary>Creates an account; returns the recovery key (kept until <see cref="ConfirmRecoveryKey"/>).</summary>
    public async Task<SignUpResponse> SignUpAsync(SignUpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var server = ServerOf(request.Server);
        using var c = channel(server);
        string words;
        try
        {
            words = await AgentSignUp.SignUpAsync(new AccountService.AccountServiceClient(c), request.Email, request.Password, Kdf, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or SignInFailedException)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, e.Message));
        }

        (AgentSettings.Load(dataDirectory) with { Server = server }).Save(dataDirectory);
        var list = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        lock (_gate)
        {
            _recoveryWords = list;
        }

        Supervisor?.Changed();
        return new SignUpResponse { RecoveryKey = words, Words = (uint)list.Length };
    }

    /// <summary>Checks the words the user typed against the recovery key; forgets it once they match.</summary>
    public ConfirmRecoveryKeyResponse ConfirmRecoveryKey(ConfirmRecoveryKeyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            var words = _recoveryWords ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "There's no recovery key to confirm."));
            if (request.Words.Count < 3)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Check at least three words."));
            }

            var ok = request.Words.All(w => w.Position >= 1 && w.Position <= words.Length
                && string.Equals(words[w.Position - 1], w.Word.Trim(), StringComparison.OrdinalIgnoreCase));
            if (ok)
            {
                _recoveryWords = null;
            }

            return new ConfirmRecoveryKeyResponse { Confirmed = ok };
        }
    }

    /// <summary>Confirms the email address with the token from the link.</summary>
    public async Task VerifyEmailAsync(Protocol.Agent.V1.VerifyEmailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var server = request.Server.Length > 0 ? ServerOf(request.Server) : AgentSettings.Load(dataDirectory).Server
            ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Which server?"));
        using var c = channel(server);
        await AgentSignUp.VerifyEmailAsync(new AccountService.AccountServiceClient(c), request.Token.Trim(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Signs in. With MFA, returns <c>mfa_required</c> and waits (up to 5 minutes) for <see cref="CompleteSignInAsync"/>.
    /// </summary>
    public async Task<SignInResponse> SignInAsync(SignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (SessionInfo() is not null)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Already signed in. Sign out first."));
        }

        var server = ServerOf(request.Server);
        var factor = new TaskCompletionSource<SecondFactor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mfaAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandon = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var deviceName = request.DeviceName.Trim() is { Length: > 0 } n ? n : Environment.MachineName;
        var done = Task.Run(async () =>
        {
            using var c = channel(server);
            try
            {
                var (session, account, _) = await AgentSignIn.SignInAsync(new AccountService.AccountServiceClient(c), new DeviceService.DeviceServiceClient(c), server, request.Email, request.Password, deviceName,
                    async ct =>
                    {
                        mfaAsked.TrySetResult();
                        return await factor.Task.WaitAsync(ct).ConfigureAwait(false);
                    },
                    sessions, time, abandon.Token).ConfigureAwait(false);
                account.Dispose();
                (AgentSettings.Load(dataDirectory) with { Server = server }).Save(dataDirectory);
                return new SignInResponse { SignedIn = true, AccountEmail = session.Email };
            }
            catch (SignInFailedException e)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, e.Message));
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested)
            {
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "The sign-in took too long. Start again."));
            }
        }, CancellationToken.None);

        var first = await Task.WhenAny(done, mfaAsked.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (first == mfaAsked.Task && !done.IsCompleted)
        {
            lock (_gate)
            {
                _pending?.Abandon.Cancel();
                _pending = new PendingSignIn(factor, done, abandon);
            }

            Supervisor?.Changed();
            return new SignInResponse { MfaRequired = true };
        }

        abandon.Dispose();
        var result = await done.ConfigureAwait(false);
        Supervisor?.Changed();
        return result;
    }

    /// <summary>Gives the waiting sign-in its second factor.</summary>
    public async Task<SignInResponse> CompleteSignInAsync(CompleteSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PendingSignIn pending;
        lock (_gate)
        {
            pending = _pending ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "There's no sign-in waiting for a code."));
            _pending = null;
        }

        pending.Factor.TrySetResult(request.FactorCase == CompleteSignInRequest.FactorOneofCase.BackupCode
            ? new SecondFactor { BackupCode = request.BackupCode.Trim() }
            : new SecondFactor { TotpCode = request.TotpCode.Trim() });
        try
        {
            return await pending.Done.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pending.Abandon.Dispose();
            Supervisor?.Changed();
        }
    }

    /// <summary>Chooses (and creates) the sync folder. Changing it later means signing out first.</summary>
    public ChooseFolderResponse ChooseFolder(ChooseFolderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path) || !Path.IsPathFullyQualified(request.Path))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Choose a folder by its full path."));
        }

        var settings = AgentSettings.Load(dataDirectory);
        if (settings.Folder is not null && SessionInfo() is not null && settings.SelectionDone)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "This device already syncs a folder. Sign out to choose another."));
        }

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Path));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (Inside(path, data) || Inside(data, path))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "That folder holds DataSynx's own files. Choose another."));
        }

        if (File.Exists(path))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "That's a file, not a folder."));
        }

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Can't use that folder: {e.Message}"));
        }

        var existing = Directory.EnumerateFileSystemEntries(path).Take(10_000).Count();
        (settings with { Folder = path, SelectionDone = false }).Save(dataDirectory);
        Supervisor?.Changed();
        return new ChooseFolderResponse { Path = path, ExistingItems = (uint)existing };
    }

    /// <summary>The initial selection is done: sync may start.</summary>
    public void SelectionDone()
    {
        var settings = AgentSettings.Load(dataDirectory);
        if (settings.Folder is null || SessionInfo() is null)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Sign in and choose a folder first."));
        }

        (settings with { SelectionDone = true }).Save(dataDirectory);
        Supervisor?.Changed();
    }

    /// <summary>Signs this device out: the running session if any (which ends it on the server), else what's saved here.</summary>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        if (SignOutRunning is { } running)
        {
            await running(cancellationToken).ConfigureAwait(false);
        }
        else if (sessions.Load() is var (session, secrets))
        {
            // Not syncing (no folder yet): a fresh access token ends the session on the server too, when it can be reached.
            using var _ = secrets;
            using var c = channel(session.Server);
            var account = new AccountService.AccountServiceClient(c);
            string? access = null;
            try
            {
                using var device = secrets.Device();
                var tokens = new AccessTokens(account, sessions, session.DeviceId, device, secrets.RefreshTokenText(), time ?? TimeProvider.System);
                await tokens.RefreshAsync(cancellationToken).ConfigureAwait(false);
                access = tokens.Current;
            }
            catch (Exception e) when (e is SessionEndedException or RpcException)
            {
                // ended already, or offline: forgotten here all the same
            }

            await AgentSignIn.SignOutAsync(account, access, sessions, cancellationToken).ConfigureAwait(false);
        }

        var settings = AgentSettings.Load(dataDirectory);
        (settings with { SelectionDone = false }).Save(dataDirectory);
        Supervisor?.Changed();
    }

    private static bool Inside(string path, string folder) =>
        path.Equals(folder, StringComparison.Ordinal) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>A server address: https, or http to this machine (development).</summary>
    public static Uri ServerOf(string text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "The server's address must start with https://."));
        }

        return uri;
    }
}
