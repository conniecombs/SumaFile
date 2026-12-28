using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    // An interactive request leaves time to act on a captured pause. The
    // original consent deadline still bounds the entire transaction.
    internal bool InteractiveDrain { get; init; }

    private PilotEvidence[] Owners(PilotSelection state)
    {
        if (!PilotRoutes.CoversEngineScope(Protocol.PilotDomainMethods))
            throw new InvalidDataException("Unreviewed engine routes.");
        return state.Members.Select(member =>
        {
            var profile = Profile(member);
            VerifyMarker(Path.Combine(profile, MemberFile), Membership(state.Version, member.Identity));
            if (PilotUiLifetime.Status(profile).Running) throw new IOException("Desktop session still open.");
            using var explorers = PilotExplorerParticipant.Fence(profile);
            var endpoint = PilotEndpoint.Read(profile, state.Runtime);
            if (endpoint is not { Retired: false, Supervisor: > 0, SupervisorCreated: > 0, Epoch.Length: > 0 })
                throw new IOException("A participant cannot attest its identity.");
            return new PilotEvidence(member.Identity, endpoint.Epoch, endpoint.Pid, endpoint.Created,
                endpoint.Supervisor, endpoint.SupervisorCreated, -1, false, 0, 0, "", false,
                ExplorerFence: PilotExplorerParticipant.Proof(explorers));
        }).ToArray();
    }

    private static PilotEndpoint Match(string profile, string runtime, PilotEvidence bound)
    {
        var owner = PilotEndpoint.Read(profile, runtime);
        if (owner is null || owner.ProfileId != bound.ProfileId || owner.Epoch != bound.Epoch ||
            owner.Pid != bound.Pid || owner.Created != bound.Created || owner.Supervisor != bound.Supervisor ||
            owner.SupervisorCreated != bound.SupervisorCreated)
            throw new InvalidDataException("Participant changed during maintenance.");
        return owner;
    }

    private static async Task<NamedPipeJsonClient> Attach(PilotGeneration build, string profile,
        PilotEvidence bound, CancellationToken ct)
    {
        var owner = Match(profile, build.Digest, bound);
        if (owner.Retired) throw new IOException("Unexpected engine exit.");
        using var engine = owner.OpenEngine(build.Root) ?? throw new IOException("Unconfirmed participant.");
        return await owner.AttachAsync(engine, ct).ConfigureAwait(false);
    }

    // Persist the owner and intended transition before sending a freeze. A
    // lost reply is resolved from the same process epoch and version only.
    private async Task<PilotSelection> DrainAsync(SelectionWriter writer, PilotGeneration build,
        PilotSelection state, Action<PilotPhase>? cut, CancellationToken ct)
    {
        var evidence = state.Evidence;
        for (int i = 0; i < evidence.Length; i++)
        {
            var entry = evidence[i];
            await using var client = await Attach(build, Profile(state.Members[i]), entry, ct);
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            if (open.Epoch != entry.Epoch) throw new IOException("Stale admission state.");
            evidence[i] = entry with { AlreadyFrozen = open.Frozen,
                AdmissionVersion = open.Frozen ? open.Version : checked(open.Version + 1) };
            writer.Save(state);
            var frozen = open.Frozen ? open : await client.SetLocalCopyAdmissionAsync(open.Epoch,
                Guid.NewGuid().ToString("N"), open.Version, true, ct);
            RequireFrozen(evidence[i], frozen);
            evidence[i] = await Capture(client, Profile(state.Members[i]), evidence[i], state.Version, ct, atFreeze: true);
            writer.Save(state);
        }

        state = state with { Phase = PilotPhase.Draining };
        writer.Save(state);
        cut?.Invoke(state.Phase);
        writer.RequireCurrent();
        // Settle every owner before asking even one to exit. A paused or
        // unclassified operation defers the update and keeps its reservation.
        for (int i = 0; i < evidence.Length; i++)
        {
            var profile = Profile(state.Members[i]);
            await using var client = await Attach(build, profile, evidence[i], ct);
            var frozen = await client.GetLocalCopyAdmissionAsync(ct);
            RequireFrozen(evidence[i], frozen);
            for (var wait = 0; !frozen.Drained; wait++)
            {
                if (wait == (InteractiveDrain ? 200 : 20)) throw new IOException("The captured work has not drained.");
                await Task.Delay(100, ct);
                frozen = await client.GetLocalCopyAdmissionAsync(ct);
                RequireFrozen(evidence[i], frozen);
            }
            evidence[i] = await Capture(client, profile, evidence[i], state.Version, ct);
            writer.Save(state);
        }

        using var controls = await CloseControlsAsync(ct);
        for (int i = 0; i < evidence.Length; i++)
        {
            var profile = Profile(state.Members[i]);
            writer.RequireCurrent();
            using var stopped = await PilotMaintenance.TryAcquireAsync(build, profile, ct, evidence[i])
                ?? throw new IOException("No positive shutdown evidence.");
            evidence[i] = evidence[i] with { Exited = true };
            writer.Save(state);
        }
        return state;
    }

    private static void RequireFrozen(PilotEvidence entry, LocalCopyAdmission state)
    {
        if (entry.Epoch != state.Epoch || !state.Frozen || state.Version != entry.AdmissionVersion)
            throw new IOException("Unconfirmed freeze.");
    }

    private static async Task<PilotEvidence> Capture(NamedPipeJsonClient client, string profile,
        PilotEvidence owner, int selectionVersion, CancellationToken ct, bool atFreeze = false)
    {
        // Replay the bounded durable prefix without projecting receipts or
        // requiring a UI acknowledgement. Fail on gaps even across page boundaries.
        var operations = new Dictionary<string, string>(StringComparer.Ordinal);
        var receipts = new Dictionary<string, LocalCopyReceipt>(StringComparer.Ordinal);
        // Bind the service's decoding of full and retained changes to the
        // exact bytes we will inspect after the owner exits.
        var catalog = atFreeze ? null : CatalogDigest(profile);
        var scan = await LocalCopyScan.StartAsync(client, 64, ct);
        var page = scan.First;
        var capturedActive = page.ActiveOperations;
        if (page.Epoch != owner.Epoch) throw new InvalidDataException("Invalid catalog prefix.");
        long receipt = 0;
        while (true)
        {
            LocalCopyPilot.ValidateTickets(profile, page.Entries, receipts.GetValueOrDefault, ct);
            foreach (var change in page.Entries)
            {
                var previous = operations.GetValueOrDefault(change.OperationId);
                switch (change.State)
                {
                    case "accepted" when previous is null: break;
                    case "needsReview" when previous == "accepted" && selectionVersion >= PilotSelection.PreservedReviews &&
                        change.Receipt is { Reason: "interrupted", UndoEligible: false }:
                    case "completed" or "failed" when previous == "accepted":
                        receipt = change.Sequence;
                        receipts.Add(change.OperationId, change.Receipt!);
                        break;
                    case "acknowledged" when previous is "completed" or "failed" or "needsReview": break;
                    default: throw new InvalidDataException("Unresolved or inconsistent operation.");
                }
                operations[change.OperationId] = change.State;
            }
            if (!page.HasMore) break;
            page = await scan.ReadAsync(page.NextSequence, ct);
        }
        var accepted = Fingerprint(operations.Keys.Order(StringComparer.Ordinal).ToArray());
        if (receipts.Values.Any(r => r.Status == "needsReview") &&
            (await client.GetLocalCopyReviewsAsync(owner.Epoch, ct)).Length != 0)
            throw new InvalidDataException("An interrupted transfer still needs a decision.");
        if (capturedActive is not null && !capturedActive.ToHashSet(StringComparer.Ordinal)
            .SetEquals(operations.Where(entry => entry.Value == "accepted").Select(entry => entry.Key)))
            throw new InvalidDataException("Active operations disagree with the frozen history.");
        if (atFreeze)
        {
            var pending = operations.Where(item => item.Value == "accepted").Select(item => item.Key).ToArray();
            if (pending.Length > 256) throw new InvalidDataException("Too many jobs in flight.");
            return owner with { FrozenThrough = page.HighWater, InFlight = pending, AcceptedSet = accepted };
        }
        if (operations.ContainsValue("accepted") || accepted != owner.AcceptedSet || page.HighWater < owner.FrozenThrough)
            throw new InvalidDataException("The captured work changed or failed to settle.");
        foreach (var (operation, terminal) in receipts)
        {
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, profile, Guid.ParseExact(operation, "N"), ct);
            if (snapshot.Epoch != owner.Epoch || snapshot.Receipt != terminal ||
                snapshot.Acknowledged != (operations[operation] == "acknowledged"))
                throw new InvalidDataException("Ticket and catalog disagree.");
        }
        owner = owner with { CatalogWatermark = page.HighWater, ReceiptWatermark = receipt };
        var captured = ReadProfile(profile, owner, selectionVersion, ct, receipts, catalog);
        if ((captured.CatalogVersion != 1 || captured.MaxTicketVersion >= 5) &&
            operations.Values.Any(value => value != "acknowledged"))
            throw new InvalidDataException("Newer transfer layouts require acknowledged receipts.");
        return captured;
    }

    // A controller holds this lock from the phase check through the reply.
    // Exit and thaw must not overtake a command issued by another process.
    private async Task<IDisposable> CloseControlsAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return FileRevision.AcquirePilotTransitionLock(_root, "drain.lock"); }
            catch (IOException) when (attempt < 100) { await Task.Delay(25, ct); }
        }
    }

    // Never expose the raw authenticated client to a reconnecting drain UI.
    // Only settle an existing operation observed in this transaction's prefix.
    internal async Task<PilotDrainReply> ControlAsync(PilotGeneration build, PilotConsent consent, string member,
        Guid operation, PilotDrainAction action, Guid command, long version, CancellationToken ct)
    {
        // Unlike the enrollment locks, drain.lock is created on first use.
        // Verify ownership and pin the portable location before creating it.
        // The state read under the control lock still decides authorization.
        using var portable = PilotPortable.Validate(_root, Read());
        using var control = FileRevision.AcquirePilotTransitionLock(_root, "drain.lock");
        var state = Read();
        var index = Array.FindIndex(state.Members, m => m.Identity == member);
        var id = operation.ToString("N");
        var method = action switch
        {
            PilotDrainAction.Status => Protocol.GetLocalCopyPauseMethod,
            PilotDrainAction.Resume => Protocol.SetLocalCopyPauseMethod,
            PilotDrainAction.Cancel => Protocol.CancelLocalCopyMethod,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        if (state.Phase != PilotPhase.Draining || state.Consent != consent || state.Runtime != build.Digest ||
            index < 0 || state.Evidence[index].Exited || state.Evidence[index].InFlight?.Contains(id) != true ||
            !PilotRoutes.AllowsDuringDrain(method, true) || (action != PilotDrainAction.Status && command == Guid.Empty))
            throw new InvalidOperationException("Operation is not part of this drain.");
        using var deadline = Deadline(consent, ct, TimeSpan.FromSeconds(2));
        ct = deadline.Token;
        var bound = state.Evidence[index];
        await using var client = await Attach(build, Profile(state.Members[index]), bound, ct);
        RequireFrozen(bound, await client.GetLocalCopyAdmissionAsync(ct));
        var status = await client.GetLocalCopyPauseAsync(bound.Epoch, id, ct);
        if (status.Epoch != bound.Epoch || status.OperationId != id)
            throw new InvalidDataException("Mismatched drain status.");
        if (!status.Active || action == PilotDrainAction.Status) return new(status);
        RequireCurrentConsent(consent, ct);
        if (status.Version != version) throw new InvalidOperationException("Stale pause control.");
        if (action == PilotDrainAction.Resume)
        {
            if (!status.Requested) throw new InvalidOperationException("No pause to release.");
            var resumed = await client.SetLocalCopyPauseAsync(bound.Epoch, id, command.ToString("N"), version, false, ct);
            if (resumed.Epoch != bound.Epoch || resumed.OperationId != id || resumed.Requested ||
                resumed.Paused || resumed.Version != checked(version + 1))
                throw new InvalidDataException("Resume not confirmed.");
            return new(resumed);
        }
        if (!await client.CancelLocalCopyAsync(bound.Epoch, id, command.ToString("N"), 1, ct))
            throw new IOException("Cancellation not accepted.");
        return new(status, CancellationAccepted: true);
    }

    private void RequireExits(PilotSelection state)
    {
        if (state.Evidence.Length != state.Members.Length) throw new InvalidDataException("Incomplete owner record.");
        for (int i = 0; i < state.Members.Length; i++)
        {
            var evidence = state.Evidence[i];
            var profile = Profile(state.Members[i]);
            VerifyMarker(Path.Combine(profile, MemberFile), Membership(state.Version, state.Members[i].Identity));
            VerifyMarker(Path.Combine(profile, "local-copy.owner"), "engine-v1:" + state.Runtime);
            using var explorers = PilotExplorerParticipant.Fence(profile);
            if (!evidence.Exited || evidence.AcceptedSet.Length != 64 ||
                evidence.ExplorerFence != PilotExplorerParticipant.Proof(explorers) ||
                Match(profile, state.Runtime, evidence) is not { Retired: true, LastExitCode: 0 } ||
                PilotUiLifetime.Status(profile).Running)
                throw new IOException("Missing verified exit.");
            using var probe = FileRevision.AcquirePilotSupervisorLock(profile);
        }
    }

    private async Task<PilotSelection> DeferAsync(SelectionWriter writer, PilotGeneration build,
        PilotSelection state, PilotBridge? bridge)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var controls = await CloseControlsAsync(cleanup.Token);
            bridge?.Revalidate();
            for (int i = 0; i < state.Evidence.Length; i++)
            {
                var entry = state.Evidence[i];
                var profile = Profile(state.Members[i]);
                VerifyMarker(Path.Combine(profile, MemberFile), Membership(state.Version, state.Members[i].Identity));
                VerifyMarker(Path.Combine(profile, "local-copy.owner"), "engine-v1:" + build.Digest, liveOwner: !entry.Exited);
                if (entry.Exited)
                {
                    if (Match(profile, build.Digest, entry) is not { Retired: true, LastExitCode: 0 })
                        throw new IOException("Unknown prior exit.");
                    continue;
                }
                await using var client = await Attach(build, profile, entry, cleanup.Token);
                if (entry.AdmissionVersion < 0) continue;
                var current = await client.GetLocalCopyAdmissionAsync(cleanup.Token);
                if (current.Epoch != entry.Epoch) throw new IOException("Wrong epoch.");
                if (entry.AlreadyFrozen) { RequireFrozen(entry, current); continue; }
                if (!current.Frozen && (current.Version == entry.AdmissionVersion - 1 ||
                    current.Version == entry.AdmissionVersion + 1)) continue;
                RequireFrozen(entry, current);
                writer.RequireCurrent();
                var restored = await client.SetLocalCopyAdmissionAsync(current.Epoch,
                    Guid.NewGuid().ToString("N"), current.Version, false, cleanup.Token);
                if (restored.Epoch != entry.Epoch || restored.Frozen || restored.Version != current.Version + 1)
                    throw new IOException("Could not restore admission.");
            }
            using var previous = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
            previous.RequireReaders(state.Version);
            bridge?.Revalidate();
            return writer.Publish(state, PilotPhase.Deferred, "Update deferred. The previous generation remains selected.");
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            return writer.Publish(state, PilotPhase.Rescue, "Participant state is unknown. Admission remains closed.");
        }
    }
}
