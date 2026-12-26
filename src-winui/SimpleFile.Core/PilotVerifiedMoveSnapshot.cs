using System.Security.Cryptography;

namespace SimpleFile.Core;

// A verified move spans a profile and a second directory tree. Reopen both
// objects at every fence, including rollback. Never create a missing parent
// or infer a new drive from an old ticket.
internal static class PilotVerifiedMoveSnapshot
{
    internal static string Seal(string profile, Guid id, PilotExchangeSnapshot.State pair,
        PilotMoveLocations locations, ref long remaining, CancellationToken ct)
    {
        using var parents = LocalCopyScope.HoldVerifiedMoveSnapshot(profile, pair.Source, pair.Destination);
        LocalCopyPilot.CheckHistoryParents(profile, id, ct, snapshot: true);
        var retained = Path.Combine(profile, $"move-{id:N}.kept");
        var parked = Path.Combine(Path.GetDirectoryName(pair.Destination)!, $".sumafile-{id:N}.undo");
        var source = pair.Undone ? locations.Resolve(id, new(pair.Source, pair.Original))
            : new PilotMoveLocations.Location(retained, pair.Original);
        var copy = pair.Undone ? new PilotMoveLocations.Location(parked, pair.Published)
            : locations.Resolve(id, new(pair.Destination, pair.Published));
        // A subsequent rename can move the source to a different local
        // output parent. Other exchanges park the original in this profile.
        using var successor = source.Path != pair.Source && Path.GetDirectoryName(source.Path) != profile
            ? LocalCopyScope.Hold(profile, Path.GetDirectoryName(source.Path)!) : null;
        using var original = FileRevision.OpenOrdinaryFile(source.Path);
        using var published = FileRevision.OpenOrdinaryFile(copy.Path);
        RequireRevision(original, source.Path, source.Revision);
        RequireRevision(published, copy.Path, copy.Revision);
        if (!LocalCopyScope.Vacant(pair.Undone ? retained : parked))
            throw new InvalidDataException("A private return path is occupied.");
        CheckVisible(pair.Source, source.Path);
        CheckVisible(pair.Destination, copy.Path);

        void CheckVisible(string path, string current)
        {
            if (path == current) return;
            if (locations.LaterPublication(id, path) is not { } expected)
            {
                if (LocalCopyScope.Vacant(path)) return;
                throw new InvalidDataException("A verified move return path is occupied.");
            }
            if (expected.Folder)
            {
                using var folder = FileRevision.HoldCopyFolder(path, exactLeaf: true);
                if (!FileRevision.SameFolder(path, expected.Revision))
                    throw new InvalidDataException("A subsequent folder creation changed.");
                return;
            }
            using var occupant = FileRevision.OpenOrdinaryFile(path);
            RequireRevision(occupant, path, expected.Revision);
        }

        // The profile's retained-file pass charges the original when moved.
        // After Undo neither file lives in the profile, so charge both here.
        if ((remaining -= published.Length) < original.Length)
            throw new InvalidDataException("Verified move exceeds the managed snapshot limit.");
        if (pair.Undone) remaining -= original.Length;
        ct.ThrowIfCancellationRequested();
        var digest = SHA256.HashData(published);
        ct.ThrowIfCancellationRequested();
        if (!digest.AsSpan().SequenceEqual(SHA256.HashData(original)))
            throw new InvalidDataException("The verified move contents differ.");
        return $"move.{id:N}.{source.Revision}.{copy.Revision}.{Convert.ToHexString(digest)}";
    }

    private static void RequireRevision(FileStream file, string path, string expected)
    {
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) ||
            FileRevision.ViewerVersion(file) != expected ||
            Path.GetFileName(SyncPaths.ResolvedPath(file.SafeFileHandle)) != Path.GetFileName(path))
            throw new InvalidDataException("A verified move object changed.");
    }
}
