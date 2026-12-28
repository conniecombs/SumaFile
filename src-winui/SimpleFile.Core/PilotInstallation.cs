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
    internal string ManifestHash() => Convert.ToHexStringLower(SHA256.HashData(Manifest));

    // The arrays belong to the caller. Only persist the bytes we verified,
    // even if control returns to that caller while participants drain.
    internal PilotRelease Snapshot()
    {
        if (Manifest is not { Length: > 0 and <= PilotInventory.MaxManifestBytes } || Signature is not { Length: 64 })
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
    PilotWorkerTicket? Worker = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PilotFeedHead? Feed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PilotPublisherHistory? Publishers = null)
{
    internal byte[]? PortablePublisher => Publishers?.MarkerKey;
    internal const int ReviewedTransfers = 2;
    internal const int Replacements = 3;
    internal const int VerifiedMoves = 4;
    internal const int FolderCreation = 5;
    internal const int PreservedReviews = 6;
    internal const int Latest = PreservedReviews;

    // Only an empty profile has a zero maximum. Individual tickets must
    // always have a settled layout, including when validating rollback.
    internal static int MinimumVersion(long ticket) => Compatibility(ticket).Selection;
    internal static int ShadowVersion(int maximum, int catalog = 1)
    {
        var layout = maximum == 0 ? 2 : Compatibility(maximum).Shadow;
        return catalog switch
        {
            >= 1 and <= 4 => layout,
            >= 5 and <= 8 when maximum > 0 => 7,
            _ => throw new InvalidDataException("Unknown transfer catalog or missing review tickets."),
        };
    }

    private static (int Selection, int Shadow) Compatibility(long ticket) => ticket switch
    {
        4 or 5 => (1, 2),
        7 or 8 => (ReviewedTransfers, 3),
        9 => (Replacements, 4),
        10 => (VerifiedMoves, 5),
        11 => (FolderCreation, 6),
        12 => throw new InvalidDataException("Cross-volume folder tickets require the production background profile."),
        _ => throw new InvalidDataException("Unknown or unsettled ticket layout."),
    };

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

    // Keep the enrollment version and marker paired for the installation's
    // lifetime. An update alone cannot enable a new ticket format.
    private string Membership(int version, string profileIdentity) => version switch
    {
        1 => _identity,
        PilotSelection.ReviewedTransfers => $"move-v7:{_identity}:{profileIdentity}",
        PilotSelection.Replacements => $"replace-v9:{_identity}:{profileIdentity}",
        PilotSelection.VerifiedMoves => $"verified-v10:{_identity}:{profileIdentity}",
        PilotSelection.FolderCreation => $"folder-v11:{_identity}:{profileIdentity}",
        PilotSelection.PreservedReviews => $"review-v5:{_identity}:{profileIdentity}",
        _ => throw new InvalidDataException("Unknown managed membership version."),
    };

    // A shortcut follows the latest eligible selection. A bridge retry must
    // also refer to the exact transaction that produced it.
    internal string ResolveBridge(PilotGeneration build, PilotConsent? completed = null)
    {
        var legacy = PilotBridge.LegacyRoot(_root);
        using var gate = FileRevision.OpenOrdinaryFile(Path.Combine(_root, Gate));
        var state = Read();
        var expected = PilotBridge.Shortcut(build, _root);
        if (!state.AllowsLaunch || state.Runtime != build.Digest || state.PortableDigest is not null ||
            state.Registration is not { } registration ||
            registration.Original.InstallLocation != legacy || registration.StartMenuShortcut != expected ||
            registration.DesktopShortcut != expected)
            throw new InvalidDataException("No verified bridge selection.");
        if (completed is not null && (state.Phase != PilotPhase.Stable || state.Consent != completed ||
            completed.BridgeSignature is null || state.Selected.Digest != completed.Target))
            throw new InvalidDataException("The bridge selection changed.");
        // The resolver has no profile argument. Check every enrollment,
        // without requiring a live owner or reopening mutable legacy files.
        RequireMaintenanceMarkers(state);
        return VerifySelection(state);
    }

    private string VerifySelection(PilotSelection state)
    {
        using var selected = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        selected.RequireReaders(state.Version);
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
        using var writer = new FileStream(Path.Combine(_root, "selection.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        using var verified = baseline.Verify(_root, publisher, 0);
        var version = verified.SupportedSelectionVersion();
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

    // PublishPilotRecord renames its exclusive handle, then closes it. A
    // concurrent Settings refresh can see the new name between those calls.
    // Retry only that sharing violation, never a missing or invalid journal.
    private FileStream OpenJournal()
    {
        var path = Path.Combine(_root, Journal);
        for (var attempt = 0; ; attempt++)
        {
            try { return FileRevision.OpenOrdinaryFile(path, allowRename: true); }
            catch (IOException error) when (attempt < 10 &&
                error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 })
            {
                Thread.Sleep(10);
            }
        }
    }

    internal PilotSelection Read()
    {
        using var file = OpenJournal();
        if (file.Length is <= 0 or > 512 * 1024) throw new InvalidDataException("Invalid selection size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var state = JsonSerializer.Deserialize<PilotSelection>(
            ProtectedData.Unprotect(bytes, _entropy, DataProtectionScope.CurrentUser), Strict);
        if (state is not { Version: >= 1 and <= PilotSelection.Latest, Revision: > 0 } ||
            state.InstallId != _identity ||
            state.Selected.Sequence > state.SequenceFloor || !Enum.IsDefined(state.Phase) ||
            !Members().SequenceEqual(state.Members))
            throw new InvalidDataException("Invalid installation selection or membership.");
        state.Publishers?.Validate(state);
        using var portable = PilotPortable.Validate(_root, state);
        return state;
    }

    // All new connections, engine launches and proposals cross this same gate.
    // A managed profile cannot opt out by moving or aliasing its directory.
    internal static IDisposable? Enter(string profile, string? runtime = null, int minimum = 1) =>
        OpenGate(profile, runtime, minimum, out _);

    // The UI may offer a new ticket only after the same checks as admission.
    // Release the gate before prompting and require it again at reservation.
    internal static bool SupportsReplacement(string profile) => Supports(profile, PilotSelection.Replacements);
    internal static bool SupportsVerifiedMove(string profile) => Supports(profile, PilotSelection.VerifiedMoves);
    internal static bool SupportsFolderCreation(string profile) => Supports(profile, PilotSelection.FolderCreation);

    private static bool Supports(string profile, int minimum)
    {
        using var access = OpenGate(profile, null, 1, out var version);
        return access is null || version >= minimum;
    }

    private static IDisposable? OpenGate(string profile, string? runtime, int minimum, out int version)
    {
        version = 0;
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
            if (!state.AllowsLaunch || state.Version < minimum ||
                runtime is not null && state.Runtime != runtime ||
                !state.Members.Any(m => install.Profile(m) == profile && identity == m.Identity))
                throw new IOException("Managed profile is fenced or has changed.");
            install.VerifySelection(state);
            version = state.Version;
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
        state.Feed?.Require(target);
        // Full staging can prepare repair bytes for a damaged base. A
        // verified rollback path is still required before requesting consent.
        if (state.Feed is not null) VerifySelection(state);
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
