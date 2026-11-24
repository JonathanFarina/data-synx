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

    /// <summary>A number with its position: "7.".</summary>
    public static IValueConverter Ordinal { get; } = new FuncValueConverter<int, string>(n => n.ToString(CultureInfo.CurrentCulture) + ".");
}
