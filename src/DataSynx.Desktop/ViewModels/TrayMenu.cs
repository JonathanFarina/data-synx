using System.ComponentModel;
using Avalonia.Controls;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// The tray menu (F-8.3, F-8.20): what the macOS app's menu-bar panel shows, as a menu: the status and transfers, what
/// needs the user (opening that section), the recent activity, then open the folder, pause or resume, open DataSynx,
/// Settings, and quit. During onboarding it offers only "Set up DataSynx…". The icon's state (<see cref="IconKind"/>)
/// follows the status.
/// </summary>
public sealed class TrayMenu : IDisposable
{
    private readonly MainWindowViewModel _main;
    private readonly Action _showWindow;
    private readonly Action _quit;
    private StatusViewModel? _status;
    private ShellViewModel? _shell;

    /// <summary>A menu following <paramref name="main"/>.</summary>
    /// <param name="main">The window's view model.</param>
    /// <param name="showWindow">Brings the window up.</param>
    /// <param name="quit">Quits the app (the background agent keeps syncing).</param>
    public TrayMenu(MainWindowViewModel main, Action showWindow, Action quit)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(showWindow);
        ArgumentNullException.ThrowIfNull(quit);
        _main = main;
        _showWindow = showWindow;
        _quit = quit;
        _main.PropertyChanged += OnMainChanged;
        Follow(_main.StatusPage);
        Rebuild();
    }

    /// <summary>The menu (rebuilt in place as things change).</summary>
    public NativeMenu Menu { get; } = new();

    /// <summary>The icon to show: ok, busy, paused, offline or attention (and "attention" until set up).</summary>
    public string IconKind => _status?.Kind ?? "attention";

    /// <summary>The icon's tooltip.</summary>
    public string ToolTip => _status is { } s ? $"DataSynx — {s.Headline}" : "DataSynx — not set up yet";

    /// <summary>Raised when <see cref="IconKind"/> or <see cref="ToolTip"/> may have changed.</summary>
    public event EventHandler? Changed;

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.Page) or nameof(MainWindowViewModel.StatusPage) or nameof(MainWindowViewModel.Shell))
        {
            Follow(_main.StatusPage);
            Rebuild();
        }
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.ProblemsBadge) or nameof(ShellViewModel.SharingBadge) or nameof(ShellViewModel.SecurityBadge))
        {
            Rebuild();
        }
    }

    private void Follow(StatusViewModel? status)
    {
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellChanged;
        }

        _shell = status is null ? null : _main.Shell;
        if (_shell is not null)
        {
            _shell.PropertyChanged += OnShellChanged;
        }

        if (_status is not null)
        {
            _status.PropertyChanged -= OnStatusChanged;
            _status.Activity.CollectionChanged -= OnActivityChanged;
        }

        _status = status;
        if (_status is not null)
        {
            _status.PropertyChanged += OnStatusChanged;
            _status.Activity.CollectionChanged += OnActivityChanged;
        }
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StatusViewModel.Status) or nameof(StatusViewModel.Error))
        {
            Rebuild();
        }
    }

    private void OnActivityChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        Menu.Items.Clear();
        if (_status is not { } s)
        {
            Menu.Items.Add(Item(_main.Connecting ? "Starting DataSynx…" : "DataSynx isn't set up yet", null));
            Menu.Items.Add(new NativeMenuItemSeparator());
            Menu.Items.Add(Item("Set up DataSynx…", _showWindow));
        }
        else
        {
            Menu.Items.Add(Item(s.Headline, null));
            if (s.Transfers.Length > 0)
            {
                Menu.Items.Add(Item(s.Transfers, null));
            }
            else if (s.Status.State == SyncState.Error && s.Detail.Length > 0)
            {
                Menu.Items.Add(Item(s.Detail, null));
            }

            if (_shell is { } shell && shell.AttentionSummary is { Length: > 0 } attention)
            {
                var section = shell.MostUrgent;
                Menu.Items.Add(Item(attention + "…", () => Show(section)));
            }

            Menu.Items.Add(new NativeMenuItemSeparator());
            var recent = new NativeMenu();
            foreach (var a in s.Activity)
            {
                var path = a.FullPath;
                recent.Items.Add(Item($"{a.Name} — {a.Verb.Split(' ')[0].ToLowerInvariant()} {a.When}", () => s.OpenPath(Path.GetDirectoryName(path) ?? path)));
            }

            if (recent.Items.Count == 0)
            {
                recent.Items.Add(Item("Nothing yet", null));
            }

            Menu.Items.Add(new NativeMenuItem("Recent") { Menu = recent });
            Menu.Items.Add(new NativeMenuItemSeparator());
            Menu.Items.Add(Item("Open folder", s.Status.SyncRoot.Length > 0 ? () => s.OpenFolderCommand.Execute(null) : null));
            Menu.Items.Add(Item(s.IsPaused ? "Resume syncing" : "Pause syncing", () => s.TogglePauseCommand.Execute(null)));
            Menu.Items.Add(Item("Open DataSynx", _showWindow));
            Menu.Items.Add(Item("Settings…", () => _ = _main.OpenSettingsAsync()));
        }

        Menu.Items.Add(new NativeMenuItemSeparator());
        Menu.Items.Add(Item("Quit DataSynx", _quit));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Show(AppSection section)
    {
        _showWindow();
        _ = _main.ShowSectionAsync(section);
    }

    private static NativeMenuItem Item(string header, Action? click)
    {
        return new NativeMenuItem(header) { IsEnabled = click is not null, Command = click is null ? null : new CommunityToolkit.Mvvm.Input.RelayCommand(click) };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _main.PropertyChanged -= OnMainChanged;
        Follow(null);
    }
}
