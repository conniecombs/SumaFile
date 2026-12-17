using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum FileActionKind { Recycle, Restore, Delete, HardLink }

/// <summary>A user-facing result. Recycle Bin identifiers are only for Undo.</summary>
public sealed record FileActionRow(string Path, string Status, string Detail, bool Completed)
{
    internal SyncItemOutcome? SyncOutcome { get; init; }
    public string Name => PathRules.Basename(Path);
    public bool Matches(string query) =>
        Path.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Status.Contains(query, StringComparison.OrdinalIgnoreCase);
}

internal static class FileActionResults
{
    private const string Missing = "The file service did not confirm this item. Refresh the folder before retrying.";

    /// <summary>Do not offer permanent deletion or register Undo against an unrelated or incomplete receipt.</summary>
    internal static PathOutcome[] Match(IReadOnlyList<string> paths, PathOutcome[]? results)
    {
        if (results is null || results.Length > paths.Count)
            throw new IOException("The file service returned an invalid result. Refresh the folder before retrying.");

        PathOutcome[]? corrected = null;
        for (var i = 0; i < paths.Count; i++)
        {
            var row = i < results.Length ? results[i] : null;
            if (row is not null && string.Equals(row.Path, paths[i], StringComparison.Ordinal)
                && (row.Done || row.Result is null))
                continue;

            if (corrected is null)
            {
                corrected = new PathOutcome[paths.Count];
                results.CopyTo(corrected, 0);
            }
            corrected[i] = new PathOutcome { Path = paths[i], Error = Missing };
        }
        return corrected ?? results;
    }

    internal static string Reason(string error)
    {
        if (error.StartsWith(Protocol.PrefixTrashUnavailable, StringComparison.Ordinal))
            error = error[Protocol.PrefixTrashUnavailable.Length..].TrimStart();
        return string.IsNullOrWhiteSpace(error) ? "No reason was reported." : error;
    }

    internal static string SummarizeFailures(IReadOnlyList<PathOutcome> failures)
    {
        const int limit = 3;
        var shown = failures.Take(limit).Select(row =>
        {
            var reason = Reason(row.Error ?? "");
            var name = PathRules.Basename(row.Path);
            var text = name.Length == 0 || reason.Contains(name, StringComparison.Ordinal)
                ? reason : $"{name}: {reason}";
            return text.Length <= 240 ? text : string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[239]) ? 239 : 240), "…");
        });
        var extra = failures.Count > limit ? $" · {failures.Count - limit:N0} more" : "";
        return string.Join("; ", shown) + extra;
    }

    internal static string Verb(FileActionKind kind) => kind switch
    {
        FileActionKind.Recycle => "Recycled",
        FileActionKind.Restore => "Restored",
        FileActionKind.Delete => "Deleted permanently",
        FileActionKind.HardLink => "Linked",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal static string Summary(FileActionKind kind, IReadOnlyList<PathOutcome> outcomes)
    {
        var completed = outcomes.Count(row => row.Done);
        var summary = $"{Verb(kind)} {completed:N0} of {outcomes.Count:N0}.";
        if (kind == FileActionKind.Recycle && completed > 0)
        {
            var undoable = outcomes.Count(row => row.Done && !string.IsNullOrEmpty(row.Result));
            summary += undoable == 0 ? " No Undo information was returned." : $" Undo is available for {undoable:N0}.";
        }
        return summary;
    }

    internal static FileActionRow Describe(FileActionKind kind, PathOutcome outcome)
    {
        if (outcome.Error is { } error)
        {
            return error == "cancelled"
                ? new(outcome.Path, "Stopped", "Cancelled before this item was completed.", false)
                : new(outcome.Path, "Needs attention", Reason(error), false);
        }

        var detail = kind switch
        {
            FileActionKind.Recycle => string.IsNullOrEmpty(outcome.Result)
                ? "Moved to the Recycle Bin. Windows did not return a location for Undo."
                : "Moved to the Recycle Bin. Undo is available.",
            FileActionKind.Restore => string.IsNullOrEmpty(outcome.Result)
                ? "Restored from the Recycle Bin." : $"Restored to {outcome.Result}",
            FileActionKind.Delete => "Permanently deleted. This cannot be undone.",
            FileActionKind.HardLink => "Replaced with a hard link to the retained file.",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new(outcome.Path, Verb(kind), detail, true);
    }
}
