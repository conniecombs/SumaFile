using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What the dialog says before a transfer that has something in its way. The file service looked
/// (<c>preflight_transfer</c>); this puts what it found into words. With nothing found there is no dialog.
/// </summary>
public static class TransferPreflightText
{
    /// <summary>
    /// How long the app waits for the check before a transfer. The file service looks at the sources for two
    /// seconds at most, but asking a drive for its free space has no limit of its own: a share that is half
    /// offline answers when Windows gives up on it. After this time the transfer starts without the check.
    /// </summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);

    /// <summary>How many files a line names before it counts the rest.</summary>
    private const int MostNamed = 3;

    public static string Title(bool move) => move ? "Before moving" : "Before copying";

    public static bool HasFindings(TransferPreflight result) => Lines(result, "").Count > 0;

    /// <summary>
    /// One line for each thing found, in a fixed order: a destination that takes no file, too little room, files
    /// too large for the file system. A finding of a kind this version does not know is left out.
    /// </summary>
    public static IReadOnlyList<string> Lines(TransferPreflight result, string destination, bool move = false)
    {
        var lines = new List<string>(3);
        foreach (var finding in result.Findings.Where(finding => finding.Kind == "not_writable"))
        {
            lines.Add($"SumaFile cannot write to {destination}: {finding.Detail}".TrimEnd(' ', ':'));
        }

        if (result.Findings.Any(finding => finding.Kind == "no_space") && result.FreeBytes is { } free)
        {
            // A walk that ran out of time counted less than there is.
            var needed = (result.Complete ? "" : "at least ") + TransferProgressFormatter.FormatBytes(result.NeededBytes);
            var line = $"There is not enough free space on {RootOf(destination)}: {needed} is needed and "
                + $"{TransferProgressFormatter.FormatBytes(free)} is free.";
            // The names already there need no room when they are skipped, so they are not in what is needed.
            if (result.TakenFiles > 0)
            {
                var files = result.TakenFiles == 1 ? "the file" : $"the {result.TakenFiles} files";
                var more = (result.Complete ? "" : "at least ") + TransferProgressFormatter.FormatBytes(result.TakenBytes);
                line += $" Replacing {files} already there, or keeping both, takes {more} more.";
            }

            lines.Add(line);
        }

        if (!result.Findings.Any(finding => finding.Kind == "no_space")
            && TransferSpace.From(result) is { Tight: true } estimate)
            lines.Add(estimate.Warning(destination));

        foreach (var finding in result.Findings.Where(finding => finding.Kind == "too_large" && finding.Count > 0))
        {
            var files = finding.Count == 1 ? "1 file is" : $"{finding.Count} files are";
            // The limit is one byte under a round figure: say the round one.
            var limit = result.MaxFileBytes is { } most ? TransferProgressFormatter.FormatBytes(most + 1) : "the limit";
            var drive = result.FileSystem.Length == 0 ? "this drive" : $"a {result.FileSystem} drive";
            var named = finding.Examples.Take(MostNamed).Select(PathRules.Basename).ToArray();
            var names = string.Join(", ", named);
            if (finding.Count > (ulong)named.Length && named.Length > 0)
            {
                names += $" and {finding.Count - (ulong)named.Length} more";
            }

            var line = $"{files} larger than {limit}, the most {drive} can hold, and will not be {(move ? "moved" : "copied")}";
            lines.Add(names.Length == 0 ? line + "." : $"{line}: {names}.");
        }

        return lines;
    }

    /// <summary>The drive or share a path is on, as the user names it: <c>E:\</c>, <c>\\nas\media</c>.</summary>
    private static string RootOf(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = path.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : path;
        }

        return path.Length >= 2 && path[1] == ':' ? path[..2] + @"\" : path;
    }
}
