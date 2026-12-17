using System.Diagnostics;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed record SyncJournalSummary(Guid PairId, string Run, long Versioned, long Recycled, long Permanent);

public sealed record SyncApproval(bool AllowEmpty = false, bool AllowManyDeletions = false, bool AllowPermanent = false);
public sealed record SyncReport(long Completed, long Failed, long Skipped, long Versioned, long Recycled,
    long Bytes, IReadOnlyList<TransferFailure> Problems)
{
    public string Summary => $"{Completed:N0} done · {Failed:N0} failed · {Skipped:N0} skipped · {Versioned:N0} kept in versions · {Recycled:N0} recycled";
}

public sealed partial class SyncPlan
{
    public async Task<SyncReport> RunAsync(FileOperationService service, SyncApproval approval, SyncControl? control = null,
        IProgress<SyncProgress>? progress = null, CancellationToken token = default)
    {
        var store = control?.ReviewStore ?? new TransferQueueStore();
        await SyncTransferHold.CheckRootsAsync(Pair, store, service.ReviewTransferHoldAsync, token).ConfigureAwait(false);
        var policy = await TransferPolicyStore.LoadAsync(service, token).ConfigureAwait(false);
        policy = policy with { Inplace = false, VerifyContents = Pair.VerifyCopies || policy.VerifiesContents };
        try
        {
            return await ExecuteAsync(new ServiceSyncTransport(service, policy), approval, control ?? new(),
                progress, service.Journal, token).ConfigureAwait(false);
        }
        catch (SyncTransferHold hold)
        {
            hold.Save(store);
            throw;
        }
    }

    internal Task<SyncReport> ExecuteAsync(ISyncTransport transport, SyncApproval approval, SyncControl control,
        IProgress<SyncProgress>? progress = null, OperationJournal? journal = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("This preview is already running or was used. Preview the pair again.");
        try
        {
            if (Summary.Conflicts != 0) throw new InvalidOperationException("Resolve or skip every conflict before running.");
            if (Summary.EmptyWarning && !approval.AllowEmpty)
                throw new InvalidOperationException("A side came back empty. Check that both folders are connected.");
            if (Summary.DeletionWarning && !approval.AllowManyDeletions)
                throw new InvalidOperationException("Confirm this many deletions before running.");
            if (Pair.Permanent && Summary.Replacements + Summary.Deletes > 0 && !approval.AllowPermanent)
                throw new InvalidOperationException("Confirm permanent removal before running.");
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            throw;
        }

        return Task.Run(async () =>
        {
            var id = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            var operation = "Sync " + Pair.Name;
            var run = new Execution(this, transport, approval, control, progress, token);
            // Recovery needs the pair and run even if the process never writes its closing entry.
            journal?.Started(operation, id, [Pair.Left], Pair.Right, new() { Sync = run.JournalSummary });
            OperationSummary History() => new()
            {
                Duration = clock.Elapsed, Bytes = (ulong)run.Bytes, Files = (ulong)run.Completed,
                Items = (int)Math.Min(int.MaxValue, Summary.Actions), Skipped = (int)Math.Min(int.MaxValue, run.Skipped),
                Failures = run.Problems,
                FailureCount = run.Failed == 0 ? null : (int)Math.Min(int.MaxValue, run.Failed),
                Sync = run.JournalSummary,
            };
            var status = SyncRunStatus.Failed;
            string? error = null;
            try
            {
                var report = await run.ApplyAsync().ConfigureAwait(false);
                if (report.Failed == 0) journal?.Completed(operation, id, History());
                else journal?.Failed(operation, id, new IOException(report.Summary), History());
                if (report.Failed == 0) status = SyncRunStatus.Completed;
                return report;
            }
            catch (OperationCanceledException)
            {
                status = SyncRunStatus.Cancelled;
                journal?.Cancelled(operation, id, History());
                throw;
            }
            catch (Exception e)
            {
                error = e.Message;
                journal?.Failed(operation, id, e, History());
                throw;
            }
            finally { Results = run.Finish(status, error); }
        });
    }

    private sealed partial class Execution(SyncPlan plan, ISyncTransport transport, SyncApproval approval,
        SyncControl control, IProgress<SyncProgress>? progress, CancellationToken token)
    {
        private SyncPair Pair => plan.Pair;
        private LocalDatabase _db = null!;
        private SyncVersions _versions = null!;
        private LocalDatabase.Statement _record = null!, _forget = null!, _replacing = null!;
        public long Completed { get; private set; }
        public long Failed { get; private set; }
        private long _conflictsSkipped;
        private SyncConflictDecision? _remaining;
        public long Skipped => plan.Summary.Skipped + plan.Summary.Blocked + _conflictsSkipped;
        public long Bytes { get; private set; }
        private ulong _transferred, _copied;
        public List<TransferFailure> Problems { get; } = [];
        private readonly string _run = SyncVersions.NewRun();
        public SyncJournalSummary JournalSummary =>
            new(Pair.Id, _run, _versions?.Versioned ?? 0, _versions?.Recycled ?? 0, _versions?.Permanent ?? 0);
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private const int BatchSize = 128;

        private void CheckRoots()
        {
            if (!string.Equals(SyncPaths.VerifyRoot(Pair.Left), plan._resolvedLeft, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(SyncPaths.VerifyRoot(Pair.Right), plan._resolvedRight, StringComparison.OrdinalIgnoreCase)
                || plan._leftIdentity.Length > 0 && plan._leftIdentity != SyncPaths.RootIdentity(Pair.Left)
                || plan._rightIdentity.Length > 0 && plan._rightIdentity != SyncPaths.RootIdentity(Pair.Right))
                throw new IOException("A sync root changed after the preview. Check both drives.");
        }

        public async Task<SyncReport> ApplyAsync()
        {
            await control.ReadyAsync(token).ConfigureAwait(false);
            CheckRoots();
            SyncPaths.CheckListing(Pair.Left, plan._leftCount);
            SyncPaths.CheckListing(Pair.Right, plan._rightCount);
            using var db = new LocalDatabase(plan._file);
            _db = db;
            db.Execute("PRAGMA synchronous=NORMAL;");
            using var receipts = plan._versionsFile is null ? null : new LocalDatabase(plan._versionsFile);
            SyncVersions.Prepare(receipts ?? db);
            CaptureDecisions(db);
            plan.StartBaseline(db);
            _versions = new SyncVersions(receipts ?? db, Pair, transport, _run);
            _versions.Prune(token);
            using var record = db.Prepare($"INSERT OR REPLACE INTO history(k,{Both}) VALUES(?,?,?,?,?,?,?,?,?,?,?)");
            using var forget = db.Prepare("DELETE FROM history WHERE k=?");
            using var replacing = db.Prepare($"INSERT OR REPLACE INTO history(k,lk,rk) VALUES(?,{Replacing},{Replacing})");
            _replacing = replacing;
            _record = record;
            _forget = forget;
            // Parent creation is shallowest first. Deletions are deepest first and
            // after successful copies. A folder becoming a file waits for the
            // reviewed children to leave. No recursive deletion is used.
            using var rows = db.Prepare($"SELECT {Columns}{Joined}" + $"""
                WHERE c.action IN ({(int)SyncAction.CopyRight},{(int)SyncAction.CopyLeft},
                  {(int)SyncAction.DeleteRight},{(int)SyncAction.DeleteLeft},{(int)SyncAction.KeepBoth})
                ORDER BY CASE
                  WHEN c.action={(int)SyncAction.CopyRight} AND i.lk=2 OR c.action={(int)SyncAction.CopyLeft} AND i.rk=2 THEN 1
                  WHEN c.action={(int)SyncAction.CopyRight} AND i.rk=2 OR c.action={(int)SyncAction.CopyLeft} AND i.lk=2 THEN 6
                  WHEN c.action IN ({(int)SyncAction.DeleteRight},{(int)SyncAction.DeleteLeft}) THEN 5
                  WHEN c.action={(int)SyncAction.CopyRight} THEN 2 ELSE 3 END,
                  CASE WHEN c.action IN ({(int)SyncAction.DeleteRight},{(int)SyncAction.DeleteLeft})
                    THEN -i.depth ELSE i.depth END, i.k
                """);
            var batch = new List<SyncRow>(BatchSize);
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var row = ReadRow(rows);
                var copy = row.Action == SyncAction.CopyRight && row.Left.Kind == SyncEntryKind.File
                    || row.Action == SyncAction.CopyLeft && row.Right.Kind == SyncEntryKind.File;
                if (batch.Count > 0 && (!copy || batch[0].Action != row.Action || batch.Count >= BatchSize))
                {
                    await CopyBatchAsync(batch).ConfigureAwait(false);
                    batch.Clear();
                }
                if (copy) { batch.Add(row); continue; }
                await control.ReadyAsync(token).ConfigureAwait(false);
                try
                {
                    if (row.Action is SyncAction.DeleteRight or SyncAction.DeleteLeft)
                    {
                        if (Failed > 0) throw new IOException("Skipped deletion because another action failed. Run a fresh comparison.");
                        CheckDeletionSource(row);
                        token.ThrowIfCancellationRequested();
                    }
                    if (Validate(row, allowReview: true) is { } changed)
                    {
                        await ReviewConflictAsync(changed).ConfigureAwait(false);
                        continue;
                    }
                    if (row.Action is SyncAction.DeleteRight or SyncAction.DeleteLeft)
                    {
                        var right = row.Action == SyncAction.DeleteRight;
                        await _versions.RetireAsync(right ? Pair.Right : Pair.Left, row.Path,
                            right ? row.Right : row.Left, approval.AllowPermanent, right ? row.RightChange : row.LeftChange,
                            () =>
                            {
                                VerifyReviewedFiles(row);
                                Validate(row);
                                token.ThrowIfCancellationRequested();
                            }).ConfigureAwait(false);
                        _forget.Bind(1, row.Path.ToUpperInvariant()).Run();
                    }
                    else if (row.Action == SyncAction.KeepBoth)
                    {
                        await KeepBothAsync(row).ConfigureAwait(false);
                        Report(row.Path);
                        continue;
                    }
                    else await MakeEntryAsync(row).ConfigureAwait(false);
                    Complete(row);
                }
                catch (Exception e) when (SyncTransferHold.Disconnected(e))
                {
                    var right = row.Action is SyncAction.DeleteRight or SyncAction.CopyRight;
                    var from = right ? Pair.Left : Pair.Right;
                    var to = right ? Pair.Right : Pair.Left;
                    throw new SyncTransferHold(to, [new()
                    {
                        Source = SyncPaths.Resolve(from, row.Path), Destination = SyncPaths.Resolve(to, row.Path),
                    }], e);
                }
                catch (Exception e) when (Recoverable(e)) { Failure(row, e.Message); }
                Report(row.Path);
            }
            if (batch.Count > 0) await CopyBatchAsync(batch).ConfigureAwait(false);
            await control.ReadyAsync(token).ConfigureAwait(false);
            CheckRoots();
            // Skips, failures and blocked subtrees retain the exact old state.
            // Matched entries only become a baseline when the run reaches here.
            if (plan._versionsFile is null)
            using (var finish = db.Begin())
            {
                db.Execute($"""
                    INSERT OR REPLACE INTO history(k,{Both})
                    SELECT i.k,{Current} FROM items i LEFT JOIN changes c ON c.id=i.id
                    LEFT JOIN history h ON h.k=i.k
                    WHERE i.protected=0 AND i.lk<>0 AND i.rk<>0 AND (c.id IS NULL OR c.action={(int)SyncAction.SameSize})
                      AND (h.k IS NULL OR i.lk<>h.lk OR i.ls<>h.ls OR i.lt<>h.lt OR i.lc<>h.lc
                         OR i.rk<>h.rk OR i.rs<>h.rs OR i.rt<>h.rt OR i.rc<>h.rc
                         OR i.lx IS NOT h.lx OR i.rx IS NOT h.rx);
                    """);
                if (db.Scalar("SELECT EXISTS(SELECT 1 FROM protections)") == 0)
                    db.Execute("DELETE FROM history WHERE NOT EXISTS (SELECT 1 FROM items WHERE items.k=history.k)");
                token.ThrowIfCancellationRequested();
                finish.Commit();
            }
            var result = new SyncReport(Completed, Failed, Skipped, _versions.Versioned, _versions.Recycled, Bytes, Problems);
            progress?.Report(Progress(result.Summary));
            return result;
        }

        private static bool Recoverable(Exception e) => e is not LocalDatabaseException
            && e is IOException or UnauthorizedAccessException or InvalidDataException or IpcException or TransferOperationException;

        private SyncProgress Progress(string text) => new(Completed + Failed + _conflictsSkipped, plan.Summary.Actions, text, _transferred)
        {
            CopiedBytes = Math.Max(_copied, (ulong)Bytes),
            PlannedBytes = (ulong)plan.Summary.BytesLeft + (ulong)plan.Summary.BytesRight,
        };

        private void Report(string text)
        {
            if (_timer.ElapsedMilliseconds < 90) return;
            _timer.Restart();
            progress?.Report(Progress(text));
        }

        private void Failure(SyncRow row, string message)
        {
            Failed++;
            _results.Add(row, SyncItemOutcome.Failed, _versions.Previous(row.Path), message);
            if (Problems.Count >= OperationJournal.MaxFailuresPerEntry) return;
            var fromRight = row.Action is SyncAction.CopyLeft or SyncAction.DeleteRight;
            var deleting = row.Action is SyncAction.DeleteLeft or SyncAction.DeleteRight;
            Problems.Add(new()
            {
                Source = Path.Combine(fromRight ? Pair.Right : Pair.Left, row.Path),
                Destination = deleting ? "" : Path.Combine(fromRight ? Pair.Left : Pair.Right, row.Path),
                Error = message,
            });
        }

        // Only a simultaneous change to two ordinary files at preflight can
        // trigger a new decision. Once publication has begun, a mismatch always
        // stops that action. A prompt can never authorize permanent removal.
        private SyncRow? Validate(SyncRow row, bool allowReview = false)
        {
            if (row.ParentDecision != 0 && row.Action is SyncAction.DeleteLeft or SyncAction.DeleteRight)
            {
                // Only the reviewed file/link blocking this subtree can justify
                // the missing children. Never traverse that file or link.
                using var find = _db.Prepare($"SELECT {Columns}{Joined}WHERE c.id=?");
                if (!find.Bind(1, row.ParentDecision).Read()) throw new IOException("The folder decision is missing.");
                Validate(ReadRow(find));
                var deleteRight = row.Action == SyncAction.DeleteRight;
                var root = deleteRight ? Pair.Right : Pair.Left;
                var full = SyncPaths.Resolve(root, row.Path);
                var change = deleteRight ? row.RightChange : row.LeftChange;
                if (SyncPaths.Current(root, full, Pair.IncludeHidden) != (deleteRight ? row.Right : row.Left)
                    || change != 0 && FileRevision.ChangeTime(full) != change)
                    throw new IOException($"Changed since the preview. Left {row.Path} in place.");
                return null;
            }
            var leftPath = SyncPaths.Resolve(Pair.Left, row.Path);
            var rightPath = SyncPaths.Resolve(Pair.Right, row.Path);
            var left = SyncPaths.Current(Pair.Left, leftPath, Pair.IncludeHidden);
            var right = SyncPaths.Current(Pair.Right, rightPath, Pair.IncludeHidden);
            var leftChange = ObserveChange(leftPath, left, row.LeftChange, plan._leftIdentity);
            var rightChange = ObserveChange(rightPath, right, row.RightChange, plan._rightIdentity);
            var leftSame = left == row.Left && (row.LeftChange == 0 || row.LeftChange == leftChange);
            var rightSame = right == row.Right && (row.RightChange == 0 || row.RightChange == rightChange);
            if (leftSame && rightSame) return null;
            // With content comparison a new review must compute new digests.
            if (!Pair.CompareContents && allowReview && control.ReviewConflict is not null && Pair.Mode == SyncMode.TwoWay && !Pair.Permanent
                && row.ParentDecision == 0 && !row.Left.Directory && !row.Right.Directory && !row.Left.Link && !row.Right.Link
                && left.Kind == SyncEntryKind.File && right.Kind == SyncEntryKind.File && !leftSame && !rightSame)
                return row with { Action = SyncAction.Conflict, Left = left, Right = right,
                    LeftChange = leftChange, RightChange = rightChange };
            throw new IOException($"Changed since the preview. Compare again before touching {row.Path}.");
        }

        private static long ObserveChange(string path, SyncStamp current, long expected, string rootIdentity)
        {
            if (current.Kind != SyncEntryKind.File || rootIdentity.Length == 0) return 0;
            var changed = FileRevision.ChangeTime(path);
            if (expected != 0 && changed == 0)
                throw new IOException($"Cannot confirm the reviewed version. Left in place. {path}");
            return changed;
        }

        private async Task ReviewConflictAsync(SyncRow row)
        {
            await control.ReadyAsync(token).ConfigureAwait(false);
            var decision = _remaining ?? await control.ReviewConflict!(row, token).ConfigureAwait(false);
            await control.ReadyAsync(token).ConfigureAwait(false);
            if (decision.Action is not (SyncAction.CopyRight or SyncAction.CopyLeft or SyncAction.KeepBoth or SyncAction.Skip))
                throw new InvalidOperationException("Invalid sync conflict decision.");
            if (decision.ApplyToRemaining) _remaining = decision;
            var chosen = row with { Action = decision.Action };
            if (decision.Action == SyncAction.Skip)
            {
                _conflictsSkipped++;
                _results.Add(chosen, SyncItemOutcome.Skipped, detail: "Skipped while resolving a new conflict.");
                Report(row.Path);
                return;
            }
            try
            {
                CheckRoots();
                Validate(chosen);
                if (decision.Action == SyncAction.KeepBoth)
                {
                    await KeepBothAsync(chosen).ConfigureAwait(false);
                    Report(chosen.Path);
                }
                else await CopyBatchAsync([chosen], allowReview: false).ConfigureAwait(false);
            }
            catch (Exception e) when (Recoverable(e)) { Failure(chosen, e.Message); }
        }

        private void BeginReplacement(string relative) =>
            _replacing.Bind(1, relative.ToUpperInvariant()).Run();

        private void Record(string relative, SyncStamp left, SyncStamp right, string? sha256 = null)
        {
            if (!left.Present || !right.Present || left.Kind != right.Kind || left.Size != right.Size || left.Target != right.Target)
                throw new IOException($"The two entries did not agree after copying {relative}.");
            if (Pair.CompareContents && left.Kind == SyncEntryKind.File)
            {
                if (sha256 is null) throw new IOException($"No verified contents for {relative}.");
                left = left with { Sha256 = sha256 };
                right = right with { Sha256 = sha256 };
            }
            _record.Bind(1, relative.ToUpperInvariant());
            BindStamp(_record, 2, left);
            BindStamp(_record, 7, right);
            _record.Run();
        }

        private void RecordCurrent(string relative, string? sha256 = null)
        {
            Record(relative, SyncPaths.Current(Pair.Left, SyncPaths.Resolve(Pair.Left, relative)),
                SyncPaths.Current(Pair.Right, SyncPaths.Resolve(Pair.Right, relative)), sha256);
        }

        private async Task MakeEntryAsync(SyncRow row)
        {
            var right = row.Action == SyncAction.CopyRight;
            var source = right ? row.Left : row.Right;
            var previous = right ? row.Right : row.Left;
            var root = right ? Pair.Right : Pair.Left;
            var destination = SyncPaths.Resolve(root, row.Path);
            if (previous.Present)
            {
                await _versions.RetireAsync(root, row.Path, previous, approval.AllowPermanent,
                    right ? row.RightChange : row.LeftChange, () =>
                    {
                        VerifyReviewedFiles(row);
                        Validate(row);
                        token.ThrowIfCancellationRequested();
                        BeginReplacement(row.Path);
                    }).ConfigureAwait(false);
            }
            if (!SyncPaths.CheckParents(root, destination, includeHidden: Pair.IncludeHidden)) throw new IOException("A parent folder was excluded or is missing.");
            if (source.Directory) Directory.CreateDirectory(destination);
            else if (source.Link && Pair.KeepLinks && source.Target is { Length: > 0 } target)
            {
                if (source.Kind == SyncEntryKind.DirectoryLink) Directory.CreateSymbolicLink(destination, target);
                else File.CreateSymbolicLink(destination, target);
            }
            else throw new InvalidDataException("Unsupported sync entry.");
            RecordCurrent(row.Path);
        }
    }
}
