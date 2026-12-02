using System.Text;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// Joins arguments into one Windows command line that <c>CommandLineToArgvW</c> (and .NET's own parsing) splits back into
/// exactly the same arguments: for the <c>Run</c> entries that start DataSynx at login and the <c>datasynx:</c> link
/// handler (F-8.10). Every argument is quoted; a run of backslashes is doubled only before a quote, which is escaped.
/// </summary>
public static class WindowsCommandLine
{
    /// <summary>The command line for these arguments (the program first).</summary>
    public static string Join(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return string.Join(' ', arguments.Select(Quote));
    }

    /// <summary>One argument, quoted.</summary>
    public static string Quote(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Contains('\0', StringComparison.Ordinal) || argument.Contains('\n', StringComparison.Ordinal) || argument.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("An argument can't hold a NUL or a line break.", nameof(argument));
        }

        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                quoted.Append('\\', (backslashes * 2) + 1).Append('"'); // the backslashes, escaped, then an escaped quote
            }
            else
            {
                quoted.Append('\\', backslashes).Append(c);
            }

            backslashes = 0;
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString(); // before the closing quote, doubled
    }
}
