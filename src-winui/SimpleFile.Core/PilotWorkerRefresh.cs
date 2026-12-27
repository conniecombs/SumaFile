using System.Security.Cryptography;

namespace SimpleFile.Core;

// A single direct transition between two prebuilt, pinned test workers.
// Neither the ticket nor the protected selection can name an executable.
internal sealed record PilotWorkerManifest(string Target, int Version, int Bootstrap, string InstallId,
    string Runtime, string Sha256, long Expires, bool Held);
internal sealed record PilotWorkerTicket(byte[] Manifest, byte[] Signature);
internal sealed class PilotWorkerSelectionException(Exception inner)
    : Exception("Cannot verify the worker selection. Repair the pilot before retrying.", inner);

internal sealed partial class PilotInstallation
{
    internal const string WorkerTarget = "sumafile/pilot-worker/windows-x64/zstd-dict-v1";

    private static void CheckWorkerOwner(PilotSelection state, PilotGeneration build)
    {
        if (!build.HasDelta || state.Runtime != build.Digest || !state.AllowsLaunch)
            throw new InvalidDataException("The worker owner is not available.");
    }

    private static void VerifyWorker(PilotSelection state, PilotGeneration build, PilotWorkerTicket ticket)
    {
        if (Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SOAK") != "1" ||
            ticket is not { Manifest.Length: > 0 and <= 4096, Signature.Length: 64 } ||
            build.NextWorkerDigest is not { Length: 64 } digest)
            throw new InvalidDataException("Missing worker or attestation. Review the installation.");
        var m = PilotInventory.Verify<PilotWorkerManifest>(ticket.Manifest, ticket.Signature, state.Publisher);
        if (m.Target != WorkerTarget || m.Version != 2 || m.Bootstrap != 1 || m.Held ||
            m.InstallId != state.InstallId || m.Runtime != state.Runtime ||
            m.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || m.Sha256 != digest)
            throw new InvalidDataException("The worker is incompatible or no longer authorized.");
    }

    private static PilotWorkerTicket SnapshotWorker(PilotWorkerTicket ticket)
    {
        if (ticket is not { Manifest.Length: > 0 and <= 4096, Signature.Length: 64 })
            throw new InvalidDataException("Invalid worker envelope.");
        return new([.. ticket.Manifest], [.. ticket.Signature]);
    }

    // A lost reply does not authorize a second refresh. An intact selection
    // with no worker is the only definite "not committed" result.
    internal bool ConfirmWorkerRefresh(PilotGeneration build, PilotWorkerTicket ticket)
    {
        ticket = SnapshotWorker(ticket);
        using var reader = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        using var gate = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Gate));
        var state = Read();
        using var journal = ConfirmMaintenanceRecord(state);
        CheckWorkerOwner(state, build);
        VerifyWorker(state, build, ticket);
        RequireMaintenanceMarkers(state);
        VerifySelection(state);
        if (state.Worker is null) return false;
        if (Fingerprint(state.Worker) != Fingerprint(ticket))
            throw new InvalidDataException("A different worker authorization was selected.");
        return true;
    }

    internal void RefreshWorker(PilotGeneration build, PilotWorkerTicket ticket, CancellationToken ct,
        Action? afterProbe = null, Action? afterPublish = null)
    {
        ct.ThrowIfCancellationRequested();
        ticket = SnapshotWorker(ticket);
        var state = Read();
        CheckWorkerOwner(state, build);
        VerifyWorker(state, build, ticket);
        if (state.Worker is not null) throw new InvalidDataException("Worker refresh is not a forward upgrade.");
        using var writer = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        using var gate = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Gate));
        using var portable = PilotPortable.Validate(_root, state);
        using var active = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        active.RequireReaders(state.Version);
        var stamp = FileRevision.Read(Path.Combine(_root, Journal));
        if (state.Phase != PilotPhase.Stable || Fingerprint(Read()) != Fingerprint(state))
            throw new InvalidDataException("The installation changed before worker refresh.");
        RequireMaintenanceMarkers(state);
        using var current = FileRevision.OpenOrdinaryFile(Path.Combine(build.Root, PilotDeltaWorker.Executable));
        if (Convert.ToHexStringLower(SHA256.HashData(current)) == build.NextWorkerDigest)
            throw new InvalidDataException("The worker image has not changed.");
        PilotDeltaWorker.ProbeNext(build, ct);
        afterProbe?.Invoke();
        ct.ThrowIfCancellationRequested();
        active.Revalidate();
        RequireMaintenanceMarkers(state);
        RequireMaintenanceRecord(state, stamp);
        VerifyWorker(state, build, ticket);
        // Commit exactly once, with the same protected, handle-published record
        // used for app selection. A refresh grants no new deletion authority.
        var next = state with { Worker = ticket, Revision = checked(state.Revision + 1), Retention = null };
        ct.ThrowIfCancellationRequested();
        Save(next);
        using var confirmed = ConfirmMaintenanceRecord(next);
        afterPublish?.Invoke();
    }

    internal static byte[] DecodeForInstall(string root, PilotGeneration build, byte[] basis, byte[] patch,
        int targetLength, CancellationToken ct, Action<PilotWorkerUsage>? measure = null)
    {
        static bool Exists(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
        }

        // Unenrolled package comparisons have no journal or ownership files.
        // Any evidence of enrollment requires a coherent managed selection.
        FileStream? gate = null;
        PilotPortable? portable = null;
        var useNext = false;
        var authorized = false;
        try
        {
            if (Exists(Path.Combine(root, Gate)) || Exists(Path.Combine(root, Journal)) ||
                Exists(Path.Combine(root, "selection.lock")) || Exists(Path.Combine(root, "profiles")))
            {
                gate = FileRevision.OpenOrdinaryFile(Path.Combine(root, Gate));
                var install = new PilotInstallation(root);
                var state = install.Read();
                CheckWorkerOwner(state, build);
                install.RequireMaintenanceMarkers(state);
                portable = PilotPortable.Validate(root, state);
                if (state.Worker is { } selected)
                {
                    VerifyWorker(state, build, selected);
                    useNext = true;
                }
            }
            // Only a decoder error after authorization can trigger fallback.
            authorized = true;
            return useNext
                ? PilotDeltaWorker.DecodeNext(build, basis, patch, targetLength, ct, measure)
                : PilotDeltaWorker.Decode(build, basis, patch, targetLength, ct, measure);
        }
        catch (Exception e) when (!authorized &&
            e is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new PilotWorkerSelectionException(e); }
        finally { portable?.Dispose(); gate?.Dispose(); }
    }
}
