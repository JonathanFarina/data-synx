using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Tests;

/// <summary>Finding and using the real controls (F-8.20): every section's view is in the window, hidden but one, so a name is looked up among the visible controls first.</summary>
public static class Ui
{
    /// <summary>The control called <paramref name="name"/>: a visible one if there is one.</summary>
    public static T Find<T>(Control root, string name) where T : Control
    {
        ArgumentNullException.ThrowIfNull(root);
        Headless.Pump();
        root.UpdateLayout();
        Headless.Pump();
        var all = root.GetVisualDescendants().OfType<T>().Where(c => c.Name == name).ToList();
        return all.FirstOrDefault(c => c.IsEffectivelyVisible) ?? all.FirstOrDefault() ?? throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");
    }

    /// <summary>Whether a control called <paramref name="name"/> is shown.</summary>
    public static bool Shown(Control root, string name)
    {
        ArgumentNullException.ThrowIfNull(root);
        Headless.Pump();
        root.UpdateLayout();
        return root.GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);
    }

    /// <summary>The buttons labelled <paramref name="content"/> in the list called <paramref name="items"/>.</summary>
    public static List<Button> Buttons(Control root, string items, string content) =>
        [.. Find<ItemsControl>(root, items).GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == content)];

    /// <summary>Clicks <paramref name="button"/> (it must be visible and enabled) and waits for what it started.</summary>
    public static async Task Click(Button button)
    {
        ArgumentNullException.ThrowIfNull(button);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{button.Name ?? button.Content?.ToString()} can't be clicked.");
        button.Command!.Execute(button.CommandParameter);
        if (button.Command is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand { ExecutionTask: { } running })
        {
            await running;
        }

        Headless.Pump();
    }

    /// <summary>Picks <paramref name="section"/> in the sidebar and waits for it to load.</summary>
    public static async Task<ShellViewModel> Section(Window window, MainWindowViewModel vm, AppSection section)
    {
        ArgumentNullException.ThrowIfNull(vm);
        await Headless.UntilAsync(() => vm.Page is ShellViewModel, "the sections");
        var shell = (ShellViewModel)vm.Page!;
        Find<ListBox>(window, "Nav").SelectedIndex = (int)section;
        Headless.Pump();
        Assert.Equal(section, shell.Section);
        await shell.Loading;
        Headless.Pump();
        return shell;
    }

    /// <summary>Selects tab <paramref name="index"/> in the visible strip.</summary>
    public static void Tab(Window window, int index)
    {
        Find<TabStrip>(window, "Tabs").SelectedIndex = index;
        Headless.Pump();
    }
}
