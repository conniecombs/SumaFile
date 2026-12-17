using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private sealed partial class Execution
    {
        private sealed class InlineProgress(Action<ProgressUpdate> onProgress) : IProgress<ProgressUpdate>
        {
            public void Report(ProgressUpdate value) => onProgress(value);
        }

        private IProgress<ProgressUpdate> TrackCopy(ulong staged = 0)
        {
            var before = _transferred;
            var copied = (ulong)Bytes + staged;
            return new InlineProgress(p =>
            {
                _transferred = Math.Max(_transferred, before + p.Transferred);
                // The first progress message can arrive before the parallel
                // workers aggregate their current file positions.
                var current = p.Current == 0 ? Math.Min(p.Transferred, p.Total) : p.Current;
                _copied = Math.Max(_copied, copied + current);
                Report(Path.GetFileName(p.CurrentItem));
            });
        }

        private async Task CopyBatchAsync(List<SyncRow> batch, bool allowReview = true)
        {
            await control.ReadyAsync(token).ConfigureAwait(false);
            CheckRoots();
            var right = batch[0].Action == SyncAction.CopyRight;
            var from = right ? Pair.Left : Pair.Right;
            var to = right ? Pair.Right : Pair.Left;
            var pending = new List<Copy>(batch.Count);
            List<SyncRow>? conflicts = null;
            foreach (var row in batch)
            {
                try
                {
                    if (Validate(row, allowReview) is { } changed)
                    {
                        (conflicts ??= []).Add(changed);
                        continue;
                    }
                    var destination = SyncPaths.Resolve(to, row.Path);
                    if (!SyncPaths.CheckParents(to, destination, includeHidden: Pair.IncludeHidden)) throw new IOException("A parent folder is missing or was excluded.");
                    var stage = row.Replace || Pair.CompareContents
                        ? TemporaryName(destination)
                        : destination;
                    var source = SyncPaths.Resolve(from, row.Path);
                    pending.Add(new(row, source, destination, stage, stage != destination ? FileRevision.Read(source) : ""));
                }
                catch (Exception e) when (Recoverable(e)) { Failure(row, e.Message); }
            }
            // Finish the checked batch before a dialog can hold it up.
            if (pending.Count > 0) await PublishBatchAsync(pending, right, from, to).ConfigureAwait(false);
            if (conflicts is null) return;
            foreach (var changed in conflicts)
            {
                try { await ReviewConflictAsync(changed).ConfigureAwait(false); }
                catch (Exception e) when (Recoverable(e)) { Failure(changed, e.Message); }
            }
        }

        private async Task PublishBatchAsync(List<Copy> pending, bool right, string from, string to)
        {
            try
            {
                (string? Error, TransferCanceledException? Cancelled) outcome;
                try { outcome = await TransferAsync(pending, to).ConfigureAwait(false); }
                catch (Exception e) when (Recoverable(e))
                {
                    foreach (var item in pending) Failure(item.Row, e.Message);
                    return;
                }

                transport.Checkpoint(SyncCheckpoint.Staged);
                foreach (var item in pending)
                {
                    // Record files already written to their final names. Never start
                    // a replacement after the service has reported cancellation,
                    // even if the local cancellation token has not fired.
                    if ((outcome.Cancelled is not null || token.IsCancellationRequested)
                        && (item.Staged || item.Receipt is null)) continue;
                    try
                    {
                        var receipt = item.RequireReceipt(outcome.Error);
                        await PublishCopyAsync(item, receipt, right, from, to).ConfigureAwait(false);
                    }
                    catch (Exception e) when (SyncTransferHold.Disconnected(e)) { throw Hold(to, pending, e); }
                    catch (Exception e) when (Recoverable(e)) { Failure(item.Row, e.Message); }
                    Report(item.Row.Path);
                }
                if (outcome.Cancelled is not null) throw outcome.Cancelled;
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                // A cancelled digest or failed journal write can exit midway through
                // a batch. Later stages also have receipts and need the same cleanup.
                foreach (var item in pending) RemoveStage(to, item);
            }
        }

        private async Task PublishCopyAsync(Copy item, TransferResult receipt, bool right, string from, string to)
        {
            var row = item.Row;
            var source = right ? row.Left : row.Right;
            var stageStamp = SyncPaths.Current(to, item.Stage);
            var sourceChange = right ? row.LeftChange : row.RightChange;
            if (stageStamp.Kind != SyncEntryKind.File || stageStamp.Size != source.Size
                || SyncPaths.Current(from, item.Source, Pair.IncludeHidden) != source
                || sourceChange != 0 && FileRevision.ChangeTime(item.Source) != sourceChange)
                throw new IOException($"The source or the copy of {row.Path} changed during transfer.");
            if (item.Staged && control.IsPaused)
            {
                await control.ReadyAsync(token).ConfigureAwait(false);
                CheckRoots();
            }
            using var held = item.Staged ? FileRevision.HoldForRename(item.Stage) : null;
            if (item.Staged)
            {
                token.ThrowIfCancellationRequested();
                // A pause or a slow versions folder can leave an arbitrary gap
                // between copying the file and retiring the original. Check the
                // stage at the last step before retirement and again at publication.
                void RequireStage()
                {
                    if (SyncPaths.Current(to, item.Stage, Pair.IncludeHidden) != stageStamp)
                        throw new IOException($"The temporary copy changed or disappeared. Compare again. {row.Path}");
                    FileRevision.RequireHeldName(held, item.Stage, receipt.Revision!);
                }
                void BeforeRetire()
                {
                    VerifyReviewedFiles(row);
                    Validate(row);
                    RequireStage();
                    token.ThrowIfCancellationRequested();
                    if (row.Replace) BeginReplacement(row.Path);
                }
                RequireDigest(to, item.Stage, stageStamp, 0, right ? row.LeftHash : row.RightHash, stage: true);
                var previous = right ? row.Right : row.Left;
                if (!row.Replace)
                {
                    BeforeRetire();
                    FileRevision.RenameHeld(held, item.Stage, item.Destination);
                }
                else if (Pair.Permanent && previous.Kind == SyncEntryKind.File)
                {
                    // A same-directory rename replaces an ordinary file in
                    // one operation. Never delete it first if the move can fail.
                    _versions.ReplacePermanentFile(held, item.Stage, item.Destination, row.Path, approval.AllowPermanent, BeforeRetire);
                }
                else
                {
                    await _versions.RetireAsync(to, row.Path, previous, approval.AllowPermanent,
                        right ? row.RightChange : row.LeftChange, BeforeRetire).ConfigureAwait(false);
                    transport.Checkpoint(SyncCheckpoint.Retired);
                    RequireStage();
                    FileRevision.RenameHeld(held, item.Stage, item.Destination);
                }
                transport.Checkpoint(SyncCheckpoint.Published);
            }
            var target = item.Staged ? SyncPaths.Current(to, item.Destination) : stageStamp;
            if (item.Staged) FileRevision.RequireHeldName(held, item.Destination);
            else if (receipt.Revision is { Length: > 0 }) FileRevision.Require(item.Destination, receipt.Revision);
            Record(row.Path, right ? source : target, right ? target : source, right ? row.LeftHash : row.RightHash);
            transport.Checkpoint(SyncCheckpoint.Recorded);
            Complete(row, source.Size);
        }

        // Only a positively identified, uncommitted temporary copy is ours to remove.
        private void RemoveStagingFile(string root, string stage, string? revision)
        {
            if (string.IsNullOrEmpty(revision)) return;
            try
            {
                if (!SyncPaths.CheckParents(root, stage)) return;
                if (FileRevision.Read(stage) == revision) FileRevision.DeleteConfirmed(stage, revision);
                if (!SyncPaths.Current(root, stage).Present) _versions.ForgetStage(stage);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }
}
