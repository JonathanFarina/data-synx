using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.ViewModels;

/// <summary>The steps of first run.</summary>
public enum OnboardingStep
{
    /// <summary>Sign in or create an account.</summary>
    Welcome,

    /// <summary>Server, email and password.</summary>
    SignIn,

    /// <summary>The second factor.</summary>
    Mfa,

    /// <summary>The account is waiting to be deleted: keep it, or carry on deleting (F-3.9).</summary>
    KeepAccount,

    /// <summary>Left to be deleted: not signed in.</summary>
    LeftToDelete,

    /// <summary>Waiting for another signed-in device to approve this one.</summary>
    WaitingApproval,

    /// <summary>A new account.</summary>
    SignUp,

    /// <summary>The recovery key, shown once.</summary>
    RecoveryKey,

    /// <summary>Three of its words typed back.</summary>
    ConfirmRecoveryKey,

    /// <summary>The token from the verification email.</summary>
    VerifyEmail,

    /// <summary>The sync folder.</summary>
    Folder,

    /// <summary>The first selective sync.</summary>
    Selection,

    /// <summary>Syncing has started.</summary>
    Finished,
}

/// <summary>Picks a folder (the OS dialog in the app; a fixed answer in tests).</summary>
public interface IFolderPicker
{
    /// <summary>The folder chosen, or null if cancelled.</summary>
    Task<string?> PickFolderAsync(string? start);
}

/// <summary>One word of the recovery key, numbered.</summary>
/// <param name="Position">From 1.</param>
/// <param name="Word">The word.</param>
public sealed record NumberedWord(int Position, string Word);

/// <summary>A word to type back.</summary>
public sealed partial class WordCheck(int position) : ObservableObject
{
    /// <summary>Which word (from 1).</summary>
    public int Position { get; } = position;

    /// <summary>"Word 7".</summary>
    public string Label => $"Word {Position}";

    /// <summary>What the user typed.</summary>
    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;
}

/// <summary>
/// First run (F-8.2): sign in (with MFA as a second step) or create an account (recovery key shown, then three of its
/// words checked, then the email confirmed), choose the folder, choose what to sync, start. Every step is a call to the
/// background agent, which makes and keeps the keys; this only shows and asks.
/// </summary>
public sealed partial class OnboardingViewModel : ViewModelBase, IFolderTreeHost
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFolderPicker _picker;
    private readonly Func<int, int, IReadOnlyList<int>> _positions;
    private string _recoveryKey = string.Empty;

    /// <summary>Onboarding through <paramref name="agent"/>.</summary>
    /// <param name="agent">The background agent's local API.</param>
    /// <param name="picker">The folder dialog.</param>
    /// <param name="positions">Picks which words to check: (count, of how many) → positions from 1. Null: at random.</param>
    public OnboardingViewModel(AgentService.AgentServiceClient agent, IFolderPicker picker, Func<int, int, IReadOnlyList<int>>? positions = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(picker);
        _agent = agent;
        _picker = picker;
        _positions = positions ?? RandomPositions;
    }

    /// <summary>Raised when syncing has started (the app moves on to its status window).</summary>
    public event EventHandler? Completed;

    /// <summary>The phrase to compare on the approving device.</summary>
    [ObservableProperty]
    public partial string ApprovalPhrase { get; set; } = string.Empty;

    /// <summary>How often to check whether the other device answered.</summary>
    public TimeSpan ApprovalPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait for approval (tests wait for it).</summary>
    public Task ApprovalWait { get; private set; } = Task.CompletedTask;

    /// <summary>The clock (days left before a deletion).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    private int _approvalGeneration;

    /// <summary>Where onboarding is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress))]
    public partial OnboardingStep Step { get; set; }

    /// <summary>How far along (0 to 4), for the progress dots: welcome, account, recovery key, folder, done.</summary>
    public int Progress => Step switch
    {
        OnboardingStep.Welcome => 0,
        OnboardingStep.SignIn or OnboardingStep.Mfa or OnboardingStep.KeepAccount or OnboardingStep.LeftToDelete or OnboardingStep.WaitingApproval or OnboardingStep.SignUp => 1,
        OnboardingStep.RecoveryKey or OnboardingStep.ConfirmRecoveryKey or OnboardingStep.VerifyEmail => 2,
        OnboardingStep.Folder or OnboardingStep.Selection => 3,
        _ => 4,
    };

    /// <summary>The server's address.</summary>
    [ObservableProperty]
    public partial string Server { get; set; } = "https://";

    /// <summary>When the account being signed in to will be deleted (F-3.9), e.g. "Saturday 5 December"; empty otherwise.</summary>
    [ObservableProperty]
    public partial string DeletionDay { get; set; } = string.Empty;

    /// <summary>How long is left to keep it, in words.</summary>
    [ObservableProperty]
    public partial string DeletionDaysLeft { get; set; } = string.Empty;

    /// <summary>Set after deleting the account from Settings: what the welcome screen says (empty otherwise).</summary>
    [ObservableProperty]
    public partial string AccountDeletedNotice { get; set; } = string.Empty;

    /// <summary>The account's email address.</summary>
    [ObservableProperty]
    public partial string Email { get; set; } = string.Empty;

    /// <summary>The password (cleared once used).</summary>
    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    /// <summary>The password again (sign-up).</summary>
    [ObservableProperty]
    public partial string PasswordAgain { get; set; } = string.Empty;

    /// <summary>This device's name (shown in the account's device list).</summary>
    [ObservableProperty]
    public partial string DeviceName { get; set; } = Environment.MachineName;

    /// <summary>The authenticator code, or a backup code.</summary>
    [ObservableProperty]
    public partial string Code { get; set; } = string.Empty;

    /// <summary>Whether <see cref="Code"/> is a backup code.</summary>
    [ObservableProperty]
    public partial bool UseBackupCode { get; set; }

    /// <summary>The recovery key's words, numbered (only while it's shown).</summary>
    public ObservableCollection<NumberedWord> RecoveryWords { get; } = [];

    /// <summary>The user says they wrote the key down.</summary>
    [ObservableProperty]
    public partial bool RecoveryKeySaved { get; set; }

    /// <summary>The words to type back.</summary>
    public ObservableCollection<WordCheck> WordChecks { get; } = [];

    /// <summary>The verification token (or the whole link) from the email.</summary>
    [ObservableProperty]
    public partial string VerificationToken { get; set; } = string.Empty;

    /// <summary>The sync folder.</summary>
    [ObservableProperty]
    public partial string Folder { get; set; } = string.Empty;

    /// <summary>A note about the folder chosen (files already in it).</summary>
    [ObservableProperty]
    public partial string FolderNote { get; set; } = string.Empty;

    /// <summary>The account's top folders, for the first selective sync.</summary>
    public ObservableCollection<RemoteFolderItem> RemoteFolders { get; } = [];

    /// <summary>The signed-in account.</summary>
    [ObservableProperty]
    public partial string AccountEmail { get; set; } = string.Empty;

    /// <summary>Picks up wherever setup is (the app may have closed half way).</summary>
    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            var setup = await _agent.GetSetupAsync(new GetSetupRequest());
            if (setup.Server.Length > 0)
            {
                Server = setup.Server;
            }

            AccountEmail = setup.AccountEmail;
            Folder = setup.Folder.Length > 0 ? setup.Folder : setup.DefaultFolder;
            if (setup.KeepAccountPendingUnixSeconds > 0)
            {
                AskToKeep(setup.KeepAccountPendingUnixSeconds);
            }
            else if (setup.MfaPending)
            {
                Step = OnboardingStep.Mfa;
            }
            else if (setup.ApprovalPending)
            {
                ShowApprovalWait(setup.ApprovalPhrase);
            }
            else if (!setup.SignedIn)
            {
                Step = OnboardingStep.Welcome;
            }
            else if (setup.Folder.Length == 0)
            {
                Step = OnboardingStep.Folder;
            }
            else if (setup.SelectionPending)
            {
                await ShowSelectionAsync();
            }
            else
            {
                Step = OnboardingStep.Finished;
                Completed?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    /// <summary>To sign-in.</summary>
    [RelayCommand]
    private void ShowSignIn()
    {
        Error = string.Empty;
        Step = OnboardingStep.SignIn;
    }

    /// <summary>To sign-up.</summary>
    [RelayCommand]
    private void ShowSignUp()
    {
        Error = string.Empty;
        Step = OnboardingStep.SignUp;
    }

    /// <summary>Back to the start.</summary>
    [RelayCommand]
    private void Back()
    {
        Error = string.Empty;
        Password = PasswordAgain = Code = string.Empty;
        Step = OnboardingStep.Welcome;
    }

    /// <summary>Signs in; with MFA, on to the code.</summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        if (Email.Trim().Length == 0 || Password.Length == 0)
        {
            Error = "Enter your email address and password.";
            return;
        }

        await RunAsync(async () =>
        {
            var response = await _agent.SignInAsync(new SignInRequest { Server = Server.Trim(), Email = Email.Trim(), Password = Password, DeviceName = DeviceName.Trim() });
            Password = string.Empty;
            if (response.MfaRequired)
            {
                Code = string.Empty;
                Step = OnboardingStep.Mfa;
                return;
            }

            if (response.DeletionScheduledUnixSeconds > 0)
            {
                AskToKeep(response.DeletionScheduledUnixSeconds);
                return;
            }

            await SignedInAsync(response.AccountEmail);
        });
    }

    private void AskToKeep(long unixSeconds)
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        DeletionDay = LongDay(at);
        var days = Math.Max(0, (int)Math.Ceiling((at - Time.GetUtcNow()).TotalDays));
        DeletionDaysLeft = days == 1 ? "1 day is left to change your mind." : $"{days} days are left to change your mind.";
        Step = OnboardingStep.KeepAccount;
    }

    /// <summary>"Saturday 5 December", in local time.</summary>
    public static string LongDay(DateTimeOffset at) => at.ToLocalTime().ToString("dddd d MMMM", CultureInfo.InvariantCulture);

    /// <summary>Keeps the account (F-3.9): the deletion is cancelled, its shares and links work again, and signing in finishes.</summary>
    [RelayCommand]
    private async Task KeepAccountAsync() =>
        await RunAsync(async () =>
        {
            var response = await _agent.KeepAccountAsync(new KeepAccountRequest { Keep = true });
            AccountDeletedNotice = string.Empty;
            await SignedInAsync(response.AccountEmail);
        });

    /// <summary>Leaves the account to be deleted: not signed in.</summary>
    [RelayCommand]
    private async Task LeaveAccountAsync() =>
        await RunAsync(async () =>
        {
            await _agent.KeepAccountAsync(new KeepAccountRequest { Keep = false });
            Step = OnboardingStep.LeftToDelete;
        });

    /// <summary>Sends the second factor.</summary>
    [RelayCommand]
    private async Task CompleteSignInAsync()
    {
        var code = Code.Trim();
        if (code.Length == 0)
        {
            Error = UseBackupCode ? "Enter one of your backup codes." : "Enter the 6-digit code from your authenticator app.";
            return;
        }

        var ok = await RunAsync(async () =>
        {
            var request = UseBackupCode ? new CompleteSignInRequest { BackupCode = code } : new CompleteSignInRequest { TotpCode = code };
            var response = await _agent.CompleteSignInAsync(request);
            Code = string.Empty;
            if (response.DeletionScheduledUnixSeconds > 0)
            {
                AskToKeep(response.DeletionScheduledUnixSeconds);
                return;
            }

            await SignedInAsync(response.AccountEmail);
        });
        if (!ok && Step == OnboardingStep.Mfa)
        {
            // A wrong code ends the attempt: start again from the password.
            Code = string.Empty;
            Step = OnboardingStep.SignIn;
        }
    }

    /// <summary>Signs in without the password: another signed-in device approves this one after comparing a phrase.</summary>
    [RelayCommand]
    private async Task UseAnotherDeviceAsync()
    {
        if (Email.Trim().Length == 0)
        {
            Error = "Enter your email address.";
            return;
        }

        await RunAsync(async () =>
        {
            var response = await _agent.RequestApprovalAsync(new RequestApprovalRequest { Server = Server.Trim(), Email = Email.Trim(), DeviceName = DeviceName.Trim() });
            Password = string.Empty;
            ShowApprovalWait(response.Phrase);
        });
    }

    private void ShowApprovalWait(string phrase)
    {
        ApprovalPhrase = phrase;
        Step = OnboardingStep.WaitingApproval;
        ApprovalWait = WaitForApprovalAsync(++_approvalGeneration);
    }

    private async Task WaitForApprovalAsync(int generation)
    {
        while (generation == _approvalGeneration)
        {
            await Task.Delay(ApprovalPollInterval).ConfigureAwait(true);
            if (generation != _approvalGeneration)
            {
                return;
            }

            Setup setup;
            try
            {
                setup = await _agent.GetSetupAsync(new GetSetupRequest()).ConfigureAwait(true);
            }
            catch (Grpc.Core.RpcException)
            {
                continue; // the agent restarting: try again
            }

            if (generation != _approvalGeneration || Step != OnboardingStep.WaitingApproval)
            {
                return;
            }

            if (setup.SignedIn)
            {
                ApprovalPhrase = string.Empty;
                await RunAsync(() => SignedInAsync(setup.AccountEmail)).ConfigureAwait(true);
                return;
            }

            if (!setup.ApprovalPending)
            {
                ApprovalPhrase = string.Empty;
                Error = setup.ApprovalError.Length > 0 ? setup.ApprovalError : "The request ended. Ask again.";
                Step = OnboardingStep.SignIn;
                return;
            }
        }
    }

    /// <summary>Stops waiting for the other device.</summary>
    [RelayCommand]
    private async Task CancelApprovalAsync()
    {
        _approvalGeneration++;
        await RunAsync(async () => await _agent.CancelApprovalAsync(new CancelApprovalRequest()));
        ApprovalPhrase = string.Empty;
        Step = OnboardingStep.SignIn;
    }

    private async Task SignedInAsync(string email)
    {
        AccountEmail = email;
        var setup = await _agent.GetSetupAsync(new GetSetupRequest());
        Folder = setup.Folder.Length > 0 ? setup.Folder : setup.DefaultFolder;
        Step = OnboardingStep.Folder;
    }

    /// <summary>Creates the account; on to the recovery key.</summary>
    [RelayCommand]
    private async Task SignUpAsync()
    {
        if (Email.Trim().Length == 0 || Password.Length == 0)
        {
            Error = "Enter your email address and a password.";
            return;
        }

        if (Password != PasswordAgain)
        {
            Error = "The passwords don't match.";
            return;
        }

        await RunAsync(async () =>
        {
            var response = await _agent.SignUpAsync(new SignUpRequest { Server = Server.Trim(), Email = Email.Trim(), Password = Password });
            PasswordAgain = string.Empty;
            _recoveryKey = response.RecoveryKey;
            RecoveryWords.Clear();
            var words = response.RecoveryKey.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < words.Length; i++)
            {
                RecoveryWords.Add(new NumberedWord(i + 1, words[i]));
            }

            RecoveryKeySaved = false;
            Step = OnboardingStep.RecoveryKey;
        });
    }

    /// <summary>The recovery key as one line (for the clipboard).</summary>
    public string RecoveryKeyText => _recoveryKey;

    /// <summary>The key is written down: on to typing three words back.</summary>
    [RelayCommand]
    private void RecoveryKeyWritten()
    {
        if (!RecoveryKeySaved)
        {
            Error = "Write the recovery key down (or print it), then tick the box.";
            return;
        }

        Error = string.Empty;
        WordChecks.Clear();
        foreach (var p in _positions(3, RecoveryWords.Count))
        {
            WordChecks.Add(new WordCheck(p));
        }

        Step = OnboardingStep.ConfirmRecoveryKey;
    }

    /// <summary>Back to the key (to look again).</summary>
    [RelayCommand]
    private void ShowRecoveryKeyAgain()
    {
        Error = string.Empty;
        Step = OnboardingStep.RecoveryKey;
    }

    /// <summary>Checks the words; once right, the key is forgotten here and on to the email.</summary>
    [RelayCommand]
    private async Task ConfirmRecoveryKeyAsync()
    {
        await RunAsync(async () =>
        {
            var request = new ConfirmRecoveryKeyRequest();
            request.Words.AddRange(WordChecks.Select(w => new RecoveryWord { Position = (uint)w.Position, Word = w.Text }));
            if (!(await _agent.ConfirmRecoveryKeyAsync(request)).Confirmed)
            {
                Error = "Those words don't match your recovery key. Check them, or look at the key again.";
                return;
            }

            _recoveryKey = string.Empty;
            RecoveryWords.Clear();
            WordChecks.Clear();
            Step = OnboardingStep.VerifyEmail;
        });
    }

    /// <summary>Confirms the email with the token from the link, then signs in with the new account.</summary>
    [RelayCommand]
    private async Task VerifyEmailAsync()
    {
        var token = TokenOf(VerificationToken);
        if (token.Length == 0)
        {
            Error = "Paste the link from the email we sent you.";
            return;
        }

        await RunAsync(async () =>
        {
            await _agent.VerifyEmailAsync(new VerifyEmailRequest { Server = Server.Trim(), Token = token });
            VerificationToken = string.Empty;
            if (Password.Length == 0)
            {
                Step = OnboardingStep.SignIn;
                return;
            }

            var response = await _agent.SignInAsync(new SignInRequest { Server = Server.Trim(), Email = Email.Trim(), Password = Password, DeviceName = DeviceName.Trim() });
            Password = string.Empty;
            if (response.MfaRequired)
            {
                Step = OnboardingStep.Mfa;
                return;
            }

            await SignedInAsync(response.AccountEmail);
        });
    }

    /// <summary>The token in a pasted verification link (the part after '#'), or the text itself.</summary>
    public static string TokenOf(string text)
    {
        var t = (text ?? string.Empty).Trim();
        var hash = t.LastIndexOf('#');
        return hash >= 0 ? t[(hash + 1)..].Trim() : t;
    }

    /// <summary>Opens the folder dialog.</summary>
    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await _picker.PickFolderAsync(Folder.Length > 0 ? Path.GetDirectoryName(Folder) : null) is { } picked)
        {
            Folder = picked;
        }
    }

    /// <summary>Uses <see cref="Folder"/>; on to the selection.</summary>
    [RelayCommand]
    private async Task UseFolderAsync()
    {
        await RunAsync(async () =>
        {
            var chosen = await _agent.ChooseFolderAsync(new ChooseFolderRequest { Path = Folder.Trim() });
            Folder = chosen.Path;
            FolderNote = chosen.ExistingItems switch
            {
                0 => string.Empty,
                1 => "This folder already has 1 item. It will be uploaded and merged with your account.",
                var n => $"This folder already has {n} items. They will be uploaded and merged with your account.",
            };
            await ShowSelectionAsync();
        });
    }

    private async Task ShowSelectionAsync()
    {
        Step = OnboardingStep.Selection;
        RemoteFolders.Clear();
        foreach (var f in await ListWhenReadyAsync(ByteString.Empty))
        {
            RemoteFolders.Add(new RemoteFolderItem(_agent, f, this));
        }

        // One level ahead, so the tree knows which folders open.
        foreach (var item in RemoteFolders)
        {
            await item.LoadChildrenAsync();
        }
    }

    /// <summary>The agent starts the session just after the folder is chosen: wait for it (up to 30 seconds).</summary>
    /// <inheritdoc />
    public async Task<IReadOnlyList<RemoteFolder>> ListWhenReadyAsync(ByteString parent)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return (await _agent.ListRemoteFoldersAsync(new ListRemoteFoldersRequest { ParentId = parent })).Folders;
            }
            catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.FailedPrecondition && attempt < 60)
            {
                await Task.Delay(500).ConfigureAwait(true);
            }
        }
    }

    /// <summary>Starts syncing what was chosen.</summary>
    [RelayCommand]
    private async Task StartSyncAsync()
    {
        if (await RunAsync(async () => await _agent.StartSyncAsync(new StartSyncRequest())))
        {
            Step = OnboardingStep.Finished;
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public Task<bool> RunCallAsync(Func<Task> work) => RunAsync(work);

    private static int[] RandomPositions(int count, int of)
    {
#pragma warning disable CA5394 // which words to check isn't a secret: they're shown on screen
        return [.. Enumerable.Range(1, of).OrderBy(_ => Random.Shared.Next()).Take(Math.Min(count, of)).Order()];
#pragma warning restore CA5394
    }
}

/// <summary>A screen with a tree of the account's folders (onboarding, preferences).</summary>
public interface IFolderTreeHost
{
    /// <summary>Runs a call to the agent, showing its error on the screen; whether it worked.</summary>
    Task<bool> RunCallAsync(Func<Task> work);

    /// <summary>The folders in <paramref name="parent"/> (empty: the top), waiting for the session if it's starting.</summary>
    Task<IReadOnlyList<RemoteFolder>> ListWhenReadyAsync(ByteString parent);
}

/// <summary>A folder in the account, with whether it syncs to this device (excluded folders stay on the server only).</summary>
public sealed partial class RemoteFolderItem : ObservableObject
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFolderTreeHost _owner;
    private bool _loaded;
    private bool _applying;

    /// <summary>A folder shown in the tree of <paramref name="owner"/>.</summary>
    public RemoteFolderItem(AgentService.AgentServiceClient agent, RemoteFolder folder, IFolderTreeHost owner)
    {
        _agent = agent;
        _owner = owner;
        NodeId = folder.NodeId;
        Name = folder.Name;
        HasFolders = folder.HasFolders;
        _applying = true;
        Included = !folder.Excluded;
        _applying = false;
    }

    /// <summary>The folder's ID.</summary>
    public ByteString NodeId { get; }

    /// <summary>Its name.</summary>
    public string Name { get; }

    /// <summary>Whether it has folders inside.</summary>
    public bool HasFolders { get; }

    /// <summary>The folders inside (loaded when expanded).</summary>
    public ObservableCollection<RemoteFolderItem> Children { get; } = [];

    /// <summary>Whether it syncs to this device.</summary>
    [ObservableProperty]
    public partial bool Included { get; set; }

    /// <summary>Expanded in the tree.</summary>
    [ObservableProperty]
    public partial bool Expanded { get; set; }

    partial void OnIncludedChanged(bool value)
    {
        if (_applying)
        {
            return;
        }

        Pending = ApplyAsync(value);
    }

    private async Task ApplyAsync(bool included)
    {
        var ok = await _owner.RunCallAsync(async () => await _agent.SetExcludedAsync(new SetExcludedRequest { NodeId = NodeId, Excluded = !included }));
        if (!ok)
        {
            _applying = true;
            Included = !included; // put the box back as it was
            _applying = false;
        }
    }

    partial void OnExpandedChanged(bool value)
    {
        if (value)
        {
            Pending = LoadGrandchildrenAsync();
        }
    }

    private async Task LoadGrandchildrenAsync()
    {
        await LoadChildrenAsync();
        foreach (var child in Children.ToList())
        {
            await child.LoadChildrenAsync();
        }
    }

    /// <summary>Loads the folders inside.</summary>
    public async Task LoadChildrenAsync()
    {
        if (_loaded || !HasFolders)
        {
            return;
        }

        _loaded = true;
        await _owner.RunCallAsync(async () =>
        {
            foreach (var f in await _owner.ListWhenReadyAsync(NodeId))
            {
                Children.Add(new RemoteFolderItem(_agent, f, _owner));
            }
        });
    }

    /// <summary>The last change or load (tests wait for it).</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;
}
