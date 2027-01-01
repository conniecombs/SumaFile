using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Version 10 stages a new object and retains the selected source. It is
// explicitly requested even on the same drive, never a fallback for v7.
internal static partial class LocalCopyPilot
{
    private const string MoveDriveVariable = "SUMAFILE_PILOT_MOVE_DRIVE";
    private const string MaintenanceDrivesVariable = "SUMAFILE_PILOT_MAINTENANCE_DRIVES";

    // Advertising the action must not enumerate or probe a second drive.
    // The desktop requires explicit opt-in even for the same-drive trial.
    internal static string? EnabledVerifiedDrive(string profile)
    {
        var drive = Environment.GetEnvironmentVariable(MoveDriveVariable);
        if (drive is not { Length: 1 } || !char.IsAsciiLetterUpper(drive[0])) return null;
        return PilotInstallation.SupportsVerifiedMove(profile) ? drive : null;
    }

    internal static Guid ReserveVerifiedMove(string profile, string source, string destination, string sourceRevision,
        TransferParents? reviewedParents = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        return Reserve(profile, source, destination, shared: true, move: new(sourceRevision, ActionKind.VerifiedMove, reviewedParents));
    }

    internal static bool IsVerifiedMove(string profile, Guid id, CancellationToken ct) =>
        ReadIntent(profile, id, ct).VerifiedMove;

    // Never probe a saved destination until the user has enabled this exact
    // drive. Reading the proposal or replaying a receipt needs no such probe.
    internal static string RequireVerifiedMoveScope(string profile, string source, string destination)
    {
        if (!BackgroundTransfers.IsProfile(profile))
            return CheckMoveVolume(profile, LocalCopyScope.VerifiedMoveOutput(profile, source, destination,
                Environment.GetEnvironmentVariable(MoveDriveVariable)));
        BackgroundTransfers.RequireProfile(profile);
        BackgroundTransfers.CheckPair(Path.GetDirectoryName(profile)!, source, destination);
        BackgroundTransfers.RequireVolume(source, selectedData: true);
        BackgroundTransfers.RequireVolume(destination, selectedData: true);
        return Path.GetDirectoryName(destination)!;
    }

    // Called only while launches are fenced. The maintenance list never
    // enables a live move, Undo or Redo.
    internal static string RequireVerifiedMoveSnapshotScope(string profile, string source, string destination) =>
        CheckMoveVolume(profile, LocalCopyScope.VerifiedMoveSnapshotOutput(profile, source, destination,
            Environment.GetEnvironmentVariable(MoveDriveVariable),
            Environment.GetEnvironmentVariable(MaintenanceDrivesVariable)));

    private static string CheckMoveVolume(string profile, string output)
    {
        RequireProfile(profile);
        var volume = new System.IO.DriveInfo(Path.GetPathRoot(output)!);
        if (volume.DriveType != DriveType.Fixed || volume.DriveFormat != "NTFS")
            throw new InvalidDataException("Verified moves require a fixed NTFS output drive.");
        return output;
    }

    private static void RequireVerifiedPair(FileStream input, string source, string destination)
    {
        if (!FileRevision.IsPlainInventoryFile(input.SafeFileHandle) ||
            Path.GetFileName(SyncPaths.ResolvedPath(input.SafeFileHandle)) != Path.GetFileName(source))
            throw new IOException("Select the original file without links or aliases.");
        if (!LocalCopyScope.Vacant(destination)) throw new IOException("The verified move destination is occupied.");
    }

    internal static bool VerifiedPublication(string source, string? destination)
    {
        if (destination is null || !BoundRevision(source) || !BoundRevision(destination)) return false;
        var input = source.Split('.');
        var output = destination.Split('.');
        // File numbers can repeat across volumes. A verified copy must have
        // a distinct identity but the same length, creation and last write.
        return (input[0] != output[0] || input[1] != output[1]) &&
            input.AsSpan(2, 3).SequenceEqual(output.AsSpan(2, 3));
    }

    internal static bool CanChangeVerifiedMove(string profile, Guid id, LocalCopyReceipt receipt,
        LocalCopyHistory history, CancellationToken ct)
    {
        if (receipt.Reason != "verifiedMove" || history.Revision is null ||
            PublishedOriginal(profile, id, history, ct) is not { } original) return false;
        using var parents = LocalCopyScope.HoldVerifiedMove(profile, receipt.Source, receipt.Destination);
        CheckHistoryParents(profile, id, ct);
        var retained = LocalCopyScope.RetainedPath(profile, id, receipt.Source, LocalCopyScope.Retained.Moved);
        var parked = Path.Combine(Path.GetDirectoryName(receipt.Destination)!, $".sumafile-{id:N}.undo");
        var redo = history.State == "undone";
        // Both renames must stay on their own volume. A new occupant at
        // either destination disables the entire command.
        using var selected = FileRevision.OpenOrdinaryFile(redo ? receipt.Source : retained);
        using var copy = FileRevision.OpenOrdinaryFile(redo ? parked : receipt.Destination);
        return FileRevision.ViewerVersion(selected) == original && FileRevision.ViewerVersion(copy) == history.Revision &&
            FileRevision.IsPlainInventoryFile(selected.SafeFileHandle) && FileRevision.IsPlainInventoryFile(copy.SafeFileHandle) &&
            LocalCopyScope.Vacant(redo ? retained : receipt.Source) && LocalCopyScope.Vacant(redo ? receipt.Destination : parked);
    }
}
