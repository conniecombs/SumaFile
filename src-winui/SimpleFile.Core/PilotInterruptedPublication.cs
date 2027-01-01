using System.Security.Cryptography;

namespace SimpleFile.Core;

// An interrupted copy with staging evidence can be carried through trial
// only while the recorded object is at the destination. Even an exact byte
// match grants no right to mark the transfer successful, undo or clean up.
internal sealed record PilotInterruptedPublication(string Source, string Accepted, string Destination,
    string Stage, string Identity)
{
    internal string Seal(string profile, Guid id, ref long remaining, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(Destination)!;
        using var parents = LocalCopyScope.Hold(profile, Path.GetDirectoryName(Source)!, folder);
        LocalCopyPilot.CheckHistoryParents(profile, id, ct, snapshot: true);
        RequireRetiredStage(folder);
        using var original = FileRevision.OpenOrdinaryFile(Source);
        using var output = FileRevision.OpenOrdinaryFile(Destination);
        var current = FileRevision.RequireHeldName(output.SafeFileHandle, Destination);
        FileRevision.RequireHeldName(original.SafeFileHandle, Source, Accepted);
        if (!FileRevision.IsPlainInventoryFile(original.SafeFileHandle) ||
            !FileRevision.IsPlainInventoryFile(output.SafeFileHandle) ||
            Path.GetFileName(SyncPaths.ResolvedPath(original.SafeFileHandle)) != Path.GetFileName(Source) ||
            Path.GetFileName(SyncPaths.ResolvedPath(output.SafeFileHandle)) != Path.GetFileName(Destination) ||
            FileRevision.ReadIdentity(output) != Identity + "." || !LocalCopyPilot.VerifiedPublication(Accepted, current))
            throw new InvalidDataException("The interrupted publication no longer matches its stage.");
        if ((remaining -= original.Length) < output.Length)
            throw new InvalidDataException("Interrupted publication exceeds the snapshot limit.");
        remaining -= output.Length;
        ct.ThrowIfCancellationRequested();
        var digest = SHA256.HashData(output);
        ct.ThrowIfCancellationRequested();
        if (!digest.AsSpan().SequenceEqual(SHA256.HashData(original)))
            throw new InvalidDataException("The interrupted publication differs from its source.");
        return $"interrupted.{id:N}.{Accepted}.{current}.{Convert.ToHexString(digest)}";
    }

    private void RequireRetiredStage(string folder)
    {
        // Only an untruncated staging name immediately beside the destination.
        // Validate the entire recorded string before inspecting either name.
        var prefix = Path.Combine(folder, "." + Path.GetFileName(Destination) + ".");
        const string suffix = ".sumafile-partial";
        if (Stage.Length != prefix.Length + 16 + suffix.Length ||
            !Stage.StartsWith(prefix, StringComparison.Ordinal) || !Stage.EndsWith(suffix, StringComparison.Ordinal) ||
            !Stage.Substring(prefix.Length, 16).All(char.IsAsciiHexDigitLower) ||
            !LocalCopyScope.Vacant(Stage) || !LocalCopyScope.Vacant(Stage + ".state"))
            throw new InvalidDataException("Unrecognized or occupied staging name.");

        // journal::folder_record_path names the shared journal with a hash
        // of the pass, which the ticket does not contain. Its absence cannot
        // be inferred from the per-file record. Leave classification and
        // cleanup to the transfer engine, including for torn or hidden files.
        if (Directory.EnumerateFileSystemEntries(folder, ".sumafile-transfer.*.sumafile-partial.state",
                new EnumerationOptions
                {
                    AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive,
                }).Any())
            throw new InvalidDataException("The destination folder still has a shared transfer journal.");
    }
}
