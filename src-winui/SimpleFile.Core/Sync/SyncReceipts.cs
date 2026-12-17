using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private sealed partial class Execution
    {
        private SyncTransferHold? _hold;

        private SyncTransferHold Hold(string root, IEnumerable<Copy> copies, Exception error) =>
            _hold ??= new SyncTransferHold(root, copies.Select(copy => new TransferItemRequest
            {
                Source = copy.Source, Destination = copy.Destination,
            }).ToArray(), error);

        private sealed record Copy(SyncRow Row, string Source, string Destination, string Stage, string SourceStamp)
        {
            internal bool Staged => Stage != Destination;
            internal TransferItemRequest Request => new() { Source = Source, Destination = Stage, Action = "create-only" };
            internal TransferResult? Receipt { get; private set; }
            private string? _problem;

            internal void Accept(TransferResult result)
            {
                if (_problem is not null) return;
                if (Receipt is not null)
                {
                    // Never let the last of two conflicting receipts identify a file for cleanup.
                    if (Receipt.Revision != result.Revision || result.Source != Source) Receipt = null;
                    _problem = $"Multiple transfer records for {Row.Path}. Check {Stage}";
                }
                else if (result.Source != Source)
                    _problem = $"Unexpected transfer source for {Row.Path}. Check {Stage}";
                else Receipt = result;
            }

            internal TransferResult RequireReceipt(string? error = null)
            {
                if (_problem is not null) throw new IOException(_problem);
                if (Receipt is null)
                    throw new IOException(error ?? $"No matching transfer record for {Row.Path}.");
                if (Receipt.StreamsOmitted)
                    throw new IOException($"The copy of {Row.Path} lost alternate data streams. Check the destination drive.");
                if (Staged && string.IsNullOrEmpty(Receipt.Revision))
                    throw new IOException($"Cannot identify the temporary copy of {Row.Path}. Inspect {Stage}");
                return Receipt;
            }
        }

        private static string TemporaryName(string destination) =>
            Path.Combine(Path.GetDirectoryName(destination)!, $".sumafile-sync-{Guid.NewGuid():N}.tmp");

        // A cancelled or failed transfer can still have written complete files.
        // Record only the exact source/destination pairs requested by this plan.
        // Their receipts are needed for cleanup even when nothing can be published.
        private async Task<(string? Error, TransferCanceledException? Cancelled)> TransferAsync(
            IReadOnlyList<Copy> pending, string to, ulong stagedBytes = 0)
        {
            var requested = pending.ToDictionary(item => item.Stage, StringComparer.Ordinal);
            IReadOnlyList<TransferResult> receipts;
            string? error = null;
            TransferCanceledException? cancelled = null;
            try
            {
                receipts = await transport.CopyAsync(pending.Select(item => item.Request).ToArray(), to, control,
                    TrackCopy(stagedBytes), token).ConfigureAwait(false);
            }
            catch (Exception e) when (TransferHoldReview.Required(e.Message, (e as TransferOperationException)?.Outcome)
                || TransferHoldReview.LostReply(e))
            {
                Hold(to, pending, e);
                receipts = (e as TransferOperationException)?.Outcome.Committed ?? [];
            }
            catch (TransferOperationException e) { receipts = e.Outcome.Committed; error = e.Message; }
            catch (TransferCanceledException e) { receipts = e.Committed; cancelled = e; }
            catch (Exception e) when (Recoverable(e)) { return (e.Message, null); }

            var unexpected = false;
            foreach (var result in receipts)
            {
                if (result?.Destination is { Length: > 0 } path && requested.TryGetValue(path, out var item))
                    item.Accept(result);
                else unexpected = true;
            }
            try
            {
                foreach (var item in pending)
                    if (item.Staged && item.Receipt is { } receipt)
                        _versions.NoteStage(to, item.Row.Path, item.Stage, receipt.Revision, item.SourceStamp);
            }
            catch (IOException) when (_hold is not null) { throw _hold; }
            if (_hold is not null) throw _hold;
            if (unexpected && cancelled is null)
                throw new IOException("The transfer returned an unexpected destination. Check both folders and compare again.");
            return (error, cancelled);
        }

        private void RemoveStage(string root, Copy copy)
        {
            if (_hold is null && copy.Staged && copy.Receipt?.Revision is { Length: > 0 } revision)
                RemoveStagingFile(root, copy.Stage, revision);
        }
    }
}
