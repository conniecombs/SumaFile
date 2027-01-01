using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

internal sealed class SyncReviewChangedException()
    : InvalidOperationException("The review changed. Compare the folders again before deciding or running.");

public sealed partial class SyncPlan
{
    private static readonly string ProposalFilter = $"action IN ({(int)SyncAction.CopyLeft},{(int)SyncAction.CopyRight}," +
        $"{(int)SyncAction.DeleteLeft},{(int)SyncAction.DeleteRight},{(int)SyncAction.Conflict},{(int)SyncAction.KeepBoth})";
    private const string Columns = "i.id,i.path," + Current + ",c.original,c.action,c.note,c.owner,c.held,c.chosen,i.lchange,i.rchange";
    private const string Joined = " FROM changes c JOIN items i ON i.id=c.id ";
    private static SyncRow ReadRow(LocalDatabase.Statement rows) =>
        new(rows.Long(0), rows.Text(1), ReadStamp(rows, 2), ReadStamp(rows, 7),
            (SyncAction)rows.Int(12), (SyncAction)rows.Int(13), rows.String(14))
        {
            LeftHash = rows.Int(2) == (int)SyncEntryKind.File ? rows.String(6) : null,
            RightHash = rows.Int(7) == (int)SyncEntryKind.File ? rows.String(11) : null,
            LeftChange = rows.Long(18), RightChange = rows.Long(19), ParentDecision = rows.Long(15), Held = rows.Long(16) != 0 ||
            (rows.Int(13) == (int)SyncAction.Skip && rows.Int(17) != (int)SyncAction.Skip &&
             rows.Int(12) is (int)SyncAction.DeleteLeft or (int)SyncAction.DeleteRight) };

    private SyncSummary Summarize(LocalDatabase db)
    {
        long left = 0, right = 0, leftBytes = 0, rightBytes = 0, deleteLeft = 0, deleteRight = 0;
        long conflicts = 0, protectedCount = 0, replaced = 0, skipped = 0, same = 0, actions = 0, changes = 0;
        using var totals = db.Prepare("""
            SELECT c.action,count(*),sum(i.ls),sum(i.rs),sum(i.lk<>0),sum(i.rk<>0)
            """ + Joined + "GROUP BY c.action");
        while (totals.Read())
        {
            var count = totals.Long(1);
            changes += count;
            switch ((SyncAction)totals.Int(0))
            {
                case SyncAction.CopyRight:
                    right += count; rightBytes += totals.Long(2); replaced += totals.Long(5); break;
                case SyncAction.CopyLeft:
                    left += count; leftBytes += totals.Long(3); replaced += totals.Long(4); break;
                case SyncAction.KeepBoth:
                    left += count; right += count; rightBytes += totals.Long(2); leftBytes += totals.Long(3); break;
                case SyncAction.DeleteLeft: deleteLeft += count; break;
                case SyncAction.DeleteRight: deleteRight += count; break;
                case SyncAction.Conflict: conflicts += count; continue;
                case SyncAction.SameSize: same += count; continue;
                case SyncAction.Blocked: protectedCount += count; continue;
                case SyncAction.Skip: skipped += count; continue;
                default: continue;
            }
            actions += count;
        }
        return new()
        {
            HashedFiles = _hashedFiles, HashedBytes = _hashedBytes,
            LeftCount = _leftCount, RightCount = _rightCount, ToRight = right, ToLeft = left,
            BytesRight = rightBytes, BytesLeft = leftBytes, Replacements = replaced, DeleteLeft = deleteLeft,
            DeleteRight = deleteRight, Conflicts = conflicts, SameSize = same, Blocked = protectedCount,
            Skipped = skipped, Actions = actions, Changes = changes, Unchanged = _unchanged, Interrupted = _interrupted,
            EmptyWarning = _empty,
            DeletionWarning = deleteLeft * 100 > _leftCount * Pair.DeleteWarningPercent
                || deleteRight * 100 > _rightCount * Pair.DeleteWarningPercent,
        };
    }

    public long Count(SyncGroup group) => group switch
    {
        SyncGroup.Proposed => Summary.Actions + Summary.Conflicts,
        SyncGroup.Changes => Summary.Changes,
        SyncGroup.ToRight => Summary.ToRight,
        SyncGroup.ToLeft => Summary.ToLeft,
        SyncGroup.DeleteRight => Summary.DeleteRight,
        SyncGroup.DeleteLeft => Summary.DeleteLeft,
        SyncGroup.Conflicts => Summary.Conflicts,
        SyncGroup.OtherTime => _timeDifferences,
        SyncGroup.Protected => Summary.Blocked,
        SyncGroup.Skipped => Summary.Skipped,
        _ => 0,
    };

    public Task<IReadOnlyList<SyncRow>> PageAsync(SyncGroup group = SyncGroup.Changes,
        string filter = "", long offset = 0, int limit = 100, CancellationToken token = default) =>
        Task.Run<IReadOnlyList<SyncRow>>(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var db = new LocalDatabase(_file, token, readOnly: true);
            var condition = group switch
            {
                SyncGroup.Proposed => "c." + ProposalFilter,
                SyncGroup.ToRight => $"c.action IN ({(int)SyncAction.CopyRight},{(int)SyncAction.KeepBoth})",
                SyncGroup.ToLeft => $"c.action IN ({(int)SyncAction.CopyLeft},{(int)SyncAction.KeepBoth})",
                SyncGroup.DeleteRight => $"c.action={(int)SyncAction.DeleteRight}",
                SyncGroup.DeleteLeft => $"c.action={(int)SyncAction.DeleteLeft}",
                SyncGroup.Conflicts => $"c.action={(int)SyncAction.Conflict}",
                SyncGroup.OtherTime => $"c.original={(int)SyncAction.SameSize}",
                SyncGroup.Protected => $"c.action={(int)SyncAction.Blocked}",
                SyncGroup.Skipped => $"c.action={(int)SyncAction.Skip}",
                _ => "1",
            };
            var rows = new List<SyncRow>();
            var text = filter.Trim().ToUpperInvariant();
            var take = Math.Clamp(limit, 1, 501);
            var skip = Math.Max(0, offset);
            var total = Count(group);
            if (text.Length == 0)
            {
                if (total >= 0 && skip >= total) return rows;
                var reverse = total > 0 && skip > total / 2;
                if (reverse)
                {
                    take = (int)Math.Min(take, total - skip);
                    skip = total - skip - take;
                }
                var direction = reverse ? "DESC" : "ASC";
                // Seek the nearer end. Resolve full names and metadata only after
                // selecting a page of row IDs, even at offsets in the millions.
                var source = group switch
                {
                    SyncGroup.Proposed when _timeDifferences > 0 => "INDEXED BY by_proposal",
                    SyncGroup.OtherTime => "INDEXED BY by_original",
                    SyncGroup.DeleteRight or SyncGroup.DeleteLeft or SyncGroup.Conflicts or SyncGroup.Protected or SyncGroup.Skipped
                        => "INDEXED BY by_action",
                    _ => "NOT INDEXED",
                };
                using var page = db.Prepare($"""
                    SELECT {Columns}{Joined}
                    WHERE c.id IN (SELECT c.id FROM changes c {source} WHERE {condition} ORDER BY c.id {direction} LIMIT ? OFFSET ?)
                    ORDER BY c.id
                    """);
                page.Bind(1, take).Bind(2, skip);
                while (page.Read()) rows.Add(ReadRow(page));
            }
            else
            {
                using var query = db.Prepare($"SELECT {Columns}{Joined}WHERE {condition} AND instr(i.k,?)>0 ORDER BY c.id LIMIT ? OFFSET ?");
                query.Bind(1, text).Bind(2, take).Bind(3, skip);
                while (query.Read()) rows.Add(ReadRow(query));
            }
            return rows;
        }, token);

    /// <summary>Decisions are constrained by the original action, including when a UI row is stale.</summary>
    public Task DecideAsync(long rowId, SyncAction decision, bool forRemaining = false, CancellationToken token = default) =>
        DecideAsync(rowId, decision, forRemaining, token, null, null);

    // A page is a snapshot. Even if the clicked row has not changed, a newer decision
    // elsewhere can change the set meant by "all remaining". Check inside the write lock.
    internal Task DecideReviewedAsync(SyncRow displayed, SyncSummary summary, SyncAction decision,
        bool forRemaining = false, CancellationToken token = default) =>
        DecideAsync(displayed.Id, decision, forRemaining, token, displayed, summary);

    private Task DecideAsync(long rowId, SyncAction decision, bool forRemaining, CancellationToken token,
        SyncRow? displayed, SyncSummary? summaryAtRead) =>
        Task.Run(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Interlocked.CompareExchange(ref _running, 2, 0) != 0) throw new InvalidOperationException("The plan is busy.");
            try
            {
                using var db = new LocalDatabase(_file, token);
                using var tx = db.Begin();
                SyncRow row;
                using (var select = db.Prepare($"SELECT {Columns}{Joined}WHERE c.id=?"))
                {
                    if (!select.Bind(1, rowId).Read()) throw new InvalidOperationException("Select a review row.");
                    row = ReadRow(select);
                }
                if (displayed is not null)
                {
                    if (!ReferenceEquals(summaryAtRead, Summary) || displayed != row)
                        throw new SyncReviewChangedException();
                    // This check is for the selected row. The run still validates every affected
                    // item, including the other rows of a bulk decision, before touching it.
                    CheckReviewSide(Pair.Left, row.Path, row.Left, row.LeftChange);
                    CheckReviewSide(Pair.Right, row.Path, row.Right, row.RightChange);
                }
                var original = row.Original;
                var conflict = original == SyncAction.Conflict || (original == SyncAction.SameSize && Pair.Mode == SyncMode.TwoWay);
                var allowed = decision == original || decision == SyncAction.Skip ||
                    (conflict && decision is SyncAction.CopyLeft or SyncAction.CopyRight or SyncAction.Conflict)
                    || (conflict && decision == SyncAction.KeepBoth && row.Left.Kind == SyncEntryKind.File && row.Right.Kind == SyncEntryKind.File)
                    || (original == SyncAction.SameSize && (decision == SyncAction.CopyRight && Pair.Mode == SyncMode.MirrorToRight
                        || decision == SyncAction.CopyLeft && Pair.Mode == SyncMode.MirrorToLeft));
                if (!row.CanReview || !allowed) throw new InvalidOperationException("This action cannot be applied to that row.");
                if (!forRemaining)
                {
                    using var update = db.Prepare("UPDATE changes SET action=?,chosen=? WHERE id=?");
                    update.Bind(1, (int)decision).Bind(2, (int)decision).Bind(3, rowId).Run();
                    if (row.Left.Directory || row.Right.Directory)
                        ApplyFolderDecision(db, row, decision);
                    ProtectSkippedParents(db, row.Path);
                }
                else
                {
                    if (row.Action is not (SyncAction.SameSize or SyncAction.Conflict))
                        throw new InvalidOperationException("Choose an unresolved conflict or a time difference.");
                    var where = row.Action == SyncAction.Conflict ? $"action={(int)SyncAction.Conflict}"
                        : $"action={(int)SyncAction.SameSize}";
                    where += " AND held=0 AND owner IS NULL";
                    // Returning time-only differences to the match group can never
                    // acknowledge an actual conflict with a different size or type.
                    if (decision == SyncAction.SameSize) where += $" AND original={(int)SyncAction.SameSize}";
                    if (decision == SyncAction.KeepBoth)
                        where += " AND id IN (SELECT id FROM items WHERE lk=1 AND rk=1)";
                    var folders = decision == SyncAction.KeepBoth ? [] : ChangedFolders(db, where);
                    using var update = db.Prepare($"UPDATE changes SET action=?,chosen=? WHERE {where}");
                    update.Bind(1, (int)decision).Bind(2, (int)decision).Run();
                    foreach (var folder in folders) ApplyFolderDecision(db, folder, decision);
                }
                var summary = Summarize(db);
                tx.Commit();
                Summary = summary;
            }
            finally { Interlocked.Exchange(ref _running, 0); }
        }, token);

    private void CheckReviewSide(string root, string relative, SyncStamp stamp, long change)
    {
        var path = SyncPaths.Resolve(root, relative);
        if (SyncPaths.Current(root, path, Pair.IncludeHidden) != stamp
            || (change != 0 && FileRevision.ChangeTime(path) != change))
            throw new SyncReviewChangedException();
    }
}
