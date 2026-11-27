using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.ViewModels;

/// <summary>The main window's sections (D-66, F-8.20): the same as the macOS app's sidebar.</summary>
public enum AppSection
{
    /// <summary>Status, transfers, recent activity.</summary>
    Overview,

    /// <summary>Shared with me, shared by me, links.</summary>
    Sharing,

    /// <summary>Conflicts, can't sync, waiting for you.</summary>
    Problems,

    /// <summary>Version history, deleted files, removed from this computer.</summary>
    History,

    /// <summary>Password and recovery, new devices, contacts.</summary>
    Security,
}

/// <summary>
/// The main window once set up (F-8.20): a sidebar of <see cref="AppSection"/>s with badges, and the selected section.
/// Each section's view model lives as long as the session; showing a section loads it again.
/// </summary>
public sealed partial class ShellViewModel : ViewModelBase
{
    /// <summary>The sections, for the sidebar.</summary>
    public static IReadOnlyList<AppSection> Sections { get; } = Enum.GetValues<AppSection>();

    /// <summary>A shell over the given section models.</summary>
    public ShellViewModel(StatusViewModel status, SharingViewModel sharing, ProblemsViewModel problems, SecurityViewModel security)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(sharing);
        ArgumentNullException.ThrowIfNull(problems);
        ArgumentNullException.ThrowIfNull(security);
        Status = status;
        Sharing = sharing;
        Problems = problems;
        Security = security;
        Status.PropertyChanged += OnStatusChanged;
        Sharing.Invitations.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SharingBadge));
        Sharing.SharedWithMe.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SharingBadge));
        Security.Approvals.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SecurityBadge));
    }

    /// <summary>Overview.</summary>
    public StatusViewModel Status { get; }

    /// <summary>Sharing.</summary>
    public SharingViewModel Sharing { get; }

    /// <summary>Problems, and History &amp; trash (one model, two sections).</summary>
    public ProblemsViewModel Problems { get; }

    /// <summary>Security.</summary>
    public SecurityViewModel Security { get; }

    /// <summary>Raised when the user asks for Settings (the window opens them).</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>The section shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsOverview), nameof(IsSharing), nameof(IsProblems), nameof(IsHistory), nameof(IsSecurity))]
    public partial AppSection Section { get; set; }

    /// <summary>The section's title.</summary>
    public string Title => TitleOf(Section);

    /// <summary>A section's name in the sidebar.</summary>
    public static string TitleOf(AppSection section) => section switch
    {
        AppSection.Overview => "Overview",
        AppSection.Sharing => "Sharing",
        AppSection.Problems => "Problems",
        AppSection.History => "History & trash",
        _ => "Security",
    };

    /// <summary>Whether Overview is shown.</summary>
    public bool IsOverview => Section == AppSection.Overview;

    /// <summary>Whether Sharing is shown.</summary>
    public bool IsSharing => Section == AppSection.Sharing;

    /// <summary>Whether Problems is shown.</summary>
    public bool IsProblems => Section == AppSection.Problems;

    /// <summary>Whether History &amp; trash is shown.</summary>
    public bool IsHistory => Section == AppSection.History;

    /// <summary>Whether Security is shown.</summary>
    public bool IsSecurity => Section == AppSection.Security;

    /// <summary>Conflicts, can't-sync items and a held mass delete.</summary>
    public int ProblemsBadge => (int)(Status.Status.Conflicts + Status.Status.Unsyncable) + (Status.Status.State == SyncState.WaitingForConfirmation ? 1 : 0);

    /// <summary>Invitations, and shares paused because their keys changed.</summary>
    public int SharingBadge => Sharing.Invitations.Count + Sharing.SharedWithMe.Count(s => s.KeysChanged);

    /// <summary>Devices waiting for approval.</summary>
    public int SecurityBadge => Security.Approvals.Count;

    /// <summary>The account, for the sidebar's foot.</summary>
    public string AccountEmail => Status.Status.AccountEmail;

    /// <summary>The account's initial.</summary>
    public string Initial => AccountEmail.Length > 0 ? AccountEmail[..1].ToUpperInvariant() : "?";

    /// <summary>What the tray's attention item says, or "" when nothing needs the user.</summary>
    public string AttentionSummary
    {
        get
        {
            var parts = new List<string>();
            if (ProblemsBadge > 0)
            {
                parts.Add(ProblemsBadge == 1 ? "1 problem" : $"{ProblemsBadge} problems");
            }

            if (Sharing.Invitations.Count > 0)
            {
                parts.Add(Sharing.Invitations.Count == 1 ? "1 invitation" : $"{Sharing.Invitations.Count} invitations");
            }

            if (SecurityBadge > 0)
            {
                parts.Add(SecurityBadge == 1 ? "1 device waiting" : $"{SecurityBadge} devices waiting");
            }

            var total = ProblemsBadge + Sharing.Invitations.Count + SecurityBadge;
            return parts.Count == 0 ? string.Empty : string.Join(" and ", parts) + (total == 1 ? " needs you" : " need you");
        }
    }

    /// <summary>The section most in need of the user (for the tray's attention item).</summary>
    public AppSection MostUrgent => ProblemsBadge > 0 ? AppSection.Problems : Sharing.Invitations.Count > 0 ? AppSection.Sharing : SecurityBadge > 0 ? AppSection.Security : AppSection.Overview;

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StatusViewModel.Status))
        {
            OnPropertyChanged(nameof(ProblemsBadge));
            OnPropertyChanged(nameof(AccountEmail));
            OnPropertyChanged(nameof(Initial));
        }
    }

    /// <summary>The section's load (tests wait on it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    partial void OnSectionChanged(AppSection value) => Loading = LoadAsync(value);

    /// <summary>Shows <paramref name="section"/> and loads it (again, if it's already shown).</summary>
    [RelayCommand]
    public async Task ShowAsync(AppSection section)
    {
        if (Section == section)
        {
            Loading = LoadAsync(section);
        }
        else
        {
            Section = section;
        }

        await Loading;
    }

    private async Task LoadAsync(AppSection section)
    {
        switch (section)
        {
            case AppSection.Overview:
                await Status.RefreshActivityAsync(CancellationToken.None);
                break;
            case AppSection.Sharing:
                await Sharing.LoadAsync();
                break;
            case AppSection.Problems:
            case AppSection.History:
                await Problems.LoadAsync();
                break;
            case AppSection.Security:
                await Security.LoadAsync();
                break;
        }
    }

    /// <summary>Reloads what the badges count (invitations, devices waiting).</summary>
    public async Task RefreshBadgesAsync()
    {
        await Sharing.LoadAsync();
        await Security.RefreshApprovalsCommand.ExecuteAsync(null);
    }

    /// <summary>Opens Settings.</summary>
    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);
}
