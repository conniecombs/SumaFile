using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private sealed partial class Execution
    {
        private string ConflictName(string path)
        {
            var folder = Path.GetDirectoryName(path) ?? "";
            var name = Path.GetFileName(path);
            var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            for (var attempt = 1; attempt <= 1000; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var counter = attempt == 1 ? "" : $" {attempt}";
                var relative = Path.Combine(folder, SyncPaths.WithSuffix(name, $" (conflict {today}){counter}"));
                if (!SyncPaths.Current(Pair.Right, SyncPaths.Resolve(Pair.Right, relative)).Present
                    && !SyncPaths.Current(Pair.Left, SyncPaths.Resolve(Pair.Left, relative)).Present)
                    return relative;
            }
            throw new IOException("Could not find a free conflict name.");
        }

        private async Task StageConflictAsync(string root, Copy copy, ulong priorBytes)
        {
            await control.ReadyAsync(token).ConfigureAwait(false);
            CheckRoots();
            Validate(copy.Row);
            if (!SyncPaths.CheckParents(root, copy.Stage, includeHidden: Pair.IncludeHidden))
                throw new IOException("A conflict folder was removed.");
            var outcome = await TransferAsync([copy], root, priorBytes).ConfigureAwait(false);
            if (outcome.Cancelled is not null) throw outcome.Cancelled;
            if (outcome.Error is not null) throw new IOException(outcome.Error);
            copy.RequireReceipt();
        }

        private static void RequireConflictStage(string root, Copy copy, long size, SafeFileHandle? held)
        {
            var file = SyncPaths.Current(root, copy.Stage);
            if (file.Kind != SyncEntryKind.File || file.Size != size)
                throw new IOException($"A conflict copy changed during transfer. {copy.Stage}");
            FileRevision.RequireHeldName(held, copy.Stage, copy.RequireReceipt().Revision!);
        }

        private async Task KeepBothAsync(SyncRow row)
        {
            if (row.Left.Kind != SyncEntryKind.File || row.Right.Kind != SyncEntryKind.File)
                throw new IOException("Keep both is available only for two files.");
            var relative = ConflictName(row.Path);
            var left = SyncPaths.Resolve(Pair.Left, row.Path);
            var right = SyncPaths.Resolve(Pair.Right, row.Path);
            var leftCopy = SyncPaths.Resolve(Pair.Left, relative);
            var rightCopy = SyncPaths.Resolve(Pair.Right, relative);
            var first = new Copy(row, right, leftCopy, TemporaryName(leftCopy), FileRevision.Read(right));
            var second = new Copy(row, left, right, TemporaryName(right), FileRevision.Read(left));
            var publishingLeft = true;

            // A visible conflict name is a real file in the next comparison.
            // Keep both copies private until both have finished and passed review.
            try
            {
                await StageConflictAsync(Pair.Left, first, 0).ConfigureAwait(false);
                transport.Checkpoint(SyncCheckpoint.ConflictFirstStaged);
                await StageConflictAsync(Pair.Right, second, (ulong)row.Right.Size).ConfigureAwait(false);
                transport.Checkpoint(SyncCheckpoint.ConflictBothStaged);
                await control.ReadyAsync(token).ConfigureAwait(false);
                CheckRoots();
                Validate(row);
                using var leftStage = FileRevision.HoldForRename(first.Stage);
                using var rightStage = FileRevision.HoldForRename(second.Stage);
                if (Pair.CompareContents)
                {
                    RequireDigest(Pair.Left, first.Stage, SyncPaths.Current(Pair.Left, first.Stage), 0, row.RightHash, stage: true);
                    RequireDigest(Pair.Right, second.Stage, SyncPaths.Current(Pair.Right, second.Stage), 0, row.LeftHash, stage: true);
                    VerifyReviewedFiles(row);
                }
                // A reader that denies rename must stop the operation before
                // either side acquires a conflict name.
                using var source = FileRevision.OpenOrdinaryFile(left);
                using var original = FileRevision.HoldForRename(right);
                Validate(row);
                RequireConflictStage(Pair.Left, first, row.Right.Size, leftStage);
                RequireConflictStage(Pair.Right, second, row.Left.Size, rightStage);
                if (SyncPaths.Current(Pair.Right, rightCopy).Present || SyncPaths.Current(Pair.Left, leftCopy).Present)
                    throw new IOException($"The conflict name is now in use. Compare again. {relative}");
                token.ThrowIfCancellationRequested();

                FileRevision.RenameHeld(leftStage, first.Stage, leftCopy);
                var renamed = false;
                try
                {
                    transport.Checkpoint(SyncCheckpoint.ConflictCopyPublished);
                    FileRevision.RequireHeldName(leftStage, leftCopy);
                    FileRevision.RequireHeldName(original, right);
                    Validate(row);
                    RequireConflictStage(Pair.Right, second, row.Left.Size, rightStage);
                    token.ThrowIfCancellationRequested();
                    BeginReplacement(row.Path);
                    publishingLeft = false;
                    FileRevision.RenameHeld(original, right, rightCopy);
                    renamed = true;
                    transport.Checkpoint(SyncCheckpoint.ConflictRenamed);
                    FileRevision.RequireHeldName(original, rightCopy);
                    FileRevision.RequireHeldName(leftStage, leftCopy);
                    RequireConflictStage(Pair.Right, second, row.Left.Size, rightStage);
                    FileRevision.RenameHeld(rightStage, second.Stage, right);
                }
                catch (Exception e) when (!SyncTransferHold.Disconnected(e))
                {
                    RollBackConflict(row, first, rightCopy, renamed, leftStage, original);
                    throw;
                }
                FileRevision.RequireHeldName(leftStage, leftCopy);
                FileRevision.RequireHeldName(original, rightCopy);
                FileRevision.RequireHeldName(rightStage, right);
                RecordCurrent(row.Path, row.LeftHash);
                RecordCurrent(relative, row.RightHash);
                Complete(row, row.Left.Size + row.Right.Size, relative);
            }
            catch (Exception e) when (SyncTransferHold.Disconnected(e))
            {
                // Do not roll back through a stale handle after losing the
                // acknowledgement of a rename on either side.
                throw publishingLeft ? Hold(Pair.Left, [first], e) : Hold(Pair.Right, [second], e);
            }
            finally
            {
                RemoveStage(Pair.Left, first);
                RemoveStage(Pair.Right, second);
            }
        }

        private void RollBackConflict(SyncRow row, Copy first, string rightCopy, bool renamed,
            SafeFileHandle? leftStage, SafeFileHandle? original)
        {
            // A new occupant at either name must survive. Withdraw the left
            // copy only when the original on the right is still identifiable.
            try
            {
                CheckRoots();
                var right = first.Source;
                if (renamed)
                {
                    if (SyncPaths.Current(Pair.Right, right).Present
                        || SyncPaths.Current(Pair.Right, rightCopy) != row.Right
                        || !SyncVersions.SameAfterMove(first.SourceStamp, FileRevision.Read(rightCopy))) return;
                    FileRevision.RequireHeldName(original, rightCopy);
                    FileRevision.RenameHeld(original, rightCopy, right);
                }
                if (SyncPaths.Current(Pair.Right, right) != row.Right
                    || !SyncVersions.SameAfterMove(first.SourceStamp, FileRevision.Read(right))
                    || !SyncPaths.CheckParents(Pair.Left, first.Destination)) return;
                var stamp = first.RequireReceipt().Revision!;
                if (!SyncVersions.SameAfterMove(stamp, FileRevision.Read(first.Destination))) return;
                FileRevision.RequireHeldName(leftStage, first.Destination);
                FileRevision.RenameHeld(leftStage, first.Destination, first.Stage);
                var restored = FileRevision.Read(first.Stage);
                if (SyncVersions.SameAfterMove(stamp, restored))
                    // This handle already has delete access. Use it for cleanup
                    // and let the outer finally forget the stage after close.
                    FileRevision.DeleteConfirmed(first.Stage, restored, held: leftStage);
            }
            catch (Exception e) when (Recoverable(e) && !SyncTransferHold.Disconnected(e))
            {
                // Leave any uncertain copies for review and retain the original failure.
            }
        }
    }
}
