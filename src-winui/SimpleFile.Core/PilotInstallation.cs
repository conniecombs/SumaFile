using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The managed fixture is deliberately disjoint from both the install and the
// standalone desktop pilot. One durable record selects a trial generation AND
// fences all cooperating owners. A crashed coordinator releases no authority.
internal enum PilotPhase { Stable, Quiescing, Draining, Ready, Trial, Committed, RollingBack, RolledBack, Deferred, Rescue }

internal sealed record PilotRelease(byte[] Manifest, byte[] Signature, bool IncludeData, string Digest, long Sequence)
{
    // The arrays belong to the caller. Only persist the bytes we verified,
    // even if control returns to that caller while participants drain.
    internal PilotRelease Snapshot()
    {
        if (Manifest is not { Length: > 0 and <= 16384 } || Signature is not { Length: 64 })
            throw new InvalidDataException("Invalid release envelope.");
        return this with { Manifest = [.. Manifest], Signature = [.. Signature] };
    }

    internal PilotInventory Verify(string root, byte[] key, long floor)
    {
        var inventory = PilotInventory.Open(root, Manifest, Signature, key, floor, IncludeData);
        if (inventory.Digest == Digest && inventory.Sequence == Sequence) return inventory;
        inventory.Dispose();
        throw new InvalidDataException("Inventory selection mismatch.");
    }
}

internal sealed record PilotMember(string Name, string Identity);
internal sealed record PilotConsent(string Transaction, string InstallId, string Runtime, string Source,
    string Target, string Artifact, string Participants, long Revision, long Deadline, string Proof = "",
    string? BridgeSignature = null);
internal sealed record PilotEvidence(string ProfileId, string Epoch, int Pid, long Created,
    int Supervisor, long SupervisorCreated, long AdmissionVersion,
    bool AlreadyFrozen, long CatalogWatermark, long ReceiptWatermark, string AcceptedSet, bool Exited,
    string StateDigest = "", long FrozenThrough = 0, string[]? InFlight = null,
    string? TrialProof = null, string? StartupProof = null, string? RollbackProof = null,
    string? ExplorerFence = null, string? WorkDigest = null,
    int CatalogVersion = 0, int MinTicketVersion = 0, int MaxTicketVersion = 0);
internal enum PilotDrainAction { Status, Resume, Cancel }
internal sealed record PilotDrainReply(LocalCopyPause Observed, bool CancellationAccepted = false);

internal sealed record PilotSelection(int Version, string InstallId, string Runtime, byte[] Publisher,
    PilotMember[] Members, long Revision, long SequenceFloor, PilotPhase Phase, PilotRelease Selected,
    PilotRelease? Predecessor, PilotRelease? Candidate, PilotConsent? Consent, PilotEvidence[] Evidence, string Result,
    PilotManagedRegistration? Registration = null, string? PortableDigest = null, PilotRetention? Retention = null,
    PilotWorkerTicket? Worker = null)
{
    internal bool AllowsLaunch => Phase is PilotPhase.Stable or PilotPhase.RolledBack or PilotPhase.Deferred;
}

internal sealed partial class PilotInstallation
{
    internal static readonly JsonSerializerOptions Strict = new()
    {
        MaxDepth = 12, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private const string MemberFile = "pilot-member.bin";
    private const string Gate = "launch.lock";
    private const string Journal = "selection.bin";
    private readonly string _root;
    private readonly string _identity;
    private readonly byte[] _entropy;

    internal PilotInstallation(string root)
    {
        _root = root;
        _identity = PilotInventory.InstallIdentity(root);
        _entropy = Encoding.UTF8.GetBytes($"SumaFile.pilot-selection.v1\0{root}\0{_identity}");
    }

    private string Profile(PilotMember member) => Path.Combine(_root, "profiles", member.Name, "profile");

    // The v2 selection and marker are a pair. Old coordinators cannot
    // enroll a move, or reopen a profile with a newer history layout.
    private string Membership(int version, string profileIdentity) =>
        version == 1 ? _identity : $"move-v7:{_identity}:{profileIdentity}";

    // Read-only trial equivalent of following either managed shortcut.
    internal string ResolveBridge(PilotGeneration build)
    {
        var legacy = PilotBridge.LegacyRoot(_root);
        using var gate = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Gate));
        var state = Read();
        var expected = PilotBridge.Shortcut(build, _root);
        if (!state.AllowsLaunch || state.Runtime != build.Digest || state.Registration is not { } registration ||
            registration.Original.InstallLocation != legacy || registration.StartMenuShortcut != expected ||
            registration.DesktopShortcut != expected)
            throw new InvalidDataException("No verified bridge selection.");
        using var selected = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        return selected.Digest;
    }

    private PilotMember[] Members()
    {
        var parent = Path.Combine(_root, "profiles");
        SyncPaths.VerifyRoot(parent);
        var names = Directory.EnumerateFileSystemEntries(parent).Take(9).ToArray();
        if (names.Length is 0 or > 8) throw new InvalidDataException("Expected 1 to 8 managed profiles.");
        var members = new List<PilotMember>();
        foreach (var path in names.Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (!Guid.TryParseExact(name, "N", out var id) || name != id.ToString("N"))
                throw new InvalidDataException("Unexpected participant in installation.");
            var profile = Path.Combine(path, "profile");
            var identity = PilotEndpoint.Identity(profile);
            if (members.Any(m => m.Identity == identity)) throw new InvalidDataException("Aliased profile.");
            members.Add(new(name, identity));
        }
        return [.. members];
    }

    // Called once, before any engine for this fixture is started. Missing or
    // damaged selection records never become a new blank installation.
    internal void Initialize(PilotGeneration build, PilotRelease baseline, byte[] publisher, PilotPortable? portable = null)
    {
        baseline = baseline.Snapshot();
        if (publisher is not { Length: > 0 and <= 256 }) throw new InvalidDataException("Invalid publisher.");
        publisher = [.. publisher];
        portable?.Revalidate(_root, publisher);
        using var writer = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        using var verified = baseline.Verify(_root, publisher, 0);
        var version = verified.SupportsReviewedTransfers() ? 2 : 1;
        var members = Members();
        using var gate = new FileStream(Path.Combine(_root, Gate), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var member in members)
        {
            var profile = Profile(member);
            using var owner = LocalCopyPilot.OpenSharedProfile(profile);
            if (owner.Length != 9 || File.Exists(Path.Combine(profile, PilotEndpoint.RecordName)))
                throw new InvalidDataException("Only unused shared fixtures can enroll.");
            using var explorers = PilotExplorerParticipant.Fence(profile, create: true);
            using var marker = new FileStream(Path.Combine(profile, MemberFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            marker.Write(Encoding.UTF8.GetBytes(Membership(version, member.Identity)));
            marker.Flush(true);
        }
        Directory.CreateDirectory(Path.Combine(_root, "shadows"));
        Save(new(version, _identity, build.Digest, publisher, members, 1, baseline.Sequence,
            PilotPhase.Stable, baseline, null, null, null, [], "Initialized", PortableDigest: portable?.Digest));
    }

    private void Save(PilotSelection state)
    {
        using var portable = PilotPortable.Validate(_root, state);
        if (PilotInventory.InstallIdentity(_root) != _identity || !Members().SequenceEqual(state.Members))
            throw new InvalidDataException("The installation or its owner set changed.");
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state, Strict), _entropy,
            DataProtectionScope.CurrentUser);
        if (data.Length > 512 * 1024) throw new InvalidDataException("Selection record too large.");
        FileRevision.PublishPilotRecord(Path.Combine(_root, Journal), data);
    }

    internal PilotSelection Read()
    {
        using var file = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Journal), allowRename: true);
        if (file.Length is <= 0 or > 512 * 1024) throw new InvalidDataException("Invalid selection size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var state = JsonSerializer.Deserialize<PilotSelection>(
            ProtectedData.Unprotect(bytes, _entropy, DataProtectionScope.CurrentUser), Strict);
        if (state is not { Version: 1 or 2, Revision: > 0 } || state.InstallId != _identity ||
            state.Selected.Sequence > state.SequenceFloor || !Enum.IsDefined(state.Phase) ||
            !Members().SequenceEqual(state.Members))
            throw new InvalidDataException("Invalid installation selection or membership.");
        using var portable = PilotPortable.Validate(_root, state);
        return state;
    }

    // All new connections, engine launches and proposals cross this same gate.
    // A managed profile cannot opt out by moving or aliasing its directory.
    internal static IDisposable? Enter(string profile, string? runtime = null, bool requireNewReader = false)
    {
        var parent = Directory.GetParent(profile)?.Parent;
        var markerPath = Path.Combine(profile, MemberFile);
        var managed = parent?.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase) == true &&
            parent.Parent?.Name.Equals("pilot-install", StringComparison.OrdinalIgnoreCase) == true;
        try { _ = File.GetAttributes(markerPath); }
        catch (FileNotFoundException) when (!managed) { return null; }
        if (!managed) throw new InvalidDataException("Managed profile outside its installation.");
        var root = parent!.Parent!.FullName;
        var install = new PilotInstallation(root);
        var access = FileRevision.OpenOrdinaryFile(Path.Combine(root, Gate));
        try
        {
            var state = install.Read();
            var identity = PilotEndpoint.Identity(profile);
            VerifyMarker(markerPath, install.Membership(state.Version, identity));
            if (!state.AllowsLaunch || requireNewReader && state.Version != 2 ||
                runtime is not null && state.Runtime != runtime ||
                !state.Members.Any(m => install.Profile(m) == profile && identity == m.Identity))
                throw new IOException("Managed profile is fenced or has changed.");
            using var selected = state.Selected.Verify(root, state.Publisher, state.Selected.Sequence - 1);
            if (requireNewReader && !selected.SupportsReviewedTransfers())
                throw new InvalidDataException("The selected trial cannot read reviewed transfers.");
            return access;
        }
        catch { access.Dispose(); throw; }
    }

    private static void VerifyMarker(string path, string value, bool liveOwner = false)
    {
        // The live Rust owner holds write access and shares only reads. A
        // verification reader must allow that existing writer until exit.
        using var marker = liveOwner ? FileRevision.OpenForViewing(path) : FileRevision.OpenOrdinaryFile(path);
        var expected = Encoding.UTF8.GetBytes(value);
        if (!FileRevision.IsPlainInventoryFile(marker.SafeFileHandle) || marker.Length != expected.Length)
            throw new InvalidDataException("Unrecognized membership.");
        var bytes = new byte[expected.Length];
        marker.ReadExactly(bytes);
        if (!bytes.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Profile binding changed.");
    }

    internal PilotConsent Consent(PilotRelease target, DateTimeOffset deadline, string? bridgeSignature = null)
    {
        target = target.Snapshot();
        var state = Read();
        if (!state.AllowsLaunch || target.Sequence <= state.SequenceFloor) throw new InvalidOperationException("Ineligible update.");
        using var verified = target.Verify(_root, state.Publisher, state.SequenceFloor);
        var request = new PilotConsent(Guid.NewGuid().ToString("N"), _identity, state.Runtime, state.Selected.Digest, target.Digest,
            Fingerprint(target), Fingerprint(Owners(state)), state.Revision, deadline.ToUnixTimeSeconds(),
            BridgeSignature: bridgeSignature);
        var proof = ProtectedData.Protect(Encoding.ASCII.GetBytes(Fingerprint(request)), _entropy,
            DataProtectionScope.CurrentUser);
        return request with { Proof = Convert.ToBase64String(proof) };
    }

    private bool Authorized(PilotConsent request)
    {
        if (request.Proof.Length is 0 or > 2048) return false;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(request.Proof), _entropy,
                DataProtectionScope.CurrentUser);
            return CryptographicOperations.FixedTimeEquals(bytes,
                Encoding.ASCII.GetBytes(Fingerprint(request with { Proof = "" })));
        }
        catch (Exception error) when (error is CryptographicException or FormatException) { return false; }
    }

    private static string Fingerprint<T>(T data) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Strict)));
}
