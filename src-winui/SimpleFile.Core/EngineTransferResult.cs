namespace SimpleFile.Core;

// An Explorer window and the recovery window can both present a reviewed
// selection. Report only settled rows and keep partial outcomes visible.
internal sealed record EngineTransferResult(TransferOperationStatus Status, bool AnyCompleted, string Message)
{
    internal static EngineTransferResult Summarize(IReadOnlyList<TransferOperationStatus> outcomes,
        string firstSource, bool move, bool replace)
    {
        if (outcomes.Count == 0 || replace && (move || outcomes.Count != 1))
            throw new ArgumentException("Expected a nonempty transfer or a single replacement.");
        var completed = outcomes.Count(status => status == TransferOperationStatus.Completed);
        var cancelled = outcomes.Count(status => status == TransferOperationStatus.Cancelled);
        var skipped = outcomes.Count(status => status == TransferOperationStatus.Skipped);
        var failed = outcomes.Count - completed - cancelled - skipped;
        if (completed == outcomes.Count)
        {
            var label = completed == 1 ? Path.GetFileName(firstSource) : $"{completed} files";
            return new(TransferOperationStatus.Completed, true, replace
                ? $"Replaced {label}. The original is retained for Undo in the background window."
                : move ? $"Moved {label}. Check the background window for Undo."
                : $"Copied {label}. Check the background window for Undo.");
        }
        if (skipped == outcomes.Count)
            return new(TransferOperationStatus.Skipped, false, skipped == 1
                ? "Skipped one existing file. Nothing was replaced."
                : $"Skipped {skipped} existing files. Nothing was replaced.");
        if (move && outcomes.Count == 1 && cancelled == 1)
            return new(TransferOperationStatus.Cancelled, false, "Move cancelled before starting.");

        var status = failed > 0 ? TransferOperationStatus.Failed :
            cancelled > 0 ? TransferOperationStatus.Cancelled : TransferOperationStatus.Completed;
        var summary = $"{completed} {(move ? "moved" : "copied")}, {skipped} skipped, " +
            $"{cancelled} cancelled, {failed} failed or unconfirmed.";
        return new(status, completed > 0, status == TransferOperationStatus.Completed
            ? summary : $"{summary} Check recent transfers and both folders.");
    }
}
