using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    private static List<SyncRow> ChangedFolders(LocalDatabase db, string where)
    {
        var folders = new List<SyncRow>();
        using var select = db.Prepare($"SELECT {Columns}{Joined}WHERE ({where}) AND (i.lk=2 OR i.rk=2)");
        while (select.Read()) folders.Add(ReadRow(select));
        return folders;
    }

    // A name which is a file on one side and a folder on the other has one
    // decision. Until resolved it must never schedule an independent child copy
    // into the file, or delete a changed descendant on the folder side.
    private void PrepareSubtrees(LocalDatabase db)
    {
        using var blocked = db.Prepare("SELECT 1 FROM protections WHERE k>=? AND k<? LIMIT 1");
        using var changed = db.Prepare($"""
            SELECT 1 FROM items i JOIN changes c ON c.id=i.id WHERE i.k>=? AND i.k<?
              AND c.action NOT IN ({(int)SyncAction.DeleteLeft},{(int)SyncAction.DeleteRight}) LIMIT 1
            """);
        using var fix = db.Prepare("UPDATE changes SET action=?,original=?,note=? WHERE id=?");
        using var protect = db.Prepare("UPDATE changes SET action=?,note=? WHERE id=?");
        if (db.Scalar("SELECT EXISTS(SELECT 1 FROM protections)") != 0)
        {
            // A hidden file or a transfer's own working file must keep its ancestors alive.
            foreach (var row in ChangedFolders(db, $"action IN ({(int)SyncAction.DeleteLeft},{(int)SyncAction.DeleteRight})"))
            {
                var key = row.Path.ToUpperInvariant();
                if (blocked.Bind(1, key + "\\").Bind(2, key + "]").Read())
                    protect.Bind(1, (int)SyncAction.Blocked).Bind(2, "Contains excluded or unreadable items.").Bind(3, row.Id).Run();
                blocked.Reset();
            }
        }

        foreach (var row in ChangedFolders(db, "i.lk<>0 AND i.rk<>0 AND i.lk<>i.rk AND i.protected=0"))
        {
            var key = row.Path.ToUpperInvariant();
            var action = row.Action;
            if (blocked.Bind(1, key + "\\").Bind(2, key + "]").Read())
                action = SyncAction.Blocked;
            else if (Pair.Mode == SyncMode.TwoWay &&
                (row.Left.Directory && action == SyncAction.CopyLeft || row.Right.Directory && action == SyncAction.CopyRight)
                && changed.Bind(1, key + "\\").Bind(2, key + "]").Read())
                action = SyncAction.Conflict;
            blocked.Reset();
            changed.Reset();
            var note = action == SyncAction.Blocked ? "Cannot change type. This folder contains excluded or unreadable items." : null;
            fix.Bind(1, (int)action).Bind(2, (int)action).Bind(3, note).Bind(4, row.Id).Run();
            ApplyFolderDecision(db, row, action);
        }
    }

    private static void ApplyFolderDecision(LocalDatabase db, SyncRow row, SyncAction decision)
    {
        var key = row.Path.ToUpperInvariant();
        if (row.Left.Present && row.Right.Present && row.Left.Kind != row.Right.Kind)
        {
            var child = decision switch
            {
                SyncAction.CopyRight => row.Left.Directory ? SyncAction.CopyRight : SyncAction.DeleteRight,
                SyncAction.CopyLeft => row.Right.Directory ? SyncAction.CopyLeft : SyncAction.DeleteLeft,
                _ => SyncAction.Skip,
            };
            using var update = db.Prepare($"""
                UPDATE changes SET action=?,owner=?,note=? WHERE action<>{(int)SyncAction.Blocked}
                AND id IN (SELECT id FROM items WHERE k>=? AND k<?)
                """);
            update.Bind(1, (int)child).Bind(2, row.Id).Bind(3, $"Follows the decision for {row.Path}.")
                .Bind(4, key + "\\").Bind(5, key + "]").Run();
            return;
        }
        var delta = (decision == SyncAction.Skip ? 1 : 0) - (row.Action == SyncAction.Skip ? 1 : 0);
        if (delta == 0) return;
        // Reference counting preserves any earlier decisions inside a skipped subtree.
        using var hold = db.Prepare($"""
            UPDATE changes SET held=held+?,action=CASE WHEN held+?>0 THEN {(int)SyncAction.Skip}
              ELSE coalesce(chosen,original) END
            WHERE action<>{(int)SyncAction.Blocked} AND id IN (SELECT id FROM items WHERE k>=? AND k<?)
            """);
        hold.Bind(1, delta).Bind(2, delta).Bind(3, key + "\\").Bind(4, key + "]").Run();
    }

    private static void ProtectSkippedParents(LocalDatabase db, string relative)
    {
        using var update = db.Prepare($"""
            UPDATE changes SET action=CASE WHEN EXISTS(
              SELECT 1 FROM items i JOIN changes c ON c.id=i.id WHERE i.k>=? AND i.k<? AND c.action={(int)SyncAction.Skip}
            ) THEN {(int)SyncAction.Skip} ELSE original END
            WHERE id=(SELECT id FROM items WHERE k=?) AND original IN ({(int)SyncAction.DeleteLeft},{(int)SyncAction.DeleteRight})
              AND action<>{(int)SyncAction.Blocked} AND held=0 AND owner IS NULL AND coalesce(chosen,original)<>{(int)SyncAction.Skip}
            """);
        for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            var key = parent.ToUpperInvariant();
            update.Bind(1, key + "\\").Bind(2, key + "]").Bind(3, key).Run();
        }
    }
}
