using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Offline full-generation transaction. The only executable selected by this
// fixture is the signed read-only trial tool. It never replaces an installation.
internal sealed partial class PilotInstallation
{
    // Offline supervisor crash injection after the flushed shadow is pinned.
    internal Action<PilotPhase>? ShadowReady { private get; init; }

    internal Task<PilotSelection> ActivateAsync(PilotGeneration build, PilotRelease target,
        PilotConsent consent, CancellationToken ct, Action<PilotPhase>? cut = null,
        string trialMode = "normal", string startupMode = "normal") =>
        ActivateCoreAsync(build, target, consent, ct, null, cut, trialMode, startupMode);

    private async Task<PilotSelection> ActivateCoreAsync(PilotGeneration build, PilotRelease target,
        PilotConsent consent, CancellationToken ct, PilotFeedHead? refreshed, Action<PilotPhase>? cut,
        string trialMode, string startupMode)
    {
        target = target.Snapshot();
        using var writer = new SelectionWriter(this);
        var state = writer.Read();
        using var portable = PilotPortable.Validate(_root, state);
        if (portable is not null && consent.BridgeSignature is not null)
            throw new InvalidDataException("Portable roots cannot be bridged.");
        if (state.Runtime != build.Digest || target.Digest != consent.Target || Fingerprint(target) != consent.Artifact ||
            !Guid.TryParseExact(consent.Transaction, "N", out var transaction) || transaction == Guid.Empty)
            throw new InvalidDataException("Wrong transaction binding.");
        if (state.Consent?.Transaction == consent.Transaction)
        {
            if (state.Consent != consent) throw new InvalidDataException("Conflicting retry.");
            return state;
        }
        // Recheck under the writer lock. An offline request cannot bypass a
        // recorded withdrawal or the mandatory refresh for a feed installation.
        if (state.Feed != refreshed) throw new InvalidOperationException("Refresh the signed update offer.");
        state.Feed?.Require(target);
        if (!state.AllowsLaunch || consent.Revision != state.Revision || consent.InstallId != _identity ||
            consent.Runtime != build.Digest || consent.Source != state.Selected.Digest ||
            target.Sequence <= state.SequenceFloor || !Authorized(consent))
            throw new InvalidOperationException("Consent or selection changed.");
        using var deadline = Deadline(consent, ct);
        ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        using var previous = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        previous.RequireReaders(state.Version);
        using var candidate = target.Verify(_root, state.Publisher, state.SequenceFloor);
        if (consent.BridgeSignature is not null && state.Registration is not null)
            throw new InvalidOperationException("This installation has already crossed the bridge.");
        using var bridge = PilotBridge.Verify(build, _root, consent, state.Publisher);
        // All callers acquire with no wait. An existing UI, controller or
        // underway launch defers the attempt before any owner is frozen.
        using (FileRevision.AcquirePilotTransitionLock(_root, Gate))
        {
            var owners = Owners(state);
            if (Fingerprint(owners) != consent.Participants) throw new IOException("Consent is stale.");
            bridge?.Revalidate();
            ct.ThrowIfCancellationRequested();
            state = state with
            {
                Phase = PilotPhase.Quiescing, Consent = consent, Revision = checked(state.Revision + 1),
                Evidence = owners, Candidate = target, Result = "Admission closed",
            };
            writer.Save(state);
        }
        cut?.Invoke(state.Phase);
        writer.RequireCurrent();
        try
        {
            state = await DrainAsync(writer, build, state, cut, ct);
            RequireExits(state);
            state = SealProfiles(state, ct);
            state = writer.Publish(state, PilotPhase.Ready, "All owners verified");
            cut?.Invoke(state.Phase);
            previous.Revalidate();
            candidate.Revalidate();
            RequireCurrentConsent(consent, ct);
            state = writer.Publish(state, PilotPhase.Trial, "Testing candidate");
            cut?.Invoke(state.Phase);
            await ProbeAsync(writer, state, candidate, trialMode, ct);

            // Selection changes atomically, but ordinary startup remains
            // blocked until a separate postcommit readiness check succeeds.
            RequireSwitch();
            state = writer.Publish(state with { Predecessor = state.Selected, Selected = target,
                SequenceFloor = target.Sequence }, PilotPhase.Committed, "Awaiting startup readiness");
            cut?.Invoke(state.Phase);
            await ProbeAsync(writer, state, candidate, startupMode, ct);
            var retention = CaptureRetention(state, previous);
            RequireSwitch();
            // The registration and both shortcut projections become visible
            // in the same durable record that reopens admission.
            return writer.Publish(state with { Candidate = null, Registration = bridge?.Projection ?? state.Registration,
                    Retention = retention },
                PilotPhase.Stable, "Candidate ready");
        }
        catch (PilotTrialExitUnverified)
        {
            return writer.Publish(writer.Read(), PilotPhase.Rescue, "Trial exit not confirmed. Admission remains closed.");
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            return await ResolveAsync(writer, build, writer.Read(), bridge, cut);
        }

        void RequireSwitch()
        {
            // Retention bookkeeping is optional. A viable rollback target is
            // mandatory, including at the last gate before reopening admission.
            bridge?.Revalidate();
            previous.Revalidate();
            candidate.Revalidate();
            RequireCurrentConsent(consent, ct);
        }
    }

    // A resumed coordinator never infers success from the existence of
    // candidate bytes. It returns to the last verified graph or stays closed.
    internal async Task<PilotSelection> RecoverAsync(PilotGeneration build, PilotConsent? expected = null)
    {
        using var writer = new SelectionWriter(this);
        var state = writer.Read();
        using var portable = PilotPortable.Validate(_root, state);
        if (state.Runtime != build.Digest) throw new InvalidDataException("Wrong recovery runtime.");
        if (expected is not null && state.Consent != expected)
            throw new InvalidOperationException("The observed update transaction changed.");
        if (state.AllowsLaunch || state.Phase == PilotPhase.Rescue) return state;
        try
        {
            using var bridge = PilotBridge.Verify(build, _root, state.Consent!, state.Publisher);
            return await ResolveAsync(writer, build, state, bridge);
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            return writer.Publish(writer.Read(), PilotPhase.Rescue, "Recovery could not verify installation ownership.");
        }
    }

    private async Task<PilotSelection> ResolveAsync(SelectionWriter writer, PilotGeneration build,
        PilotSelection state, PilotBridge? bridge, Action<PilotPhase>? cut = null)
    {
        if (state.AllowsLaunch || state.Phase == PilotPhase.Rescue) return state;
        if (state.Phase is PilotPhase.Quiescing or PilotPhase.Draining) return await DeferAsync(writer, build, state, bridge);
        var previous = state.Selected.Digest == state.Consent!.Source ? state.Selected : state.Predecessor;
        state = writer.Publish(state, PilotPhase.RollingBack, "Rechecking predecessor against current state");
        cut?.Invoke(state.Phase);
        try
        {
            if (previous is null || previous.Digest != state.Consent!.Source) throw new InvalidDataException();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var inventory = previous.Verify(_root, state.Publisher, previous.Sequence - 1);
            await ProbeAsync(writer, state, inventory, "normal", timeout.Token);
            bridge?.Revalidate();
            inventory.Revalidate();
            timeout.Token.ThrowIfCancellationRequested();
            return writer.Publish(state with
            {
                Selected = previous, Candidate = null,
                Predecessor = state.Predecessor?.Digest == previous.Digest ? null : state.Predecessor,
            }, PilotPhase.RolledBack, "Previous generation verified. Profile data retained.");
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            return writer.Publish(state, PilotPhase.Rescue, "Rollback cannot be verified. Admission remains closed.");
        }
    }

    private async Task ProbeAsync(SelectionWriter writer, PilotSelection state, PilotInventory inventory,
        string mode, CancellationToken ct)
    {
        RequireExits(state);
        CheckProfiles(state, ct);
        inventory.Revalidate();
        // Applies to the candidate, startup check and any rollback target,
        // even if no ticket has used a newly enabled format yet.
        inventory.RequireReaders(state.Version);
        for (int i = 0; i < state.Evidence.Length; i++)
        {
            writer.RequireCurrent();
            var proof = state.Evidence[i];
            var receipt = await PilotHealthTrial.RunAsync(inventory, state.Consent!.Transaction, proof, mode, ct,
                () => { ShadowReady?.Invoke(state.Phase); writer.RequireCurrent(); })
                ?? throw new IOException("No valid health receipt.");
            state.Evidence[i] = state.Phase switch
            {
                PilotPhase.Trial => proof with { TrialProof = receipt },
                PilotPhase.Committed when proof.TrialProof is not null && receipt != proof.TrialProof =>
                    proof with { StartupProof = receipt },
                PilotPhase.RollingBack => proof with { RollbackProof = receipt },
                _ => throw new InvalidDataException("Unexpected health receipt."),
            };
        }
        ct.ThrowIfCancellationRequested();
        RequireExits(state);
        CheckProfiles(state, ct);
        ct.ThrowIfCancellationRequested();
    }

    private static void RequireCurrentConsent(PilotConsent consent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= consent.Deadline)
            throw new TimeoutException("Update consent expired.");
    }

    private static CancellationTokenSource Deadline(PilotConsent consent, CancellationToken ct, TimeSpan? limit = null)
    {
        var duration = DateTimeOffset.FromUnixTimeSeconds(consent.Deadline) - DateTimeOffset.UtcNow;
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(5))
            throw new InvalidDataException("Invalid consent deadline.");
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(limit is { } max && max < duration ? max : duration);
        return source;
    }

    private static bool ExpectedFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or InvalidOperationException or CryptographicException or JsonException
        or TimeoutException or OperationCanceledException or IpcException or BadImageFormatException
        or System.ComponentModel.Win32Exception;
}
