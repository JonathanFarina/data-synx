using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// Security (F-8.6): recent security events, changing the password, replacing the recovery key, approving a new device
/// after comparing its phrase, and the contacts whose keys are pinned, with their safety numbers. The agent changes the
/// keys; this only asks and shows.
/// </summary>
public sealed partial class SecurityViewModel : ViewModelBase
{
    private readonly AgentService.AgentServiceClient _agent;

    /// <summary>The page, through <paramref name="agent"/>.</summary>
    public SecurityViewModel(AgentService.AgentServiceClient agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agent = agent;
    }


    /// <summary>The clock ("2 hours ago").</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The account.</summary>
    [ObservableProperty]
    public partial string AccountEmail { get; set; } = string.Empty;

    /// <summary>"Two-step verification is on (8 backup codes left)".</summary>
    [ObservableProperty]
    public partial string Mfa { get; set; } = string.Empty;

    /// <summary>Recent security events.</summary>
    public ObservableCollection<SecurityEventItem> Events { get; } = [];

    /// <summary>The current password (for changing it or replacing the recovery key).</summary>
    [ObservableProperty]
    public partial string CurrentPassword { get; set; } = string.Empty;

    /// <summary>The new password.</summary>
    [ObservableProperty]
    public partial string NewPassword { get; set; } = string.Empty;

    /// <summary>The new password again.</summary>
    [ObservableProperty]
    public partial string NewPasswordAgain { get; set; } = string.Empty;

    /// <summary>The new recovery key, shown once (empty otherwise).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewRecoveryKey))]
    public partial string NewRecoveryKey { get; set; } = string.Empty;

    /// <summary>Whether a new recovery key is being shown.</summary>
    public bool HasNewRecoveryKey => NewRecoveryKey.Length > 0;

    /// <summary>New devices waiting for approval.</summary>
    public ObservableCollection<ApprovalItem> Approvals { get; } = [];

    /// <summary>People whose keys are pinned here.</summary>
    public ObservableCollection<ContactItem> Contacts { get; } = [];

    /// <summary>The outcome of the last action, in words.</summary>
    [ObservableProperty]
    public partial string Done { get; set; } = string.Empty;

    /// <summary>Loads everything.</summary>
    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            var overview = await _agent.GetSecurityAsync(new GetSecurityRequest());
            AccountEmail = overview.AccountEmail;
            Mfa = overview.MfaEnabled
                ? $"Two-step verification is on ({overview.BackupCodesRemaining} backup codes left)."
                : "Two-step verification is off. Turn it on from the web app for stronger protection.";
            var now = Time.GetUtcNow();
            Events.Clear();
            foreach (var e in overview.Events)
            {
                Events.Add(new SecurityEventItem(e, now));
            }

            await LoadApprovalsAsync();
            Contacts.Clear();
            foreach (var c in (await _agent.ListContactsAsync(new ListContactsRequest())).Contacts)
            {
                Contacts.Add(new ContactItem(c, this));
            }
        });
    }

    private async Task LoadApprovalsAsync()
    {
        Approvals.Clear();
        var now = Time.GetUtcNow();
        foreach (var a in (await _agent.ListDeviceApprovalsAsync(new ListDeviceApprovalsRequest())).Requests)
        {
            Approvals.Add(new ApprovalItem(a, now, this));
        }
    }

    /// <summary>Checks for new devices waiting.</summary>
    [RelayCommand]
    private Task<bool> RefreshApprovalsAsync() => RunAsync(LoadApprovalsAsync);

    /// <summary>Changes the password.</summary>
    /// <summary>The tab shown (0 password and recovery, 1 new devices, 2 contacts).</summary>
    [ObservableProperty]
    public partial int Tab { get; set; }

    /// <summary>The "Change password" dialog is open.</summary>
    [ObservableProperty]
    public partial bool PasswordDialogOpen { get; set; }

    /// <summary>The "New recovery key" dialog is open.</summary>
    [ObservableProperty]
    public partial bool RecoveryDialogOpen { get; set; }

    /// <summary>Opens the "Change password" dialog.</summary>
    [RelayCommand]
    private void OpenPasswordDialog()
    {
        Error = Done = string.Empty;
        CurrentPassword = NewPassword = NewPasswordAgain = string.Empty;
        PasswordDialogOpen = true;
    }

    /// <summary>Opens the "New recovery key" dialog (it asks for the password first).</summary>
    [RelayCommand]
    private void OpenRecoveryDialog()
    {
        Error = Done = string.Empty;
        CurrentPassword = string.Empty;
        RecoveryDialogOpen = true;
    }

    /// <summary>Closes the open dialog, forgetting what was typed (not while a new key is shown: it must be written down).</summary>
    [RelayCommand]
    private void CloseDialog()
    {
        if (HasNewRecoveryKey)
        {
            return;
        }

        CurrentPassword = NewPassword = NewPasswordAgain = string.Empty;
        PasswordDialogOpen = RecoveryDialogOpen = false;
        Error = string.Empty;
    }

    [RelayCommand]
    private async Task ChangePasswordAsync()
    {
        Done = string.Empty;
        if (NewPassword != NewPasswordAgain)
        {
            Error = "The new passwords don't match.";
            return;
        }

        if (await RunAsync(async () => await _agent.ChangePasswordAsync(new ChangePasswordRequest { CurrentPassword = CurrentPassword, NewPassword = NewPassword })))
        {
            CurrentPassword = NewPassword = NewPasswordAgain = string.Empty;
            PasswordDialogOpen = false;
            Done = "Password changed. Your other devices were signed out: sign in there with the new password.";
        }
    }

    /// <summary>Makes a new recovery key (the old one stops working).</summary>
    [RelayCommand]
    private async Task ReplaceRecoveryKeyAsync()
    {
        Done = string.Empty;
        await RunAsync(async () =>
        {
            NewRecoveryKey = (await _agent.ReplaceRecoveryKeyAsync(new ReplaceRecoveryKeyRequest { CurrentPassword = CurrentPassword })).RecoveryKey;
            CurrentPassword = string.Empty;
            Done = "Write the new recovery key down. The old one no longer works.";
        });
    }

    /// <summary>The new key is written down: stop showing it.</summary>
    [RelayCommand]
    private void RecoveryKeyWritten()
    {
        NewRecoveryKey = string.Empty;
        RecoveryDialogOpen = false;
        Done = "Recovery key replaced.";
    }

    internal async Task DecideAsync(ApprovalItem item, bool approve)
    {
        if (await RunAsync(async () =>
        {
            if (approve)
            {
                await _agent.ApproveDeviceAsync(new ApproveDeviceRequest { RequestId = item.RequestId });
            }
            else
            {
                await _agent.DenyDeviceAsync(new DenyDeviceRequest { RequestId = item.RequestId });
            }
        }))
        {
            Approvals.Remove(item);
            Done = approve ? "Approved. The new device can now open your files." : "Refused.";
        }
    }

    internal async Task MarkVerifiedAsync(ContactItem contact)
    {
        if (await RunAsync(async () => await _agent.MarkContactVerifiedAsync(new MarkContactVerifiedRequest { AccountId = contact.AccountId })))
        {
            contact.Verified = true;
        }
    }

}

/// <summary>A security event.</summary>
public sealed class SecurityEventItem(AccountSecurityEvent e, DateTimeOffset now)
{
    /// <summary>What happened.</summary>
    public string Description { get; } = (e ?? throw new ArgumentNullException(nameof(e))).Description;

    /// <summary>"Jon's Mac · 203.0.113.0/24 · 2 hours ago".</summary>
    public string Detail { get; } = string.Join(" · ", new[] { e.Device, e.IpPrefix, ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(e.AtUnixSeconds)) }.Where(p => p.Length > 0));
}

/// <summary>A new device asking to join.</summary>
public sealed partial class ApprovalItem
{
    private readonly SecurityViewModel _owner;

    internal ApprovalItem(DeviceApprovalRequest r, DateTimeOffset now, SecurityViewModel owner)
    {
        _owner = owner;
        RequestId = r.RequestId;
        Phrase = r.Phrase;
        Detail = $"{r.Platform} · asked {ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(r.CreatedUnixSeconds))}";
    }

    /// <summary>The request.</summary>
    public ByteString RequestId { get; }

    /// <summary>The phrase to compare with the one on the new device.</summary>
    public string Phrase { get; }

    /// <summary>The phrase's words, one per box.</summary>
    public IReadOnlyList<string> Words => Phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>"Mac · asked just now".</summary>
    public string Detail { get; }

    /// <summary>The phrases match: approve.</summary>
    [RelayCommand]
    private Task ApproveAsync() => _owner.DecideAsync(this, approve: true);

    /// <summary>Refuse.</summary>
    [RelayCommand]
    private Task DenyAsync() => _owner.DecideAsync(this, approve: false);
}

/// <summary>Someone whose keys are pinned here.</summary>
public sealed partial class ContactItem : ObservableObject
{
    private readonly SecurityViewModel _owner;

    internal ContactItem(Contact c, SecurityViewModel owner)
    {
        _owner = owner;
        AccountId = c.AccountId;
        Email = c.Email;
        SafetyNumber = c.SafetyNumber;
        Verified = c.Verified;
    }

    /// <summary>Their account.</summary>
    public ByteString AccountId { get; }

    /// <summary>Their address.</summary>
    public string Email { get; }

    /// <summary>The number to compare with theirs.</summary>
    public string SafetyNumber { get; }

    /// <summary>Compared and marked here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotVerified))]
    public partial bool Verified { get; set; }

    /// <summary>Not compared yet.</summary>
    public bool NotVerified => !Verified;

    /// <summary>The numbers match.</summary>
    [RelayCommand]
    private Task MarkVerifiedAsync() => _owner.MarkVerifiedAsync(this);
}
