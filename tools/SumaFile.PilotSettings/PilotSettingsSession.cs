using System.Diagnostics;
using System.Text.Json;

namespace SimpleFile.Core;

// Linked into the disposable desktop and its tests only. The window owns
// neither the update nor its state. Reopening reads the same selection.bin.
internal sealed record PilotSettingsReview(PilotConsent Consent, PilotRelease Target, bool Recover, PilotFeedHead? Feed = null)
{
    internal bool IsCurrent(PilotUpdateStatus status, DateTimeOffset now) => Recover
        ? status.CanRecover && status.Transaction == Consent.Transaction
        : status.CanReview && status.Feed == Feed && status.Revision == Consent.Revision &&
            now.ToUnixTimeSeconds() < Consent.Deadline;
}
internal sealed record PilotPendingTransfer(string Member, Guid Operation)
{
    public override string ToString() => Operation.ToString("N");
}

internal sealed record PilotUpdateStatus(PilotPhase Phase, long Revision, long Selected, long? Target, string? Transaction,
    string Detail, bool CanReview, bool CanRecover, PilotPendingTransfer[] Transfers,
    PilotFeedHead? Feed, bool CanPrepare, bool Preparing);

internal sealed class PilotSettingsSession
{
    internal const string OfferFile = "settings-offer.json";
    private const int MaxBytes = 32768;
    private readonly string _root, _stage, _offer, _source, _prepared;
    private readonly PilotInstallation _installation;
    private readonly string _runtime;

    internal PilotSettingsSession(string stage, string root)
    {
        var parent = PilotPreparation.Parent(root);
        using var build = new PilotGeneration(stage);
        _root = root;
        _stage = build.Root;
        _runtime = build.Digest;
        _offer = Path.Combine(parent, OfferFile);
        _source = Path.Combine(parent, PilotPreparation.DirectoryName);
        _prepared = Path.Combine(parent, PilotPreparation.Prepared);
        _installation = new(root);
        _ = Current();
    }

    private PilotSelection Current()
    {
        var state = _installation.Read();
        if (state.Runtime != _runtime || state.PortableDigest is not null ||
            state.Consent?.BridgeSignature is not null && !state.AllowsLaunch)
            throw new InvalidDataException("This runtime cannot manage the selected installation.");
        return state;
    }

    internal PilotUpdateStatus Read() => Describe(Current());

    // The activation worker holds selection.lock across all intermediate
    // phases. Reading a journal in Draining does not imply the worker died.
    // This is a display hint only. Recovery checks consent again under the lock.
    private bool CanRecover(PilotSelection state)
    {
        if (state.AllowsLaunch || state.Phase == PilotPhase.Rescue || state.Candidate is null ||
            state.Consent is null) return false;
        try
        {
            using var observation = FileRevision.OpenOrdinaryFile(Path.Combine(_root, "selection.lock"));
            return observation.Length == 0 && FileRevision.IsPlainInventoryFile(observation.SafeFileHandle) &&
                Current().Revision == state.Revision;
        }
        catch (IOException) { return false; }
    }

    private PilotUpdateStatus Describe(PilotSelection state)
    {
        var inFlight = new List<PilotPendingTransfer>();
        var recover = CanRecover(state);
        if (state.Phase == PilotPhase.Draining && !recover)
        {
            if (state.Evidence.Length != state.Members.Length) throw new InvalidDataException("Incomplete owner list.");
            foreach (var (member, evidence) in state.Members.Zip(state.Evidence))
                if (!evidence.Exited)
                    foreach (var id in evidence.InFlight ?? [])
                        inFlight.Add(new(member.Identity, Guid.ParseExact(id, "N")));
        }
        var feed = state.Feed;
        var available = state.AllowsLaunch && state.Registration is null && Directory.Exists(_source);
        var preparing = available && HasSourceOwner();
        var canReview = state.AllowsLaunch && !preparing && (feed is null ? !available && File.Exists(_offer) :
            available && !feed.Held && feed.Sequence > state.SequenceFloor && HasCurrentReport(state, feed));
        var detail = preparing ? "Preparing the signed update. You can close this window." :
            feed?.Held == true && state.AllowsLaunch ? "The publisher has put this update on hold." : state.Result;
        return new(state.Phase, state.Revision, state.Selected.Sequence, state.Candidate?.Sequence,
            state.Consent?.Transaction, detail, canReview, recover, [.. inFlight], feed, available && !preparing, preparing);
    }

    private bool HasCurrentReport(PilotSelection state, PilotFeedHead feed)
    {
        try
        {
            var report = PilotPreparationReport.Read(_prepared, PilotPreparation.Capture(_root, state), feed);
            var (manifest, _) = PilotInventory.VerifyReleaseMetadata(report.Release, state.Publisher);
            return manifest.InstallId == state.InstallId;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or JsonException)
        {
            return false;
        }
    }

    private bool HasSourceOwner()
    {
        using var pin = FileRevision.HoldCopyFolder(_source, exactLeaf: true);
        try
        {
            using var file = FileRevision.OpenOrdinaryFile(Path.Combine(_source, PilotPreparation.Lease));
            if (file.Length != 0 || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
                throw new InvalidDataException("Invalid preparation lock.");
            return false;
        }
        catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 })
        {
            return true;
        }
    }

    private static T ReadOffer<T>(string path) where T : class
    {
        using var file = FileRevision.OpenOrdinaryFile(path);
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Invalid staged release.");
        return JsonSerializer.Deserialize<T>(file, PilotInstallation.Strict)
            ?? throw new InvalidDataException("Missing staged release.");
    }

    internal async Task<PilotPreparationReport> PrepareAsync(JobObject? containment = null)
    {
        using var build = new PilotGeneration(_stage);
        var state = Current();
        if (build.Digest != _runtime || !Describe(state).CanPrepare)
            throw new InvalidOperationException("No available signed source.");
        var request = PilotPreparation.Capture(_root, state);
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, PilotInstallation.Strict);
        if (await RunWorkerAsync(build, "--prepare-trial", payload, containment).ConfigureAwait(false) != 0)
            throw new IOException("Preparation could not be verified. Refresh the update.");
        var live = Current();
        if (request != PilotPreparation.Capture(_root, live) || live.Feed is null)
            throw new InvalidOperationException("The installation changed during preparation.");
        return PilotPreparationReport.Read(_prepared, request, live.Feed);
    }

    internal PilotSettingsReview Review()
    {
        var state = Current();
        if (!Describe(state).CanReview)
            throw new InvalidOperationException("Finish the current update or refresh its signed feed first.");
        var offer = state.Feed is null ? ReadOffer<PilotRelease>(_offer) :
            PilotPreparationReport.Read(_prepared, PilotPreparation.Capture(_root, state), state.Feed).Release;
        var consent = _installation.Consent(offer, DateTimeOffset.UtcNow.AddMinutes(1));
        if (consent.Runtime != _runtime || consent.Revision != state.Revision)
            throw new InvalidOperationException("Selection changed. Review the update again.");
        return new(consent, offer, false, state.Feed);
    }

    internal PilotSettingsReview ReviewRecovery(string transaction)
    {
        var state = Current();
        if (!CanRecover(state) || state.Consent is not { } consent ||
            consent.Transaction != transaction || state.Candidate is not { } candidate)
            throw new InvalidOperationException("No matching interrupted transaction.");
        return new(consent, candidate.Snapshot(), true);
    }

    internal async Task<PilotDrainReply> ControlAsync(string transaction, PilotPendingTransfer job,
        PilotDrainAction action, long version, CancellationToken ct)
    {
        var state = Current();
        if (state.Consent is not { } consent || consent.Transaction != transaction)
            throw new InvalidOperationException("This transfer belongs to a different update.");
        using var build = new PilotGeneration(_stage);
        return await _installation.ControlAsync(build, consent, job.Member, job.Operation, action,
            Guid.NewGuid(), version, ct).ConfigureAwait(false);
    }

    // Send one immutable, bounded request over an anonymous pipe. The user
    // can close Settings after handoff. Only the journal proves the outcome.
    internal async Task<PilotUpdateStatus> ExecuteAsync(PilotSettingsReview review, JobObject? containment = null)
    {
        using var build = new PilotGeneration(_stage);
        var state = Current();
        if (build.Digest != _runtime || (review.Recover
            ? state.Consent != review.Consent || !CanRecover(state)
            : !review.IsCurrent(Describe(state), DateTimeOffset.UtcNow)))
            throw new InvalidOperationException("The update changed. Refresh Settings.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Root = _root, review.Consent, review.Target, InterruptAfter = (string?)null,
        }, PilotInstallation.Strict);
        var mode = review.Recover ? "--recover-trial" : review.Feed is null ? "--update-trial" : "--feed-trial";
        var exit = await RunWorkerAsync(build, mode, payload, containment).ConfigureAwait(false);
        var result = Current();
        if (result.Consent != review.Consent || exit is not (0 or 5) ||
            result.Phase == PilotPhase.Stable && result.Selected.Digest != review.Target.Digest)
            throw new IOException("Update was not confirmed. Refresh the transaction before retrying.");
        return Describe(result);
    }

    private static async Task<int> RunWorkerAsync(PilotGeneration build, string mode, byte[] payload, JobObject? containment)
    {
        if (payload.Length > MaxBytes) throw new InvalidDataException("Update request too large.");
        var start = new ProcessStartInfo(Path.Combine(build.Root, PilotGeneration.Launcher))
        {
            WorkingDirectory = build.Root, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { mode },
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        using var worker = Process.Start(start) ?? throw new IOException("Cannot launch the update coordinator.");
        containment?.Assign(worker);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using (var input = worker.StandardInput)
            await input.BaseStream.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
        await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        return worker.ExitCode;
    }
}
