using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What the message bar says after a start, when the file service cleaned up what a transfer that was cut
/// short (by a crash, a kill or a power cut) had left in its destination folders.
/// </summary>
public static class InterruptedTransfersText
{
    /// <summary>How many of the files, folders or transfers of a sentence are named; the rest are counted.</summary>
    private const int MostNamed = 3;

    /// <summary>
    /// One text for the message bar, or null when there is nothing to say. First what was done, then the
    /// transfers that can be continued, then the folders that could not be cleaned up, then the transfers whose folders cannot be reached, then the
    /// replaced files that are in the Recycle Bin, and last the files that were kept: their paths end the text.
    /// </summary>
    public static string? Message(InterruptedTransfers result)
    {
        var done = new List<string>(3);
        if (result.FinishedMoves > 0)
        {
            done.Add(Counted(result.FinishedMoves, "moved file finished", "moved files finished"));
        }

        if (result.Removed > 0)
        {
            done.Add(Counted(result.Removed, "leftover removed", "leftovers removed"));
        }

        if (result.Restored > 0)
        {
            done.Add(Counted(result.Restored, "original put back", "originals put back"));
        }

        var sentences = new List<string>(4);
        if (done.Count > 0)
        {
            sentences.Add("An interrupted transfer was cleaned up: " + string.Join(", ", done) + ".");
        }

        if (result.ReviewRequired > 0)
            sentences.Add("A sync, workflow or undo step was interrupted. Review the folders and start a fresh preview before continuing.");

        if (result.QueueReview > 0)
            sentences.Add((result.QueueReview == 1
                ? "One job did not fit in the recovery list."
                : $"{result.QueueReview:N0} jobs did not fit in the recovery list.") +
                " Check Transfers → Unfinished for the saved paths before resuming.");

        AddContinuable(sentences, Continuations(result));

        var failed = Math.Max(result.FailedCount, result.Failed.Length);
        if (failed > 0)
        {
            var where = result.Failed.Length == 0
                ? failed == 1 ? "after an interrupted transfer failed" : $"after interrupted transfers failed in {failed} folders"
                : failed == 1 ? $"after an interrupted transfer failed in {result.Failed[0]}"
                : $"after interrupted transfers failed in {failed} folders: {Named(result.Failed, failed)}";
            sentences.Add($"Cleaning up {where}; service.log says why. SumaFile will try again at the next start.");
        }

        var unreachable = Math.Max(result.UnreachableCount, result.Unreachable.Length);
        if (unreachable > 0)
        {
            var transfers = unreachable == 1
                ? result.Unreachable.Length == 0
                    ? "An interrupted transfer cannot be cleaned up now: its folders cannot be reached."
                    : $"An interrupted transfer into {result.Unreachable[0]} cannot be cleaned up now: its folders cannot be reached."
                : result.Unreachable.Length == 0
                    ? $"{unreachable} interrupted transfers cannot be cleaned up now: their folders cannot be reached."
                    : $"{unreachable} interrupted transfers cannot be cleaned up now: their folders cannot be reached "
                      + $"(into {Named(result.Unreachable, unreachable)}).";
            sentences.Add(transfers + " SumaFile will look again at each start.");
        }

        var recycled = RecycledCount(result);
        if (recycled > 0)
        {
            var files = recycled == 1
                ? "1 file that was being replaced is in the Recycle Bin and can be restored from there"
                : $"{recycled} files that were being replaced are in the Recycle Bin and can be restored from there";
            sentences.Add(result.Recycled.Length > 0 ? $"{files} ({Named(result.Recycled, recycled)})." : files + ".");
        }

        var kept = KeptCount(result);
        if (kept > 0)
        {
            // After a sentence that names the interrupted transfer, this one need not.
            var whose = sentences.Count > 0 ? "" : " of an interrupted transfer";
            var sentence = kept == 1
                ? $"1 file{whose} was kept because it may be the only copy"
                : $"{kept} files{whose} were kept because they may be the only copy";
            if (result.Kept.Length > 0)
            {
                sentence += ": " + Named(result.Kept, kept);
            }

            sentences.Add(sentence);
        }

        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }

    /// <summary>
    /// Whether a file was kept, a folder could not be cleaned up, or a replaced file is in the Recycle Bin with
    /// nothing under its name: the message is then a warning, and the user has something to look at.
    /// </summary>
    public static bool IsWarning(InterruptedTransfers result) =>
        result.ReviewRequired > 0 || result.QueueReview > 0 || KeptCount(result) > 0 || Math.Max(result.FailedCount, result.Failed.Length) > 0 || RecycledCount(result) > 0;

    /// <summary>Whether the message gets a Continue button: a transfer that was cut short can be started again.</summary>
    public static bool CanContinue(InterruptedTransfers result) => Continuations(result).Count > 0;

    /// <summary>
    /// Whether the message gets a Delete kept files button: a transfer left large files that can be continued,
    /// and the user may not want them.
    /// </summary>
    public static bool CanDeleteKept(InterruptedTransfers result) => KeptDestinations(result).Length > 0;

    /// <summary>The destination of every large file the transfers at start kept: what Delete kept files deletes.</summary>
    public static string[] KeptDestinations(InterruptedTransfers result) =>
    [
        .. result.Resumable
            .SelectMany(transfer => transfer.KeptFiles)
            .Select(kept => kept.Destination)
            .Where(destination => !string.IsNullOrWhiteSpace(destination)),
    ];

    /// <summary>
    /// What Continue starts, a transfer for each entry this version can read: a copy or a move into a folder, of
    /// the items that have a source and a destination. Each item is started with the action "error", whatever
    /// the list says: the file service then recognizes what was already transferred, and asks about the rest.
    /// A transfer that was cut short goes over what was selected, and takes the files it kept over on the way.
    /// One that had ended is continued for its kept files alone: nothing else of it is walked or read again.
    /// </summary>
    public static IReadOnlyList<InterruptedTransferContinuation> Continuations(InterruptedTransfers result)
    {
        var plans = new List<InterruptedTransferContinuation>(result.Resumable.Length);
        foreach (var transfer in result.Resumable)
        {
            if (transfer.Operation is not ("copy" or "move") || string.IsNullOrWhiteSpace(transfer.Destination))
            {
                continue;
            }

            TransferKept[] kept =
            [
                .. transfer.KeptFiles.Where(file =>
                    !string.IsNullOrWhiteSpace(file.Source) && !string.IsNullOrWhiteSpace(file.Destination)),
            ];
            var items = transfer.Ended
                ? Exact(kept.Select(file => new TransferItemRequest { Source = file.Source, Destination = file.Destination }))
                : Exact(transfer.Items);
            if (items.Length > 0)
            {
                plans.Add(new InterruptedTransferContinuation(
                    transfer.Operation == "move",
                    transfer.Destination,
                    items.Select(item => item.Source).ToArray(),
                    items)
                {
                    Ended = transfer.Ended,
                    Kept = kept,
                });
            }
        }

        return plans;
    }

    /// <summary>
    /// What is still offered once the kept files of <paramref name="continuations"/> were deleted: the transfers
    /// that were cut short, over what was selected, with nothing kept. A file that had been kept is then
    /// copied from its first byte. A transfer that was offered for its kept files alone has nothing left.
    /// </summary>
    public static IReadOnlyList<InterruptedTransferContinuation> WithoutKeptFiles(
        IReadOnlyList<InterruptedTransferContinuation> continuations)
    {
        ArgumentNullException.ThrowIfNull(continuations);
        return [.. continuations.Where(transfer => !transfer.Ended).Select(transfer => transfer with { Kept = [] })];
    }

    /// <summary>
    /// What the message bar says of transfers that can be continued, as <see cref="Message"/> says it; null for
    /// none. It is the whole message once the kept files of an offer were deleted.
    /// </summary>
    public static string? ContinueMessage(IReadOnlyList<InterruptedTransferContinuation> continuations)
    {
        ArgumentNullException.ThrowIfNull(continuations);
        var sentences = new List<string>(2);
        AddContinuable(sentences, continuations);
        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }

    /// <summary>The sentence about the transfers that can be continued, and the one about how long kept files stay.</summary>
    private static void AddContinuable(List<string> sentences, IReadOnlyList<InterruptedTransferContinuation> resumable)
    {
        var keptFiles = resumable.Sum(transfer => transfer.Kept.Length);
        var keptBytes = resumable.SelectMany(transfer => transfer.Kept).Aggregate(0UL, (sum, kept) => sum + kept.Bytes);
        // "2 files go on where they stopped (3 GB kept)": the large files that are not copied again.
        var goOn = keptFiles == 1
            ? $"1 file goes on where it stopped ({TransferProgressFormatter.FormatBytes(keptBytes)} kept)"
            : $"{keptFiles:N0} files go on where they stopped ({TransferProgressFormatter.FormatBytes(keptBytes)} kept)";
        if (resumable.Count == 1)
        {
            var what = resumable[0].Move ? "move" : "copy";
            var into = $"The {what} into {resumable[0].Destination}";
            sentences.Add(
                keptFiles == 0 ? $"{into} was cut short and can be continued."
                : resumable[0].Ended
                    ? $"{into} left {(keptFiles == 1 ? "1 file" : $"{keptFiles:N0} files")} that can be continued "
                      + $"({TransferProgressFormatter.FormatBytes(keptBytes)} kept)."
                    : $"{into} was cut short and can be continued: {goOn}.");
        }
        else if (resumable.Count > 1)
        {
            var into = Named(resumable.Select(transfer => transfer.Destination).ToArray(), resumable.Count);
            sentences.Add(
                keptFiles == 0
                    ? $"{resumable.Count} transfers were cut short and can be continued (into {into})."
                    : $"{resumable.Count} transfers can be continued (into {into}): {goOn}.");
        }

        if (keptFiles > 0)
        {
            sentences.Add($"Kept files are deleted after {TransferKeptFiles.DaysKept} days.");
        }
    }

    /// <summary>The items that name a source and a destination, each with the action "error".</summary>
    private static TransferItemRequest[] Exact(IEnumerable<TransferItemRequest> items) =>
    [
        .. items
            .Where(item => !string.IsNullOrWhiteSpace(item.Source) && !string.IsNullOrWhiteSpace(item.Destination))
            .Select(item => new TransferItemRequest { Source = item.Source, Destination = item.Destination, Action = "error" }),
    ];

    /// <summary>The first three of <paramref name="paths"/>, and how many more of <paramref name="count"/> there are.</summary>
    private static string Named(string[] paths, int count)
    {
        var named = paths.Take(MostNamed).ToArray();
        var text = string.Join(", ", named);
        return count > named.Length ? $"{text} and {count - named.Length} more" : text;
    }

    /// <summary>The service's count; the list alone when a service does not send one.</summary>
    private static int KeptCount(InterruptedTransfers result) => Math.Max(result.KeptCount, result.Kept.Length);

    /// <summary>As <see cref="KeptCount"/>, for the replaced files that are in the Recycle Bin.</summary>
    private static int RecycledCount(InterruptedTransfers result) =>
        Math.Max(result.RecycledCount, result.Recycled.Length);

    private static string Counted(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
}

/// <summary>
/// One transfer that Continue starts: the selected items that are left of a transfer that was cut short.
/// </summary>
/// <param name="Move">A move; otherwise a copy.</param>
/// <param name="Destination">The folder the transfer goes into.</param>
/// <param name="Sources">The sources of <paramref name="Items"/>, for the row's title and the queue.</param>
/// <param name="Items">Each item with the exact path it goes to and the action "error".</param>
public sealed record InterruptedTransferContinuation(
    bool Move,
    string Destination,
    string[] Sources,
    TransferItemRequest[] Items)
{
    /// <summary>The transfer had ended: <see cref="Items"/> are its kept files, and nothing else is done again.</summary>
    public bool Ended { get; init; }

    /// <summary>The durable job, if this is also present in the desktop queue.</summary>
    public Guid? QueueId { get; init; }

    /// <summary>
    /// The large files of the transfer that were kept to be continued: what the row that continues it starts
    /// out with, so that cancelling or removing it deletes them.
    /// </summary>
    public TransferKept[] Kept { get; init; } = [];
}
