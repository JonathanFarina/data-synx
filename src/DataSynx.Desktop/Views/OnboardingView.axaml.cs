using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Views;

/// <summary>First run (F-8.2).</summary>
public sealed partial class OnboardingView : UserControl
{
    /// <summary>The view.</summary>
    public OnboardingView() => InitializeComponent();

    private async void CopyRecoveryKey_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OnboardingViewModel vm && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.RecoveryKeyText);
        }
    }
}
