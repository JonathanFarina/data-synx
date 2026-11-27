using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Views;

/// <summary>The app's window.</summary>
public sealed partial class MainWindow : Window, IFolderPicker, IFilePicker, ITextCopier
{
    /// <summary>Whether the app draws its own title row: on Windows, as the approved layout shows (D-66, F-8.20). Linux
    /// desktops keep their own title bars (GNOME's, KDE's), and macOS runs the native app instead.</summary>
    public static bool DrawsTitleBar => OperatingSystem.IsWindows();

    /// <summary>The window.</summary>
    public MainWindow()
    {
        InitializeComponent();
        if (DrawsTitleBar)
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 40;
        }
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync(string? start)
    {
        var options = new FolderPickerOpenOptions { Title = "Choose your DataSynx folder", AllowMultiple = false };
        if (start is not null && await StorageProvider.TryGetFolderFromPathAsync(start) is { } folder)
        {
            options.SuggestedStartLocation = folder;
        }

        var picked = await StorageProvider.OpenFolderPickerAsync(options);
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    /// <inheritdoc />
    public async Task<string?> PickFileAsync(string? start)
    {
        var options = new FilePickerOpenOptions { Title = "Choose a file", AllowMultiple = false };
        if (start is not null && await StorageProvider.TryGetFolderFromPathAsync(start) is { } folder)
        {
            options.SuggestedStartLocation = folder;
        }

        var picked = await StorageProvider.OpenFilePickerAsync(options);
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    /// <inheritdoc />
    public async Task CopyAsync(string text)
    {
        if (Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
