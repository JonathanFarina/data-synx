using Avalonia.Controls;
using Avalonia.Platform.Storage;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Views;

/// <summary>The app's window.</summary>
public sealed partial class MainWindow : Window, IFolderPicker, IFilePicker
{
    /// <summary>The window.</summary>
    public MainWindow() => InitializeComponent();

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
        var options = new FilePickerOpenOptions { Title = "Choose a file to see its history", AllowMultiple = false };
        if (start is not null && await StorageProvider.TryGetFolderFromPathAsync(start) is { } folder)
        {
            options.SuggestedStartLocation = folder;
        }

        var picked = await StorageProvider.OpenFilePickerAsync(options);
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }
}
