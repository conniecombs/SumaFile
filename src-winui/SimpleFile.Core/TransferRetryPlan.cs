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
    /// Retry only failures with exact paths, never a pending parent folder, a
    /// confirmed success or an ambiguous move. Always ask afresh on conflicts.
    /// </summary>
    internal static TransferItemRequest[] FailedFiles(TransferBatchOutcome outcome, IReadOnlyList<TransferKept> keptFiles,
        string destination, bool move, bool unconfirmed)
    {
        // An empty plan disables Retry. Null is reserved for the broader continuation path.
        if (outcome.Failed.Length == 0) return [];
        // A merge can commit children while cleanup of the source folder itself fails.
        var completed = outcome.Committed.Where(item => item.Changes is null || !item.CanUndo);
        var excluded = new PathSet(completed.Concat(outcome.Skipped).Select(item => item.Source));
        if (move)
        {
            var identified = false;
            foreach (var failure in outcome.Failed.Where(TransferHoldReview.Unconfirmed))
            {
                identified = true;
                if (string.IsNullOrWhiteSpace(failure.Source) || HasDotSegment(failure.Source)) return [];
                // An ambiguous source must not be included via a failed parent folder.
                var path = PathRules.NormalizeComparablePath(failure.Source);
                for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
                    excluded.Add(path[..end]);
            }
            // A legacy marker with no identified item could refer to any move in this pass.
            if (unconfirmed && !identified) return [];
        }

        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in keptFiles)
            kept[PathRules.NormalizeComparablePath(file.Source)] = file.Destination;
        var items = new List<TransferItemRequest>();
        foreach (var failure in outcome.Failed)
        {
            if (string.Equals(failure.Kind, "cancelled", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(failure.Source) || string.IsNullOrWhiteSpace(failure.Destination)) continue;
            var target = kept.GetValueOrDefault(PathRules.NormalizeComparablePath(failure.Source), failure.Destination);
            if (!HasExactPaths(failure.Source, target, destination) || !excluded.Add(failure.Source)) continue;
            items.Add(new() { Source = failure.Source, Destination = target, Action = "error" });
        }
        return items.ToArray();
    }

    internal static bool HasExactPaths(string source, string target, string destination) =>
        !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(target)
        && PathRules.PathContains(destination, target) && !PathRules.PathsEqual(destination, target)
        && !HasDotSegment(target) && !HasDotSegment(source);

    private static bool HasDotSegment(string path)
    {
        var text = path.AsSpan();
        foreach (var part in text.SplitAny("\\/"))
            if (text[part] is "." or "..") return true;
        return false;
    }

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

        var pendingPaths = new SourceIndex<string>();
        foreach (var source in pending)
        {
            pendingPaths.Add(source, source);
        }

        var previous = new SourceIndex<TransferItemRequest>();
        foreach (var item in passItems ?? [])
        {
            previous.Add(item.Source, item);
        }

        var items = new List<TransferItemRequest>(chosen.Length + pending.Count);
        var explicitPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in chosen)
        {
            if (pendingPaths.Find(item.Source) is null)
            {
                items.Add(item);
                explicitPaths.Add(PathRules.NormalizeSeparators(item.Source));
            }
        }

        foreach (var skip in skipped ?? [])
        {
            if (IsInsidePending(skip.Source, pendingPaths)
                && explicitPaths.Add(PathRules.NormalizeSeparators(skip.Source)))
            {
                items.Add(new TransferItemRequest { Source = skip.Source, Destination = skip.Destination, Action = "skip" });
            }
        }

        foreach (var source in pending)
        {
            var known = previous.Find(source);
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
    public static int NotStarted(IReadOnlyList<string> pending, IReadOnlyList<TransferFailure> failures)
    {
        var started = new SourceIndex<string>();
        foreach (var failure in failures)
        {
            started.Add(failure.Source, failure.Source);
        }
        return pending.Count(source => started.Find(source) is null);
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
        if (pending <= 0)
        {
            return reason.Trim();
        }

        var verb = move ? "moved" : "copied";
        var left = pending == 1 ? $"1 selected item was not {verb}." : $"{pending} selected items were not {verb}.";
        return $"{reason.Trim()} {left}";
    }

    private static bool IsInsidePending(string path, SourceIndex<string> pending)
    {
        var normalized = PathRules.NormalizeSeparators(path);
        for (var i = normalized.Length - 1; i > 0; i--)
        {
            if (normalized[i] == '\\' && pending.Find(normalized[..i]) is not null)
            {
                return true;
            }
        }
        return false;
    }

    // Preserve the first action for a repeated path. Only accept a different
    // spelling when there is a single possible match.
    private sealed class SourceIndex<T> where T : class
    {
        private readonly Dictionary<string, T> exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, T?> folded = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string path, T value)
        {
            var key = PathRules.NormalizeSeparators(path);
            if (exact.TryAdd(key, value) && !folded.TryAdd(key, value))
            {
                folded[key] = null;
            }
        }

        public T? Find(string path)
        {
            var key = PathRules.NormalizeSeparators(path);
            return exact.GetValueOrDefault(key) ?? folded.GetValueOrDefault(key);
        }
    }
}
