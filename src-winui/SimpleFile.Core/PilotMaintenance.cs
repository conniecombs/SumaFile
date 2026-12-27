using Microsoft.Win32.SafeHandles;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// A short-lived, profile-specific barrier for the staged local copy route.
// It never authorizes installing a build or touching other writers.
internal sealed class PilotMaintenance : IDisposable
{
    private readonly SafeFileHandle _launcher;
    private readonly IDisposable _folder;
    private readonly FileStream _explorers;

    private PilotMaintenance(SafeFileHandle launcher, IDisposable folder, FileStream explorers) =>
        (_launcher, _folder, _explorers) = (launcher, folder, explorers);

    internal static async Task<PilotMaintenance?> TryAcquireAsync(
        PilotGeneration build, string profile, CancellationToken ct, PilotEvidence? expected = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        var background = BackgroundTransfers.IsProfile(profile);
        if (background && expected is not null) return null;
        if (!PilotRoutes.CoversEngineScope(Protocol.PilotDomainMethods)) return null;
        using var participant = expected is null ? PilotInstallation.Enter(profile, build.Digest) : null;
        var directory = FileRevision.HoldCopyFolder(profile);
        SafeFileHandle? lease = null;
        FileStream? explorers = null;
        try
        {
            var record = PilotEndpoint.Read(profile, build.Digest);
            if (record is not { Retired: false, Epoch.Length: > 0 }) return null;
            if (!background && PilotUiLifetime.Status(profile).Running) return null;
            if (expected is not null && (expected.ProfileId != record.ProfileId || expected.Epoch != record.Epoch ||
                expected.Pid != record.Pid || expected.Created != record.Created ||
                expected.Supervisor != record.Supervisor || expected.SupervisorCreated != record.SupervisorCreated)) return null;
            using var engine = record.OpenEngine(build.Root);
            if (engine is null) return null;
            // Close Explorer admission before freezing any work. The lock
            // stays with the certificate through the caller's entire window.
            try
            {
                explorers = PilotExplorerParticipant.Fence(profile, create: expected is null && participant is null);
            }
            catch (IOException) { return null; }
            if (expected is not null && PilotExplorerParticipant.Proof(explorers) != expected.ExplorerFence)
                return null;

            // Never wait for work while holding the supervisor's launch lock.
            await using (var client = await record.AttachAsync(engine, ct).ConfigureAwait(false))
            {
                var initial = await client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
                if (initial.Epoch != record.Epoch) return null;
                if (expected is not null && (!initial.Frozen || initial.Version != expected.AdmissionVersion)) return null;
                var frozen = initial.Frozen ? initial :
                    await TransitionAsync(client, initial, true, ct).ConfigureAwait(false);
                if (!frozen.Drained)
                {
                    // Restore only our own transition. A competing writer changes
                    // the version and the engine will reject this stale request.
                    if (!initial.Frozen)
                        await TransitionAsync(client, frozen, false, ct).ConfigureAwait(false);
                    return null;
                }
                await client.ShutdownAsync(ct).ConfigureAwait(false);
            }
            await engine.WaitForExitAsync(ct).ConfigureAwait(false);
            if (engine.ExitCode != 0) return null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var final = PilotEndpoint.Read(profile, build.Digest);
                if (!SameOwner(record, final)) return null;
                if (final!.Retired)
                {
                    if (final.LastExitCode != 0) return null;
                    try { lease = FileRevision.AcquirePilotSupervisorLock(profile); }
                    catch (IOException) { /* The retiring supervisor may still hold the lock. */ }
                    if (lease is not null) break;
                }
                await Task.Delay(40, ct).ConfigureAwait(false);
            }

            // A replacement could have won the race between exit and lock acquisition.
            var locked = PilotEndpoint.Read(profile, build.Digest);
            if (locked is not { Retired: true, LastExitCode: 0 } || !SameOwner(record, locked)) return null;
            using var marker = FileRevision.OpenOrdinaryFile(Path.Combine(profile, "local-copy.owner"));
            var binding = background ? BackgroundTransfers.Marker(profile) : "engine-v1:" + build.Digest;
            if (marker.Length != binding.Length) return null;
            var data = new byte[binding.Length];
            marker.ReadExactly(data);
            if (System.Text.Encoding.ASCII.GetString(data) != binding) return null;
            ct.ThrowIfCancellationRequested();
            var result = new PilotMaintenance(lease, directory, explorers);
            lease = null;
            directory = null;
            explorers = null;
            return result;
        }
        finally
        {
            lease?.Dispose();
            explorers?.Dispose();
            directory?.Dispose();
        }
    }

    private static bool SameOwner(PilotEndpoint original, PilotEndpoint? next) =>
        next is not null && original.Pid == next.Pid && original.Created == next.Created &&
        original.Epoch == next.Epoch && original.Pipe == next.Pipe &&
        original.Supervisor == next.Supervisor && original.SupervisorCreated == next.SupervisorCreated;

    private static async Task<LocalCopyAdmission> TransitionAsync(NamedPipeJsonClient client,
        LocalCopyAdmission state, bool freeze, CancellationToken ct)
    {
        var changed = await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"),
            state.Version, freeze, ct).ConfigureAwait(false);
        if (changed.Frozen != freeze || changed.Epoch != state.Epoch || changed.Version != checked(state.Version + 1))
            throw new InvalidDataException("Unconfirmed pilot admission transition.");
        return changed;
    }

    public void Dispose()
    {
        _launcher.Dispose();
        _explorers.Dispose();
        _folder.Dispose();
    }
}
