using System.Diagnostics;
using System.Text;

namespace SimpleFile.Core;

// The caller supplies individual arguments, never a shell command. Use
// the Windows argv escaping rules, including backslashes before a quote.
internal static class WriterCommandLine
{
    internal static StringBuilder Build(ProcessStartInfo start)
    {
        if (start.UseShellExecute || start.Arguments.Length != 0 || !Path.IsPathFullyQualified(start.FileName)
            || start.FileName.IndexOfAny(['"', '\0']) >= 0 || start.WorkingDirectory.Contains('\0'))
            throw new InvalidOperationException("A writer needs an explicit executable and argument list.");
        var result = new StringBuilder().Append('"').Append(start.FileName).Append('"');
        foreach (var argument in start.ArgumentList)
        {
            if (argument.Contains('\0')) throw new ArgumentException("Invalid writer argument.");
            result.Append(' ');
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\r', '"']) < 0)
            {
                result.Append(argument);
                continue;
            }
            result.Append('"');
            var slashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
                slashes = 0;
            }
            result.Append('\\', 2 * slashes).Append('"');
        }
        if (result.Length >= 32767) throw new ArgumentException("Writer command line is too long.");
        return result;
    }

    internal static char[] EnvironmentBlock(ProcessStartInfo start)
    {
        var result = new StringBuilder();
        foreach (var (key, value) in start.Environment.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(key) || key.IndexOfAny(['=', '\0']) >= 0 || value?.Contains('\0') == true)
                throw new ArgumentException("Invalid writer environment.");
            result.Append(key).Append('=').Append(value).Append('\0');
        }
        if (result.Length == 0) result.Append('\0');
        return result.Append('\0').ToString().ToCharArray();
    }
}
