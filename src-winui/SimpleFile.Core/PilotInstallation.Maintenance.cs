namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    // Maintenance has no caller profile. Check each enrolled marker, including
    // profiles whose engines are currently stopped.
    private void RequireMaintenanceMarkers(PilotSelection state)
    {
        foreach (var member in state.Members)
            VerifyMarker(Path.Combine(Profile(member), MemberFile), Membership(state.Version, member.Identity));
    }

    // Even a byte-identical journal substituted during a probe is a new
    // owner decision. Release our read handle before the atomic replacement.
    private void RequireMaintenanceRecord(PilotSelection state, string stamp)
    {
        using var prior = ConfirmMaintenanceRecord(state);
        FileRevision.RequireHeldName(prior.SafeFileHandle, Path.Combine(_root, Journal), stamp);
    }

    // Reopen the protected journal and deny replacement for the duration of
    // any action that depends on the newly recorded decision.
    private FileStream ConfirmMaintenanceRecord(PilotSelection expected)
    {
        var journal = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Journal));
        try
        {
            if (!FileRevision.IsPlainInventoryFile(journal.SafeFileHandle) ||
                Fingerprint(Read()) != Fingerprint(expected))
                throw new InvalidDataException("The maintenance selection could not be confirmed.");
            return journal;
        }
        catch { journal.Dispose(); throw; }
    }
}
