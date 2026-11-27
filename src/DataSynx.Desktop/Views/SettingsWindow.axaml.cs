using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Views;

/// <summary>Settings in a window of their own (F-8.20). A text box with the <c>apply</c> class applies when it's left, or on Enter (single-line boxes).</summary>
public sealed partial class SettingsWindow : Window
{
    /// <summary>The window.</summary>
    public SettingsWindow()
    {
        InitializeComponent();
        AddHandler(LostFocusEvent, OnLostFocus, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox box && box.Classes.Contains("apply"))
        {
            Apply();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.Source is Avalonia.Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is { AcceptsReturn: false } box && box.Classes.Contains("apply"))
        {
            Apply();
            e.Handled = true;
        }
    }

    private void Apply()
    {
        if (DataContext is PreferencesViewModel settings && settings.SaveCommand.CanExecute(null))
        {
            settings.SaveCommand.Execute(null);
        }
    }
}
