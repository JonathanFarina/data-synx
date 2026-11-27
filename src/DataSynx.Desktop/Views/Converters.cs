using System.Globalization;
using Avalonia.Data.Converters;

namespace DataSynx.Desktop.Views;

/// <summary>Converters the views share.</summary>
public static class Converters
{
    /// <summary>True when the value's name equals the parameter (an enum member, or a string): <c>Step</c> is <c>SignIn</c>.</summary>
    public static IValueConverter Is { get; } = new FuncValueConverter<object?, object?, bool>((value, parameter) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal));

    /// <summary>True for a non-empty string.</summary>
    public static IValueConverter NotEmpty { get; } = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));

    /// <summary>"Pause" or "Resume" for whether syncing is paused.</summary>
    public static IValueConverter PauseLabel { get; } = new FuncValueConverter<bool, string>(paused => paused ? "Resume syncing" : "Pause syncing");

    /// <summary>True when the value (an int) is at least the parameter: progress dots.</summary>
    public static IValueConverter AtLeast { get; } = new FuncValueConverter<int, object?, bool>((value, parameter) =>
        int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) && value >= min);

    /// <summary>True for a number above zero: a badge is shown.</summary>
    public static IValueConverter Positive { get; } = new FuncValueConverter<int, bool>(n => n > 0);

    /// <summary>"Done" once something's finished in a dialog, else "Cancel".</summary>
    public static IValueConverter DoneOrCancel { get; } = new FuncValueConverter<bool, string>(done => done ? "Done" : "Cancel");

    /// <summary>A section as the sidebar's index, both ways.</summary>
    public static IValueConverter SectionIndex { get; } = new SectionIndexConverter();

    private sealed class SectionIndexConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is ViewModels.AppSection s ? (int)s : 0;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is int i && i >= 0 && Enum.IsDefined(typeof(ViewModels.AppSection), i) ? (ViewModels.AppSection)i : Avalonia.Data.BindingOperations.DoNothing;
    }

    /// <summary>A number with its position: "7.".</summary>
    public static IValueConverter Ordinal { get; } = new FuncValueConverter<int, string>(n => n.ToString(CultureInfo.CurrentCulture) + ".");
}
