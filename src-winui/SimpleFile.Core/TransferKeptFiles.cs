using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// The large files a transfer kept to be continued: a file of 64 MiB or more that stops (a failure, a full
/// drive, SumaFile closing) stays under its temporary name with a record of how much of it is on the drive,
/// and the next transfer of the same file to the same place goes on from there.
/// </summary>
public static class TransferKeptFiles
{
    /// <summary>Kept files nobody continues or deletes are cleaned up this many days after they stopped.</summary>
    public const int DaysKept = 7;

    /// <summary>"2 files can be continued (3 GB kept)"; empty for no file.</summary>
    public static string Summary(int files, ulong bytes) => files switch
    {
        <= 0 => "",
        1 => $"1 file can be continued ({TransferProgressFormatter.FormatBytes(bytes)} kept)",
        _ => $"{files:N0} files can be continued ({TransferProgressFormatter.FormatBytes(bytes)} kept)",
    };

    /// <summary>Whether a failed file is one of the files that were kept to be continued.</summary>
    public static bool IsKept(TransferFailure failure, IReadOnlyList<TransferKept> kept) =>
        kept.Any(file => PathRules.PathsEqual(file.Source, failure.Source));

    /// <summary>
    /// A line for the question about failed files, when some of them were kept: what Retry, Skip and Cancel do
    /// with a kept file. Null when none of the failed files was kept.
    /// </summary>
    public static string? PromptLine(IReadOnlyList<TransferFailure> errors, IReadOnlyList<TransferKept> kept)
    {
        var files = kept.Where(file => errors.Any(error => PathRules.PathsEqual(file.Source, error.Source))).ToArray();
        if (files.Length == 0)
        {
            return null;
        }

        var size = TransferProgressFormatter.FormatBytes(files.Aggregate(0UL, (sum, file) => sum + file.Bytes));
        var which = errors.Count == 1 ? "This file" : files.Length == 1 ? "1 of these files" : $"{files.Length:N0} of these files";
        return files.Length == 1
            ? $"{which} can be continued ({size} kept). Retry goes on where it stopped, Skip keeps it for later, and Cancel deletes it."
            : $"{which} can be continued ({size} kept). Retry goes on where they stopped, Skip keeps them for later, and Cancel deletes them.";
    }

    /// <summary>
    /// What Retry on a row starts: the files the task kept, the files that failed, and the selected items it
    /// never started, each as an exact item with the action "error". The file service then goes on with a kept
    /// file where it stopped, recognizes what was already transferred, and asks about the rest. A kept file
    /// goes to the destination its record has, which for Keep both is not the name the failure reports. An
    /// item the last pass never started goes where that pass was sending it, with the answer it had there: a
    /// file deep in a folder is not put into the top of the destination.
    /// Null when the task knows of nothing that is left: its whole selection is then started again.
    /// </summary>
    public static TransferItemRequest[]? RetryItems(
        TransferOperationViewModel row,
        IReadOnlyList<TransferFailure> failed,
        IReadOnlyList<string> pending)
    {
        ArgumentNullException.ThrowIfNull(row);
        var items = row.KeptFiles
            .Select(kept => new TransferItemRequest { Source = kept.Source, Destination = kept.Destination, Action = "error" })
            .ToList();
        // Asked of a set: looked for in the growing list, ten thousand failures took fifty million comparisons.
        var taken = new PathSet(items.Select(item => item.Source));
        foreach (var failure in failed)
        {
            if (string.IsNullOrWhiteSpace(failure.Source)
                || string.IsNullOrWhiteSpace(failure.Destination)
                || !taken.Add(failure.Source))
            {
                continue;
            }

            items.Add(new TransferItemRequest { Source = failure.Source, Destination = failure.Destination, Action = "error" });
        }

        var all = TransferRetryPlan.WithPending([.. items], pending, row.Destination, row.LeftItems);
        return all.Length == 0 ? null : all;
    }
}
