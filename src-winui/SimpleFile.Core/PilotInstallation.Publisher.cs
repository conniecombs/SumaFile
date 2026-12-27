using System.Security.Cryptography;

namespace SimpleFile.Core;

// One offline, dual-authorized transition. No private key or URL is supplied
// to the installation. The new publisher must attest the existing bytes too.
internal sealed record PilotPublisherManifest(string Target, string Binding, long Expires, byte[] NextKey,
    byte[] SelectedSignature, byte[]? PredecessorSignature, byte[]? WorkerSignature);
internal sealed record PilotPublisherTicket(byte[] Manifest, byte[] CurrentSignature, byte[] NextSignature);

internal sealed record PilotPublisherHistory(string LastTicket, string[] Retired, byte[]? MarkerKey)
{
    internal const int MaximumChanges = 8;

    internal static string KeyId(byte[] key)
    {
        if (key is not { Length: > 0 and <= 256 }) throw new InvalidDataException("Invalid publisher key.");
        using var signer = ECDsa.Create();
        signer.ImportSubjectPublicKeyInfo(key, out var consumed);
        if (consumed != key.Length) throw new InvalidDataException("Invalid publisher key.");
        return Convert.ToHexStringLower(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
    }

    internal void Validate(PilotSelection state)
    {
        if (!PilotInventory.IsDigest(LastTicket) || Retired is not { Length: > 0 and <= MaximumChanges } ||
            !Retired.All(PilotInventory.IsDigest) || Retired.Distinct().Count() != Retired.Length ||
            Retired.Contains(KeyId(state.Publisher)) || (MarkerKey is null) != (state.PortableDigest is null) ||
            MarkerKey is not null && KeyId(MarkerKey) != Retired[0])
            throw new InvalidDataException("Invalid publisher history.");
    }
}

internal sealed partial class PilotInstallation
{
    internal const string PublisherTarget = "sumafile/pilot-publisher/v1";

    // The offline signing fixture gets a digest, never the protected journal.
    internal static string PublisherBinding(PilotSelection state) => Fingerprint(state);

    internal PilotSelection RotatePublisher(PilotGeneration build, PilotPublisherTicket ticket, CancellationToken ct,
        Action? beforeCommit = null, Action? afterCommit = null)
    {
        ct.ThrowIfCancellationRequested();
        if (ticket is not { Manifest.Length: > 0 and <= 4096, CurrentSignature.Length: 64, NextSignature.Length: 64 })
            throw new InvalidDataException("Invalid publisher change envelope.");
        ticket = new([.. ticket.Manifest], [.. ticket.CurrentSignature], [.. ticket.NextSignature]);
        using var writer = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        using var gate = FileRevision.AcquirePilotTransitionLock(_root, Gate);
        var stamp = FileRevision.Read(Path.Combine(_root, Journal));
        var state = Read();
        if (state.Runtime != build.Digest || !state.AllowsLaunch || state.Candidate is not null)
            throw new InvalidOperationException("The installation is unavailable for publisher maintenance.");
        var id = Fingerprint(ticket);
        if (state.Publishers?.LastTicket == id)
        {
            // A lost reply can confirm the recorded change without signing
            // again. Do not confirm an installation that now needs repair.
            using var record = ConfirmMaintenanceRecord(state);
            RequireMaintenanceMarkers(state);
            VerifySelection(state);
            if (state.Worker is { } existing) VerifyWorker(state, build, existing);
            if (state.Predecessor is { } previous)
            {
                using var verified = previous.Verify(_root, state.Publisher, previous.Sequence - 1);
                verified.RequireReaders(state.Version);
            }
            return state;
        }

        var change = PilotInventory.Verify<PilotPublisherManifest>(ticket.Manifest, ticket.CurrentSignature, state.Publisher);
        if (change.Target != PublisherTarget || change.Binding != PublisherBinding(state) ||
            change.NextKey is not { Length: > 0 and <= 256 } || change.SelectedSignature is not { Length: 64 } ||
            (state.Predecessor is null) != (change.PredecessorSignature is null) ||
            (state.Worker is null) != (change.WorkerSignature is null))
            throw new InvalidDataException("Publisher change does not match the current installation.");
        PilotInventory.Verify<PilotPublisherManifest>(ticket.Manifest, ticket.NextSignature, change.NextKey);
        RequireFresh(change);

        var next = ChangePublisher(state, change, id);
        using var portable = PilotPortable.Validate(_root, state);
        RequireMaintenanceMarkers(state);
        using var selected = VerifyAttestations(state.Selected, next.Selected, state, next);
        using var rollback = state.Predecessor is { } prior
            ? VerifyAttestations(prior, next.Predecessor!, state, next) : null;
        if (state.Worker is { } worker) VerifyWorker(state, build, worker);

        beforeCommit?.Invoke();
        RequireMaintenanceRecord(state, stamp);
        RequireMaintenanceMarkers(state);
        selected.Revalidate();
        rollback?.Revalidate();
        if (next.Worker is { } refreshed) VerifyWorker(next, build, refreshed);
        RequireFresh(change);
        ct.ThrowIfCancellationRequested();
        Save(next);
        using var confirmed = ConfirmMaintenanceRecord(next);
        afterCommit?.Invoke();
        return next;
    }

    private static void RequireFresh(PilotPublisherManifest change)
    {
        if (change.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidDataException("Publisher change expired.");
    }

    private PilotInventory VerifyAttestations(PilotRelease current, PilotRelease replacement,
        PilotSelection state, PilotSelection next)
    {
        using var old = current.Verify(_root, state.Publisher, current.Sequence - 1);
        old.RequireReaders(state.Version);
        return replacement.Verify(_root, next.Publisher, current.Sequence - 1);
    }

    private static PilotSelection ChangePublisher(PilotSelection state, PilotPublisherManifest change, string id)
    {
        // The portable marker stays bound to its original signer and digest.
        // That signer cannot authorize a new release, worker or bridge.
        var marker = state.PortableDigest is null ? null : state.PortablePublisher ?? state.Publisher;
        var history = new PilotPublisherHistory(id,
            [.. state.Publishers?.Retired ?? [], PilotPublisherHistory.KeyId(state.Publisher)], marker);
        var next = state with
        {
            Publishers = history, Publisher = change.NextKey, Revision = checked(state.Revision + 1),
            Selected = state.Selected with { Signature = change.SelectedSignature },
            Predecessor = state.Predecessor is { } prior ? prior with { Signature = change.PredecessorSignature! } : null,
            Worker = state.Worker is { } worker ? worker with { Signature = change.WorkerSignature! } : null,
            // Preserve the observed sequence but invalidate outstanding offers
            // and deletion permissions from the old authority.
            Feed = state.Feed is { } head ? head with { Held = true } : null,
            Retention = null,
        };
        history.Validate(next);
        return next;
    }
}
