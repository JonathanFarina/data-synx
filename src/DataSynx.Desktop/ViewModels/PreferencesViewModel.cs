using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// Preferences (F-8.4): general (start at login, pausing on battery or a metered connection), account (devices:
/// rename, revoke; sign out), sync (move the folder, what syncs, names never synced) and network (bandwidth limits,
/// proxy). The background agent keeps and applies them; this edits a copy and saves it whole.
/// </summary>
public sealed partial class PreferencesViewModel : ViewModelBase, IFolderTreeHost
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFolderPicker _picker;
    private readonly string? _appPath;
    private Preferences _loaded = new();

    /// <summary>Preferences through <paramref name="agent"/>.</summary>
    /// <param name="agent">The background agent's local API.</param>
    /// <param name="picker">The folder dialog (for moving the folder).</param>
    /// <param name="appPath">This app's executable, started at login with the agent.</param>
    public PreferencesViewModel(AgentService.AgentServiceClient agent, IFolderPicker picker, string? appPath)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(picker);
        _agent = agent;
        _picker = picker;
        _appPath = appPath;
    }


    /// <summary>Raised after signing out here.</summary>
    public event EventHandler? SignedOut;

    // ---- general ----

    /// <summary>Start DataSynx at login.</summary>
    [ObservableProperty]
    public partial bool StartAtLogin { get; set; }

    /// <summary>Pause while on battery power.</summary>
    [ObservableProperty]
    public partial bool PauseOnBattery { get; set; }

    /// <summary>Send crash reports and usage counts (opt-in; no names, paths or content).</summary>
    [ObservableProperty]
    public partial bool ShareDiagnostics { get; set; }

    /// <summary>Pause on a metered connection.</summary>
    [ObservableProperty]
    public partial bool PauseOnMetered { get; set; }

    /// <summary>This device can tell when it's on battery.</summary>
    [ObservableProperty]
    public partial bool BatterySupported { get; set; }

    /// <summary>This device can tell when its connection is metered.</summary>
    [ObservableProperty]
    public partial bool MeteredSupported { get; set; }

    // ---- network ----

    /// <summary>Upload limit in KB/s; empty or 0: none.</summary>
    [ObservableProperty]
    public partial string UploadLimit { get; set; } = string.Empty;

    /// <summary>Download limit in KB/s; empty or 0: none.</summary>
    [ObservableProperty]
    public partial string DownloadLimit { get; set; } = string.Empty;

    /// <summary>Proxy: the system's settings.</summary>
    [ObservableProperty]
    public partial bool ProxySystem { get; set; } = true;

    /// <summary>Proxy: none.</summary>
    [ObservableProperty]
    public partial bool ProxyNone { get; set; }

    /// <summary>Proxy: the one in <see cref="ProxyUrl"/>.</summary>
    [ObservableProperty]
    public partial bool ProxyManual { get; set; }

    /// <summary>The manual proxy's address.</summary>
    [ObservableProperty]
    public partial string ProxyUrl { get; set; } = string.Empty;

    // ---- sync ----

    /// <summary>Names never synced, one per line.</summary>
    [ObservableProperty]
    public partial string IgnorePatterns { get; set; } = string.Empty;

    /// <summary>The sync folder.</summary>
    [ObservableProperty]
    public partial string Folder { get; set; } = string.Empty;

    /// <summary>The account's folders, with whether each syncs here.</summary>
    public ObservableCollection<RemoteFolderItem> RemoteFolders { get; } = [];

    // ---- account ----

    /// <summary>The account.</summary>
    [ObservableProperty]
    public partial string AccountEmail { get; set; } = string.Empty;

    /// <summary>The server this device uses.</summary>
    [ObservableProperty]
    public partial string Server { get; set; } = string.Empty;

    /// <summary>The tab shown (0 general, 1 account, 2 devices, 3 sync, 4 network).</summary>
    [ObservableProperty]
    public partial int Tab { get; set; }

    /// <summary>Asked to sign out once: the next press does it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignOutLabel))]
    public partial bool ConfirmingSignOut { get; set; }

    /// <summary>The sign-out button's label.</summary>
    public string SignOutLabel => ConfirmingSignOut ? "Sign out: your files stay here" : "Sign out…";

    /// <summary>The account's devices.</summary>
    public ObservableCollection<DeviceItem> Devices { get; } = [];

    /// <summary>A confirmation after saving (empty otherwise).</summary>
    [ObservableProperty]
    public partial string Saved { get; set; } = string.Empty;

    /// <summary>The clock (for "last seen").</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Loads everything.</summary>
    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            Show(await _agent.GetPreferencesAsync(new GetPreferencesRequest()));
            var setup = await _agent.GetSetupAsync(new GetSetupRequest());
            Folder = setup.Folder;
            AccountEmail = setup.AccountEmail;
            Server = setup.Server;
        });
        await LoadDevicesAsync();
        await LoadFoldersAsync();
    }

    private bool _showing;
    private bool _shown;

    private void Show(Preferences p)
    {
        _showing = true;
        try
        {
            ShowValues(p);
        }
        finally
        {
            _showing = false;
            _shown = true;
        }
    }

    private void ShowValues(Preferences p)
    {
        _loaded = p;
        StartAtLogin = p.StartAtLogin;
        PauseOnBattery = p.PauseOnBattery;
        PauseOnMetered = p.PauseOnMetered;
        ShareDiagnostics = p.ShareDiagnostics;
        BatterySupported = p.BatterySupported;
        MeteredSupported = p.MeteredSupported;
        UploadLimit = Mb(p.UploadLimitBytesPerSecond);
        DownloadLimit = Mb(p.DownloadLimitBytesPerSecond);
        ProxySystem = p.ProxyMode is ProxyMode.System or ProxyMode.Unspecified;
        ProxyNone = p.ProxyMode == ProxyMode.None;
        ProxyManual = p.ProxyMode == ProxyMode.Manual;
        ProxyUrl = p.ProxyUrl;
        IgnorePatterns = string.Join('\n', p.IgnorePatterns);

        static string Mb(ulong bytes) => bytes == 0 ? string.Empty : (bytes / 1e6).ToString("0.##", CultureInfo.CurrentCulture);
    }

    // Changes apply as they're made (D-66, F-8.20): a switch or a choice at once; a text box when it's left (the view
    // runs SaveCommand then).
    partial void OnStartAtLoginChanged(bool value) => Apply();

    partial void OnPauseOnBatteryChanged(bool value) => Apply();

    partial void OnPauseOnMeteredChanged(bool value) => Apply();

    partial void OnShareDiagnosticsChanged(bool value) => Apply();

    partial void OnProxySystemChanged(bool value)
    {
        if (value)
        {
            Apply();
        }
    }

    partial void OnProxyNoneChanged(bool value)
    {
        if (value)
        {
            Apply();
        }
    }

    partial void OnProxyManualChanged(bool value)
    {
        if (value && ProxyUrl.Trim().Length > 0)
        {
            Apply(); // without an address yet, it applies once one is entered
        }
    }

    private void Apply()
    {
        if (!_showing && _shown)
        {
            Applying = SaveAsync();
        }
    }

    /// <summary>The last change being applied (tests wait on it).</summary>
    public Task Applying { get; private set; } = Task.CompletedTask;

    private async Task LoadDevicesAsync()
    {
        await RunAsync(async () =>
        {
            var list = await _agent.ListAccountDevicesAsync(new ListAccountDevicesRequest());
            Devices.Clear();
            var now = Time.GetUtcNow();
            foreach (var d in list.Devices)
            {
                Devices.Add(new DeviceItem(d, now, this));
            }
        });
    }

    private async Task LoadFoldersAsync()
    {
        RemoteFolders.Clear();
        await RunAsync(async () =>
        {
            foreach (var f in await ListWhenReadyAsync(ByteString.Empty))
            {
                RemoteFolders.Add(new RemoteFolderItem(_agent, f, this));
            }

            foreach (var item in RemoteFolders)
            {
                await item.LoadChildrenAsync();
            }
        });
    }

    /// <inheritdoc />
    public Task<bool> RunCallAsync(Func<Task> work) => RunAsync(work);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemoteFolder>> ListWhenReadyAsync(ByteString parent) =>
        (await _agent.ListRemoteFoldersAsync(new ListRemoteFoldersRequest { ParentId = parent })).Folders;

    /// <summary>Applies the general, sync and network settings (the whole set). Refused, the controls go back to what the agent has.</summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        Saved = string.Empty;
        if (!TryLimit(UploadLimit, out var up) || !TryLimit(DownloadLimit, out var down))
        {
            Error = "Speed limits are numbers of MB/s above 0 (leave empty for no limit).";
            return;
        }

        if (ProxyManual && ProxyUrl.Trim().Length == 0)
        {
            return; // applied once an address is entered
        }

        var request = new Preferences
        {
            StartAtLogin = StartAtLogin,
            PauseOnBattery = PauseOnBattery,
            PauseOnMetered = PauseOnMetered,
            ShareDiagnostics = ShareDiagnostics,
            UploadLimitBytesPerSecond = up,
            DownloadLimitBytesPerSecond = down,
            ProxyMode = ProxyManual ? ProxyMode.Manual : ProxyNone ? ProxyMode.None : ProxyMode.System,
            ProxyUrl = ProxyManual ? ProxyUrl.Trim() : string.Empty,
            AppPath = _appPath ?? _loaded.AppPath,
        };
        request.IgnorePatterns.AddRange(IgnorePatterns.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
        if (await RunAsync(async () => Show(await _agent.SetPreferencesAsync(request))))
        {
            Saved = "Saved.";
        }
        else
        {
            var error = Error;
            Show(_loaded); // put the controls back as the agent has them
            Error = error;
        }
    }

    /// <summary>A speed limit in MB/s (empty: none) as bytes per second.</summary>
    private static bool TryLimit(string text, out ulong bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var mb) || mb <= 0 || mb > 1_000_000)
        {
            return false;
        }

        bytes = (ulong)Math.Round(mb * 1_000_000m);
        return true;
    }

    /// <summary>Moves the sync folder to a place the user picks (with the folder's name kept).</summary>
    [RelayCommand]
    private async Task MoveFolderAsync()
    {
        if (await _picker.PickFolderAsync(Path.GetDirectoryName(Folder)) is not { } parent)
        {
            return;
        }

        var target = Path.Combine(parent, Path.GetFileName(Folder));
        Saved = string.Empty;
        await RunAsync(async () =>
        {
            Folder = (await _agent.MoveFolderAsync(new MoveFolderRequest { Path = target })).Path;
            Saved = "Moved. Syncing continues from the new place.";
        });
    }

    /// <summary>Signs this device out (the files stay).</summary>
    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (!ConfirmingSignOut)
        {
            ConfirmingSignOut = true;
            return;
        }

        ConfirmingSignOut = false;
        if (await RunAsync(async () => await _agent.SignOutAsync(new SignOutRequest())))
        {
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
    }


    internal async Task RenameAsync(DeviceItem device, string name)
    {
        if (await RunAsync(async () => await _agent.RenameAccountDeviceAsync(new RenameAccountDeviceRequest { DeviceId = device.DeviceId, Name = name })))
        {
            await LoadDevicesAsync();
        }
    }

    internal async Task RevokeAsync(DeviceItem device)
    {
        if (await RunAsync(async () => await _agent.RevokeAccountDeviceAsync(new RevokeAccountDeviceRequest { DeviceId = device.DeviceId })))
        {
            await LoadDevicesAsync();
        }
    }
}

/// <summary>One of the account's devices, with rename and (for another device) revoke.</summary>
public sealed partial class DeviceItem : ObservableObject
{
    private readonly PreferencesViewModel _owner;

    internal DeviceItem(AccountDevice device, DateTimeOffset now, PreferencesViewModel owner)
    {
        _owner = owner;
        DeviceId = device.DeviceId;
        Name = device.Name;
        NewName = device.Name;
        Current = device.Current;
        Seen = device.Current ? "This device"
            : device.LastSeenUnixSeconds == 0 ? "Never seen"
            : "Last seen " + ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(device.LastSeenUnixSeconds));
    }

    /// <summary>Its ID.</summary>
    public ByteString DeviceId { get; }

    /// <summary>Its name.</summary>
    public string Name { get; }

    /// <summary>This device.</summary>
    public bool Current { get; }

    /// <summary>Another device (can be revoked).</summary>
    public bool Other => !Current;

    /// <summary>"This device", "Last seen 2 days ago".</summary>
    public string Seen { get; }

    /// <summary>The name being typed.</summary>
    [ObservableProperty]
    public partial string NewName { get; set; }

    /// <summary>Renames it to <see cref="NewName"/>.</summary>
    [RelayCommand]
    private Task RenameAsync() => _owner.RenameAsync(this, NewName);

    /// <summary>Revoking was asked once: the button now asks to confirm.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RevokeLabel))]
    public partial bool ConfirmingRevoke { get; set; }

    /// <summary>"Revoke…" then "Revoke — are you sure?".</summary>
    public string RevokeLabel => ConfirmingRevoke ? "Revoke it: it stops syncing at once" : "Revoke…";

    /// <summary>Revokes it, on the second press.</summary>
    [RelayCommand]
    private async Task RevokeAsync()
    {
        if (!ConfirmingRevoke)
        {
            ConfirmingRevoke = true;
            return;
        }

        ConfirmingRevoke = false;
        await _owner.RevokeAsync(this);
    }
}
