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
    /// pending folder is left to the folder: two items would aim two copies at one name.
    /// </summary>
    public static TransferItemRequest[] WithPending(
        TransferItemRequest[] chosen,
        IReadOnlyList<string> pending,
        string destination,
        IReadOnlyList<TransferItemRequest>? passItems)
    {
        if (pending.Count == 0)
        {
            return chosen;
        }

        var items = new List<TransferItemRequest>(chosen.Length + pending.Count);
        items.AddRange(chosen.Where(item => !pending.Any(source => IsSameOrInside(item.Source, source))));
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
        var verb = move ? "moved" : "copied";
        var left = pending == 1 ? $"1 selected item was not {verb}." : $"{pending} selected items were not {verb}.";
        return $"{reason.Trim()} {left}";
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        if (PathRules.PathsEqual(path, folder))
        {
            return true;
        }

        var prefix = folder.TrimEnd('\\', '/');
        return path.Length > prefix.Length + 1
            && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path[prefix.Length] is '\\' or '/';
    }
}
