using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.ViewModels;

/// <summary>Copies text to the clipboard (the window in the app; a list in tests).</summary>
public interface ITextCopier
{
    /// <summary>Puts <paramref name="text"/> on the clipboard.</summary>
    Task CopyAsync(string text);
}

/// <summary>The tabs of the sharing page.</summary>
public enum SharingTab
{
    /// <summary>Invitations and what others share with this account.</summary>
    WithMe,

    /// <summary>Folders this account shares.</summary>
    ByMe,

    /// <summary>Public links.</summary>
    Links,
}

/// <summary>
/// Sharing (F-8.7): invitations and <c>Shared with me</c> (accept, decline, leave, trust new keys after comparing safety
/// numbers), what this account shares (share a folder by email with a permission and expiry, revoke), and public links
/// (make one with a password, expiry and download-only; copy, change, revoke, see who opened it). The agent does it all.
/// </summary>
public sealed partial class SharingViewModel : ViewModelBase
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFolderPicker _folders;
    private readonly IFilePicker? _files;
    private readonly ITextCopier? _copier;

    /// <summary>A received share as the list shows it (tests).</summary>
    internal ReceivedShareItem ItemFor(ReceivedShare share, DateTimeOffset now) => new(share, now, this);

    /// <summary>The page, through <paramref name="agent"/>.</summary>
    public SharingViewModel(AgentService.AgentServiceClient agent, IFolderPicker folders, IFilePicker? files, ITextCopier? copier)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(folders);
        _agent = agent;
        _folders = folders;
        _files = files;
        _copier = copier;
    }


    /// <summary>The clock (expiry dates).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Opens a folder or a URL.</summary>
    public Action<string> OpenPath { get; init; } = StatusViewModel.PlatformOpen;

    /// <summary>The sync folder (paths are shown relative to it).</summary>
    public string SyncRoot { get; private set; } = string.Empty;

    /// <summary>The tab shown.</summary>
    [ObservableProperty]
    public partial SharingTab Tab { get; set; }

    /// <summary><see cref="Tab"/> as the tab control's index.</summary>
    public int TabIndex
    {
        get => (int)Tab;
        set => Tab = (SharingTab)value;
    }

    partial void OnTabChanged(SharingTab value) => OnPropertyChanged(nameof(TabIndex));

    /// <summary>Shares waiting for this account to accept.</summary>
    public ObservableCollection<ReceivedShareItem> Invitations { get; } = [];

    /// <summary>Shares accepted, in <c>Shared with me</c>.</summary>
    public ObservableCollection<ReceivedShareItem> SharedWithMe { get; } = [];

    /// <summary>What this account shares (not ended).</summary>
    public ObservableCollection<OwnedShareItem> SharedByMe { get; } = [];

    /// <summary>Public links, newest first.</summary>
    public ObservableCollection<LinkItem> Links { get; } = [];

    /// <summary>The choices of expiry, in days (0: never).</summary>
    public static IReadOnlyList<string> ExpiryChoices { get; } = ["Never", "In a day", "In a week", "In 30 days"];

    private static readonly int[] ExpiryDays = [0, 1, 7, 30];

    // ---- Share a folder ----

    /// <summary>The folder to share, relative to the sync folder.</summary>
    [ObservableProperty]
    public partial string SharePath { get; set; } = string.Empty;

    /// <summary>Who to share it with.</summary>
    [ObservableProperty]
    public partial string ShareEmail { get; set; } = string.Empty;

    /// <summary>They may edit (otherwise only view).</summary>
    [ObservableProperty]
    public partial bool ShareCanEdit { get; set; }

    /// <summary>They may share it onward.</summary>
    [ObservableProperty]
    public partial bool ShareCanReshare { get; set; }

    /// <summary>An index into <see cref="ExpiryChoices"/>.</summary>
    [ObservableProperty]
    public partial int ShareExpiry { get; set; }

    // ---- Make a link ----

    /// <summary>The file or folder to link to, relative to the sync folder.</summary>
    [ObservableProperty]
    public partial string LinkPath { get; set; } = string.Empty;

    /// <summary>An optional password.</summary>
    [ObservableProperty]
    public partial string LinkPassword { get; set; } = string.Empty;

    /// <summary>An index into <see cref="ExpiryChoices"/>.</summary>
    [ObservableProperty]
    public partial int LinkExpiry { get; set; }

    /// <summary>Viewers can download but not preview.</summary>
    [ObservableProperty]
    public partial bool LinkDownloadOnly { get; set; }

    /// <summary>The link just made (empty otherwise).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewLink))]
    public partial string NewLinkUrl { get; set; } = string.Empty;

    /// <summary>Whether a new link is shown.</summary>
    public bool HasNewLink => NewLinkUrl.Length > 0;

    /// <summary>The outcome of the last action, in words.</summary>
    [ObservableProperty]
    public partial string Done { get; set; } = string.Empty;

    /// <summary>Loads everything.</summary>
    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            SyncRoot = (await _agent.GetStatusAsync(new GetStatusRequest())).SyncRoot;
            await LoadSharesAsync();
            await LoadLinksAsync();
        });
    }

    /// <summary>Opens the page ready to share <paramref name="path"/> (a folder, relative or full).</summary>
    public void PrepareShare(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        SharePath = Relative(path) ?? path;
        ShareEmail = string.Empty;
        Tab = SharingTab.ByMe;
        Error = string.Empty;
        ShareDialogOpen = true;
    }

    /// <summary>Opens the page ready to link to <paramref name="path"/> (relative or full).</summary>
    public void PrepareLink(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        LinkPath = Relative(path) ?? path;
        LinkPassword = string.Empty;
        NewLinkUrl = string.Empty;
        Tab = SharingTab.Links;
        Error = string.Empty;
        LinkDialogOpen = true;
    }

    /// <summary>The "Share folder" dialog is open.</summary>
    [ObservableProperty]
    public partial bool ShareDialogOpen { get; set; }

    /// <summary>The "New link" dialog is open.</summary>
    [ObservableProperty]
    public partial bool LinkDialogOpen { get; set; }

    /// <summary>Opens the "Share folder" dialog, empty.</summary>
    [RelayCommand]
    private void OpenShareDialog() => PrepareShare(string.Empty);

    /// <summary>Opens the "New link" dialog, empty.</summary>
    [RelayCommand]
    private void OpenLinkDialog() => PrepareLink(string.Empty);

    /// <summary>Closes whichever dialog is open.</summary>
    [RelayCommand]
    private void CloseDialog()
    {
        ShareDialogOpen = false;
        LinkDialogOpen = false;
        Error = string.Empty;
    }

    private async Task LoadSharesAsync()
    {
        var now = Time.GetUtcNow();
        Invitations.Clear();
        SharedWithMe.Clear();
        foreach (var s in (await _agent.ListSharesAsync(new ListSharesRequest())).Shares)
        {
            var item = new ReceivedShareItem(s, now, this);
            if (s.Status == ReceivedShareStatus.Pending)
            {
                Invitations.Add(item);
            }
            else if (s.Status == ReceivedShareStatus.Active)
            {
                SharedWithMe.Add(item);
            }
        }

        SharedByMe.Clear();
        foreach (var s in (await _agent.ListOwnedSharesAsync(new ListOwnedSharesRequest())).Shares.Where(s => s.Status != OwnedShareStatus.Ended))
        {
            SharedByMe.Add(new OwnedShareItem(s, now, this));
        }
    }

    private async Task LoadLinksAsync()
    {
        var now = Time.GetUtcNow();
        Links.Clear();
        foreach (var l in (await _agent.ListLinksAsync(new ListLinksRequest())).Links.Where(l => l.Status != LinkStatus.Revoked))
        {
            Links.Add(new LinkItem(l, now, this));
        }
    }

    private long ExpiresAt(int choice) =>
        choice > 0 && choice < ExpiryDays.Length ? Time.GetUtcNow().AddDays(ExpiryDays[choice]).ToUnixTimeSeconds() : 0;

    private string? Relative(string picked)
    {
        if (!Path.IsPathRooted(picked))
        {
            return picked.Replace('\\', '/').Trim('/');
        }

        if (SyncRoot.Length == 0)
        {
            return null;
        }

        var relative = Path.GetRelativePath(SyncRoot, picked);
        return relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative.Replace('\\', '/');
    }

    /// <summary>Picks the folder to share.</summary>
    [RelayCommand]
    private async Task ChooseShareFolderAsync()
    {
        if (await _folders.PickFolderAsync(SyncRoot.Length > 0 ? SyncRoot : null) is not { } picked)
        {
            return;
        }

        if (Relative(picked) is { } relative)
        {
            SharePath = relative;
            Error = string.Empty;
        }
        else
        {
            Error = "Choose a folder inside your DataSynx folder.";
        }
    }

    /// <summary>Shares <see cref="SharePath"/> with <see cref="ShareEmail"/>.</summary>
    [RelayCommand]
    private async Task ShareAsync()
    {
        Done = string.Empty;
        if (SharePath.Trim().Length == 0 || ShareEmail.Trim().Length == 0)
        {
            Error = "Choose a folder and enter the address to share it with.";
            return;
        }

        var email = ShareEmail.Trim();
        var path = SharePath.Trim().Trim('/');
        if (await RunAsync(async () =>
        {
            var r = await _agent.ShareFolderAsync(new ShareFolderRequest
            {
                Path = path,
                Email = email,
                CanEdit = ShareCanEdit,
                CanReshare = ShareCanReshare,
                ExpiresUnixSeconds = ExpiresAt(ShareExpiry),
            });
            Done = r.Invited
                ? $"{email} doesn't have an account yet. They've been emailed an invitation; sharing finishes once they sign up and this computer is online."
                : $"Shared {path} with {email}. Compare this safety number with them to be sure it's really them: {r.SafetyNumber}";
            await LoadSharesAsync();
        }))
        {
            ShareEmail = string.Empty;
            ShareDialogOpen = false;
        }
    }

    /// <summary>Picks a file to link to.</summary>
    [RelayCommand]
    private async Task ChooseLinkFileAsync()
    {
        if (_files is not null && await _files.PickFileAsync(SyncRoot.Length > 0 ? SyncRoot : null) is { } picked)
        {
            SetLinkPath(picked);
        }
    }

    /// <summary>Picks a folder to link to.</summary>
    [RelayCommand]
    private async Task ChooseLinkFolderAsync()
    {
        if (await _folders.PickFolderAsync(SyncRoot.Length > 0 ? SyncRoot : null) is { } picked)
        {
            SetLinkPath(picked);
        }
    }

    private void SetLinkPath(string picked)
    {
        if (Relative(picked) is { } relative)
        {
            LinkPath = relative;
            Error = string.Empty;
        }
        else
        {
            Error = "Choose something inside your DataSynx folder.";
        }
    }

    /// <summary>Makes a link to <see cref="LinkPath"/>.</summary>
    [RelayCommand]
    private async Task CreateLinkAsync()
    {
        Done = string.Empty;
        NewLinkUrl = string.Empty;
        if (LinkPath.Trim().Length == 0)
        {
            Error = "Choose a file or folder to link to.";
            return;
        }

        var hasPassword = LinkPassword.Length > 0;
        if (await RunAsync(async () =>
        {
            var r = await _agent.CreateLinkAsync(new CreateLinkRequest
            {
                Path = LinkPath.Trim().Trim('/'),
                Password = LinkPassword,
                ExpiresUnixSeconds = ExpiresAt(LinkExpiry),
                DownloadOnly = LinkDownloadOnly,
            });
            NewLinkUrl = r.Url;
            await LoadLinksAsync();
        }))
        {
            LinkPassword = string.Empty;
            Done = hasPassword
                ? "Link made. Send the password separately from the link (a different app, or in person)."
                : "Link made. Anyone with it can open what it points to, so share it carefully.";
        }
    }

    /// <summary>Copies the new link.</summary>
    [RelayCommand]
    private Task CopyNewLinkAsync() => CopyAsync(NewLinkUrl);

    internal async Task CopyAsync(string url)
    {
        if (_copier is null || url.Length == 0)
        {
            return;
        }

        await _copier.CopyAsync(url);
        Done = "Link copied.";
    }

    internal async Task AcceptAsync(ReceivedShareItem item)
    {
        await RunAsync(async () =>
        {
            var r = await _agent.AcceptShareAsync(new AcceptShareRequest { ShareId = item.ShareId, Name = item.AcceptName.Trim() });
            Done = $"Accepted. It's in {r.MountPath}.";
            await LoadSharesAsync();
        });
    }

    internal async Task DeclineAsync(ReceivedShareItem item, bool leaving)
    {
        await RunAsync(async () =>
        {
            await _agent.DeclineShareAsync(new DeclineShareRequest { ShareId = item.ShareId });
            Done = leaving ? "Left. Its folder was removed from this computer; the owner's copy is untouched." : "Declined.";
            await LoadSharesAsync();
        });
    }

    internal async Task TrustKeysAsync(ReceivedShareItem item)
    {
        await RunAsync(async () =>
        {
            var r = await _agent.TrustNewKeysAsync(new TrustNewKeysRequest { ShareId = item.ShareId });
            Done = $"Trusting {item.Granter}'s new keys. Safety number: {r.SafetyNumber}";
            await LoadSharesAsync();
        });
    }

    internal void Open(ReceivedShareItem item)
    {
        if (item.MountPath.Length > 0)
        {
            OpenPath(Path.Combine(SyncRoot, item.MountPath));
        }
    }

    internal async Task RevokeShareAsync(OwnedShareItem item)
    {
        await RunAsync(async () =>
        {
            var r = await _agent.RevokeShareAsync(new RevokeShareRequest { ShareId = item.ShareId });
            Done = string.Join(" ", new[] { $"Stopped sharing with {item.Recipient}." }.Concat(r.Notes));
            await LoadSharesAsync();
            await LoadLinksAsync();
        });
    }

    internal async Task SetDownloadOnlyAsync(LinkItem item, bool downloadOnly)
    {
        await RunAsync(async () =>
        {
            await _agent.UpdateLinkAsync(new UpdateLinkRequest { LinkId = item.LinkId, ExpiresUnixSeconds = item.ExpiresUnixSeconds, DownloadOnly = downloadOnly });
            await LoadLinksAsync();
        });
    }

    internal async Task RevokeLinkAsync(LinkItem item)
    {
        await RunAsync(async () =>
        {
            await _agent.RevokeLinkAsync(new RevokeLinkRequest { LinkId = item.LinkId });
            Done = $"The link to {item.Name} no longer works.";
            if (NewLinkUrl == item.Url)
            {
                NewLinkUrl = string.Empty;
            }

            await LoadLinksAsync();
        });
    }

    internal async Task LoadAccessLogAsync(LinkItem item)
    {
        await RunAsync(async () =>
        {
            var now = Time.GetUtcNow();
            item.Accesses.Clear();
            foreach (var e in (await _agent.GetLinkAccessLogAsync(new GetLinkAccessLogRequest { LinkId = item.LinkId })).Entries)
            {
                var detail = string.Join(" · ", new[] { ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(e.AtUnixSeconds)), e.IpPrefix, e.Client, e.Bytes > 0 ? $"{StatusViewModel.Size(e.Bytes)} downloaded" : string.Empty }.Where(p => p.Length > 0));
                item.Accesses.Add(detail);
            }

            if (item.Accesses.Count == 0)
            {
                item.Accesses.Add("Nobody has opened it yet.");
            }
        });
    }

    /// <summary>"never expires", "expires 1 Dec 2026", "expired".</summary>
    internal static string Expiry(long unixSeconds, DateTimeOffset now) => unixSeconds switch
    {
        0 => "never expires",
        _ when DateTimeOffset.FromUnixTimeSeconds(unixSeconds) <= now => "expired",
        _ => "expires " + DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToString("d MMM yyyy", CultureInfo.InvariantCulture),
    };

}

/// <summary>A share this account received.</summary>
public sealed partial class ReceivedShareItem : ObservableObject
{
    private readonly SharingViewModel _owner;

    internal ReceivedShareItem(ReceivedShare s, DateTimeOffset now, SharingViewModel owner)
    {
        _owner = owner;
        ShareId = s.ShareId;
        Granter = s.GranterEmail;
        MountPath = s.MountPath;
        SafetyNumber = s.SafetyNumber;
        KeysChanged = s.KeysChanged;
        var what = s.Folder ? "a folder" : "a file";
        Title = s.GranterEmail.Length > 0 && s.GranterEmail != s.OwnerEmail ? $"{s.GranterEmail} shared {what} of {s.OwnerEmail}'s" : $"{s.OwnerEmail} shared {what}";
        Detail = string.Join(" · ", new[]
        {
            s.CanEdit ? "you can edit" : "you can view",
            s.CanReshare ? "you can share it onward" : string.Empty,
            SharingViewModel.Expiry(s.ExpiresUnixSeconds, now),
            s.Verified ? "safety number compared" : string.Empty,
        }.Where(p => p.Length > 0));
        if (s.AccountDeletionUnixSeconds > 0)
        {
            var who = s.GranterEmail.Length > 0 ? s.GranterEmail : s.OwnerEmail;
            Leaving = $"{who} is deleting their account. This {(s.Folder ? "folder" : "file")} is paused, and on {OnboardingViewModel.LongDay(DateTimeOffset.FromUnixTimeSeconds(s.AccountDeletionUnixSeconds))} it stops being shared with you. Copy anything you want to keep into your own folders before then.";
        }
    }

    /// <summary>The owner (or whoever shared it) is deleting their account (F-3.9): what to tell the user; empty otherwise.</summary>
    public string Leaving { get; } = string.Empty;

    /// <summary>Whether <see cref="Leaving"/> has anything to say.</summary>
    public bool IsLeaving => Leaving.Length > 0;

    /// <summary>The share.</summary>
    public ByteString ShareId { get; }

    /// <summary>Who shared it.</summary>
    public string Granter { get; }

    /// <summary>"ana@example.com shared a folder".</summary>
    public string Title { get; }

    /// <summary>"you can edit · never expires".</summary>
    public string Detail { get; }

    /// <summary>Where it is in the sync folder (accepted ones).</summary>
    public string MountPath { get; }

    /// <summary>To compare with the granter.</summary>
    public string SafetyNumber { get; }

    /// <summary>The granter's keys changed since this device pinned them: compare before trusting.</summary>
    public bool KeysChanged { get; }

    /// <summary>The folder's name in <c>Shared with me</c> (empty: the owner's address).</summary>
    [ObservableProperty]
    public partial string AcceptName { get; set; } = string.Empty;

    /// <summary>Accept.</summary>
    [RelayCommand]
    private Task AcceptAsync() => _owner.AcceptAsync(this);

    /// <summary>Decline an invitation.</summary>
    [RelayCommand]
    private Task DeclineAsync() => _owner.DeclineAsync(this, leaving: false);

    /// <summary>Leave an accepted share.</summary>
    [RelayCommand]
    private Task LeaveAsync() => _owner.DeclineAsync(this, leaving: true);

    /// <summary>The safety numbers match: trust the granter's new keys.</summary>
    [RelayCommand]
    private Task TrustKeysAsync() => _owner.TrustKeysAsync(this);

    /// <summary>Open its folder.</summary>
    [RelayCommand]
    private void Open() => _owner.Open(this);
}

/// <summary>A share of this account's files.</summary>
public sealed partial class OwnedShareItem
{
    private readonly SharingViewModel _owner;

    internal OwnedShareItem(OwnedShare s, DateTimeOffset now, SharingViewModel owner)
    {
        _owner = owner;
        ShareId = s.ShareId;
        Recipient = s.RecipientEmail;
        Path = s.Path.Length > 0 ? s.Path : "(not on this computer)";
        Detail = string.Join(" · ", new[]
        {
            s.RecipientEmail,
            s.CanEdit ? "can edit" : "can view",
            s.CanReshare ? "can share onward" : string.Empty,
            s.Status switch
            {
                OwnedShareStatus.Invited => "invited (no account yet)",
                OwnedShareStatus.Pending => "not accepted yet",
                _ => string.Empty,
            },
            SharingViewModel.Expiry(s.ExpiresUnixSeconds, now),
            s.ByMe ? string.Empty : "shared onward by a recipient",
        }.Where(p => p.Length > 0));
    }

    /// <summary>The share.</summary>
    public ByteString ShareId { get; }

    /// <summary>Who it's shared with.</summary>
    public string Recipient { get; }

    /// <summary>What's shared.</summary>
    public string Path { get; }

    /// <summary>"ana@example.com · can edit · never expires".</summary>
    public string Detail { get; }

    /// <summary>Stop sharing.</summary>
    [RelayCommand]
    private Task RevokeAsync() => _owner.RevokeShareAsync(this);
}

/// <summary>A public link.</summary>
public sealed partial class LinkItem
{
    private readonly SharingViewModel _owner;

    internal LinkItem(PublicLink l, DateTimeOffset now, SharingViewModel owner)
    {
        _owner = owner;
        LinkId = l.LinkId;
        Url = l.Url;
        ExpiresUnixSeconds = l.ExpiresUnixSeconds;
        DownloadOnly = l.DownloadOnly;
        Name = l.Path.Length > 0 ? l.Path : "(not on this computer)";
        Detail = string.Join(" · ", new[]
        {
            l.Folder ? "folder" : "file",
            l.PasswordProtected ? "password" : string.Empty,
            l.DownloadOnly ? "download only" : string.Empty,
            SharingViewModel.Expiry(l.ExpiresUnixSeconds, now),
            l.Opens == 1 ? "opened once" : $"opened {l.Opens} times",
        }.Where(p => p.Length > 0));
        Problem = l.Status switch
        {
            LinkStatus.Expired => "Expired: it opens nothing. Revoke it, or make a new one.",
            LinkStatus.TakenDown => "Taken down by the service's operators: it opens nothing.",
            LinkStatus.NeedsNewAddress => "Stopped working when the folder got a new key (a share of it ended). Make a new link.",
            _ when l.Url.Length == 0 => "Made on another device: its address is only there.",
            _ => string.Empty,
        };
    }

    /// <summary>The link.</summary>
    public ByteString LinkId { get; }

    /// <summary>Its address (empty if this device doesn't have it).</summary>
    public string Url { get; }

    /// <summary>Whether it can be copied.</summary>
    public bool HasUrl => Url.Length > 0;

    /// <summary>What it opens.</summary>
    public string Name { get; }

    /// <summary>"folder · password · expires 1 Dec 2026 · opened 3 times".</summary>
    public string Detail { get; }

    /// <summary>Why it doesn't work (empty if it does).</summary>
    public string Problem { get; }

    /// <summary>Whether there's a problem.</summary>
    public bool HasProblem => Problem.Length > 0;

    /// <summary>When it expires (0: never).</summary>
    public long ExpiresUnixSeconds { get; }

    /// <summary>Download only.</summary>
    public bool DownloadOnly { get; }

    /// <summary>"Allow previews" or "Download only".</summary>
    public string DownloadOnlyToggle => DownloadOnly ? "Allow previews" : "Make download-only";

    /// <summary>Who opened it, once asked for.</summary>
    public ObservableCollection<string> Accesses { get; } = [];

    /// <summary>Copy the address.</summary>
    [RelayCommand]
    private Task CopyAsync() => _owner.CopyAsync(Url);

    /// <summary>Switch download-only.</summary>
    [RelayCommand]
    private Task ToggleDownloadOnlyAsync() => _owner.SetDownloadOnlyAsync(this, !DownloadOnly);

    /// <summary>End it.</summary>
    [RelayCommand]
    private Task RevokeAsync() => _owner.RevokeLinkAsync(this);

    /// <summary>Who opened it.</summary>
    [RelayCommand]
    private Task ShowAccessesAsync() => _owner.LoadAccessLogAsync(this);
}
