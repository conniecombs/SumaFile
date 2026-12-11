using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What a transfer goes on with after a pass the file service stopped. A full destination ends the pass at
/// the file that met it; the selected items the pass never started come back as pending, beside that file's
/// failure.
/// </summary>
public static class TransferRetryPlan
{
    /// <summary>
    /// The items of the next pass: what the user chose to retry, and every pending selection. A pending
    /// selection goes into <paramref name="destination"/> under its own name with the retry action, which
    /// merges into a folder that is half there and leaves alone the files that arrived. In a pass of exact items
    /// (<paramref name="passItems"/>) it keeps the destination and action it had. A chosen item that lies in a
    /// pending folder goes as an item of its own, with what the user chose for it: the file service leaves the
    /// files a pass names as items out of their folder's walk. A conflict the user skipped (<paramref
    /// name="skipped"/>) that lies in a pending folder goes as a "skip" item, so that the walk leaves it alone.
    /// </summary>
    public static TransferItemRequest[] WithPending(
        TransferItemRequest[] chosen,
        IReadOnlyList<string> pending,
        string destination,
        IReadOnlyList<TransferItemRequest>? passItems,
        IReadOnlyList<TransferItemRequest>? skipped = null)
    {
        if (pending.Count == 0)
        {
            return chosen;
        }

        var items = new List<TransferItemRequest>(chosen.Length + pending.Count);
        items.AddRange(chosen.Where(item => !pending.Any(source => PathRules.PathsEqual(item.Source, source))));
        foreach (var skip in skipped ?? [])
        {
            if (pending.Any(source => IsInside(skip.Source, source))
                && !items.Any(item => PathRules.PathsEqual(item.Source, skip.Source)))
            {
                items.Add(new TransferItemRequest { Source = skip.Source, Destination = skip.Destination, Action = "skip" });
            }
        }

        foreach (var source in pending)
        {
            var known = passItems?.FirstOrDefault(item => PathRules.PathsEqual(item.Source, source));
            items.Add(known ?? new TransferItemRequest
            {
                Source = source,
                Destination = PathRules.JoinPath(destination, PathRules.Basename(source)),
                Action = "error",
            });
        }

        return [.. items];
    }

    /// <summary>
    /// How many of the <paramref name="pending"/> selections a stopped pass never started. The file that met the
    /// stop is pending too, so that Retry does it again with the rest, but it was started: it is among
    /// <paramref name="failures"/>.
    /// </summary>
    public static int NotStarted(IReadOnlyList<string> pending, IReadOnlyList<TransferFailure> failures) =>
        pending.Count(source => !failures.Any(failure => PathRules.PathsEqual(failure.Source, source)));

    /// <summary>
    /// The failure that says why a pass was stopped: the first that is no conflict. A stopped pass reports the
    /// conflicts it met beside the failure that stopped it, in the order of the selection, and "the destination
    /// already exists" is no reason for a task to end. With conflicts only, the first.
    /// </summary>
    public static TransferFailure StopReason(IReadOnlyList<TransferFailure> failures) =>
        failures.FirstOrDefault(failure => !string.Equals(failure.Kind, "conflict", StringComparison.OrdinalIgnoreCase))
        ?? failures[0];

    /// <summary>
    /// A line for the prompt about failed files, when the pass was stopped and left selected items it never
    /// started: one failed file is then not the whole damage. Null when nothing is pending.
    /// </summary>
    public static string? NotStartedLine(int pending, bool move)
    {
        if (pending <= 0)
        {
            return null;
        }

        var left = move ? "unmoved" : "uncopied";
        return pending == 1
            ? $"1 selected item was not started. Retry goes on with it; Skip leaves it {left}."
            : $"{pending} selected items were not started. Retry goes on with them; Skip leaves them {left}.";
    }

    /// <summary>What is said when the user lets the failed file go and selections are left that never started.</summary>
    public static string StoppedMessage(string reason, int pending, bool move)
    {
        if (pending <= 0)
        {
            return reason.Trim();
        }

        var verb = move ? "moved" : "copied";
        var left = pending == 1 ? $"1 selected item was not {verb}." : $"{pending} selected items were not {verb}.";
        return $"{reason.Trim()} {left}";
    }

    private static bool IsInside(string path, string folder)
    {
        var prefix = folder.TrimEnd('\\', '/');
        return path.Length > prefix.Length + 1
            && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path[prefix.Length] is '\\' or '/';
    }
}
