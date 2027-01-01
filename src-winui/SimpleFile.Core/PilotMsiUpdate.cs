using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

internal sealed record PilotMsiPackage(Guid ProductCode, Guid UpgradeCode, string ProductVersion,
    string ProductName, string Manufacturer, bool PerUser, bool MigratesFeatures,
    string[] Features, Guid InstallDirComponent, Guid ShortcutComponent, string ComponentMap);
internal sealed record PilotMsiState(PilotMsiPackage Installed, string InstallLocation, string[] InstalledFeatures,
    bool SinglePerUserOwner, bool PolicyAllowsUpgrade, bool Quiescent, bool RebootPending, long SequenceFloor);
internal sealed record PilotMsiManifest(string Target, long Sequence, long Expires, bool InstallReady,
    Guid UpgradeCode, Guid ProductCode, string ProductVersion, long Length, string Sha256);
internal sealed record PilotMsiOffer(byte[] Manifest, byte[] Signature);
internal sealed record PilotMsiReview(string InstallLocation, string FromVersion, string ToVersion,
    string FileName, long Bytes, string Owner, string Offer);

// The installer chooses the registered location and migrates features. Expected*
// are postconditions only. The handoff never accepts arguments or properties.
internal sealed record PilotMsiHandoff(string PackagePath, Guid InstalledProduct, Guid TargetProduct,
    string ExpectedLocation, string[] ExpectedFeatures);
internal enum PilotMsiOutcome { Verified, RestartRequired, Cancelled, Busy, PolicyDenied, Failed, ReviewRequired }
internal sealed record PilotMsiResult(PilotMsiOutcome Outcome, int InstallerCode);

// Only the disposable LifecycleSmoke identity is eligible. No production MSI,
// Settings action, registry mutation or installer invocation is enabled here.
internal sealed class PilotMsiUpdate
{
    private const string Pending = "msi-handoff.pending";
    private sealed record Claim(PilotMsiReview Consent, PilotMsiPackage Package, string[] Features,
        string RootRevision, string ParentRevision, string FileIdentity, long PreviousFloor, long Sequence);
    internal const string Target = "sumafile/pilot-msi/windows-x64";
    internal static readonly Guid Upgrade = new("187C13BB-A9BA-4FD5-A6BA-9EBC2F99B3EE");
    private static readonly Guid Memory = new("DC3A2594-BB18-4FA4-87D6-2E500438BA5A");
    private static readonly Guid Shortcut = new("9CC78BB1-0DA6-4717-8926-14E131ACA2CD");
    private static readonly string[] Features =
        ["MainFeature", "SevenZip", "Remote", "Git", "TextInspector", "FileMix", "IntelligentAutoTagger"];
    private readonly byte[] _key;
    private readonly string _root;
    private readonly Func<PilotMsiState> _state;
    private readonly Func<PilotMsiOffer> _offer;

    internal PilotMsiUpdate(string root, byte[] publisher, Func<PilotMsiState> state, Func<PilotMsiOffer> offer)
    {
        var parent = Directory.GetParent(root);
        if (parent?.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !parent.Name.StartsWith("sf-msi-", StringComparison.Ordinal) ||
            root != Path.Combine(parent.FullName, "Custom SumaFile") ||
            publisher is not { Length: > 0 and <= 256 }) throw Invalid();
        _root = root;
        _key = [.. publisher];
        _state = state;
        _offer = offer;
    }

    private static Version Parse(string text)
    {
        if (!Version.TryParse(text, out var v) || v.ToString() != text ||
            v.Major > 255 || v.Minor > 255 || v.Build is < 0 or > 65535 || v.Revision != -1)
            throw Invalid();
        return v;
    }

    private static void CheckPackage(PilotMsiPackage package)
    {
        if (package is not { ProductName: "SumaFile", Manufacturer: "SumaFile Team", PerUser: true,
                MigratesFeatures: true, Features: { Length: 7 } } ||
            package.ProductCode == Guid.Empty || package.UpgradeCode != Upgrade ||
            package.InstallDirComponent != Memory || package.ShortcutComponent != Shortcut ||
            !Features.All(package.Features.Contains) || !PilotInventory.IsDigest(package.ComponentMap)) throw Invalid();
        _ = Parse(package.ProductVersion);
    }

    private PilotMsiState ReadOwner()
    {
        var state = _state();
        if (state is not { SinglePerUserOwner: true, PolicyAllowsUpgrade: true, Quiescent: true,
                RebootPending: false, SequenceFloor: >= 0, InstalledFeatures: { Length: >= 1 and <= 7 } } ||
            state.InstallLocation != _root || !state.InstalledFeatures.Contains("MainFeature") ||
            state.InstalledFeatures.Any(f => !Features.Contains(f)) ||
            state.InstalledFeatures.Distinct().Count() != state.InstalledFeatures.Length) throw Invalid();
        CheckPackage(state.Installed);
        PilotInventory.CheckDirectory(_root);
        if (Directory.EnumerateFileSystemEntries(_root, "uninstall.exe").Any()) throw Invalid();
        return state with { InstalledFeatures = state.InstalledFeatures.Order(StringComparer.Ordinal).ToArray() };
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private (PilotMsiReview Review, PilotMsiState State, PilotMsiManifest Manifest) Inspect()
    {
        var offer = _offer();
        if (offer is not { Manifest.Length: > 0 and <= 4096, Signature.Length: 64 }) throw Invalid();
        byte[] bytes = [.. offer.Manifest];
        var candidate = PilotInventory.Verify<PilotMsiManifest>(bytes, [.. offer.Signature], _key);
        var state = ReadOwner();
        var old = state.Installed;
        if (candidate.Target != Target || !candidate.InstallReady || candidate.Sequence <= state.SequenceFloor ||
            candidate.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || candidate.UpgradeCode != Upgrade ||
            candidate.ProductCode == Guid.Empty || candidate.ProductCode == old.ProductCode ||
            Parse(candidate.ProductVersion) <= Parse(old.ProductVersion) ||
            candidate.Length is <= 0 or > 134217728 || candidate.Sha256 is not { Length: 64 } ||
            !candidate.Sha256.All(char.IsAsciiHexDigitLower)) throw Invalid();
        var revision = FileRevision.Read(_root);
        if (revision.Length == 0) throw Invalid();
        var owner = Hash(JsonSerializer.SerializeToUtf8Bytes(new { revision, state }));
        return (new(_root, old.ProductVersion, candidate.ProductVersion,
            $"SumaFile_{candidate.ProductVersion}_x64-winui.msi", candidate.Length, owner, Hash(bytes)), state, candidate);
    }

    internal PilotMsiReview Review() => Inspect().Review;

    internal async Task<PilotMsiResult> ApplyAsync(PilotMsiReview consent,
        Func<string, CancellationToken, Task<Stream>> download, Func<PilotMsiHandoff, int> install,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (review, state, candidate) = Inspect();
        if (review != consent) throw Invalid();

        // Keep all ancestors pinned from the volume down, including the root
        // while the installer reads the database. Only write in sibling storage.
        var parent = Path.GetDirectoryName(_root)!;
        var pins = new Stack<IDisposable>();
        try
        {
            foreach (var directory in PilotInventory.Ancestors(_root)) pins.Push(PilotInventory.PinFolder(directory));
            var pending = Path.Combine(parent, Pending);
            if (Path.Exists(pending) || Review() != consent) throw Invalid();
            return await StageAsync(review, state, candidate, pending, download, install, ct);
        }
        finally { while (pins.TryPop(out var pin)) pin.Dispose(); }
    }

    private async Task<PilotMsiResult> StageAsync(PilotMsiReview review, PilotMsiState state,
        PilotMsiManifest candidate, string pending, Func<string, CancellationToken, Task<Stream>> download,
        Func<PilotMsiHandoff, int> install, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(_root)!;
        PilotInventory.RequireSpace(new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace, candidate.Length);
        var stage = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        using var folder = PilotInventory.PinFolder(stage);
        var packagePath = Path.Combine(stage, review.FileName);
        await using (var input = await download(review.FileName, ct))
        await using (var output = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            long remaining = candidate.Length;
            var buffer = new byte[65536];
            while (remaining > 0)
            {
                var slice = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                var count = await input.ReadAsync(slice, ct);
                if (count <= 0 || count > slice.Length) throw Invalid();
                await output.WriteAsync(slice[..count], ct);
                remaining -= count;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0) throw Invalid();
            output.Flush(true);
        }

        using var pinned = FileRevision.OpenOrdinaryFile(packagePath);
        if (!FileRevision.IsPlainInventoryFile(pinned.SafeFileHandle) || pinned.Length != candidate.Length ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(pinned, ct)) != candidate.Sha256) throw Invalid();
        var package = PilotMsiDatabase.Read(packagePath);
        CheckPackage(package);
        if (package.ProductCode != candidate.ProductCode || package.ProductVersion != candidate.ProductVersion ||
            package.ComponentMap != state.Installed.ComponentMap ||
            Review() != review) throw Invalid();
        ct.ThrowIfCancellationRequested();
        // Only one coordinator can enter. Preserve the claim across reply loss,
        // reboot or crash for manual reconciliation before any further upgrade.
        var request = new PilotMsiHandoff(packagePath, state.Installed.ProductCode, package.ProductCode,
            _root, [.. state.InstalledFeatures]);
        using var claim = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        var record = new Claim(review, package, state.InstalledFeatures, FileRevision.Read(_root),
            FileRevision.Read(parent), FileRevision.ReadIdentity(claim), state.SequenceFloor, candidate.Sequence);
        if (record.RootRevision.Length == 0 || record.ParentRevision.Length == 0 || record.FileIdentity.Length == 0)
            throw Invalid();
        claim.Write(ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(record, PilotInstallation.Strict),
            Entropy(), DataProtectionScope.CurrentUser));
        claim.Flush(true);
        if (Review() != review) throw Invalid();
        ct.ThrowIfCancellationRequested();
        var code = install(request);
        return new(code switch
        {
            0 => Confirm(record),
            1641 or 3010 => PilotMsiOutcome.RestartRequired,
            1602 => PilotMsiOutcome.Cancelled,
            1618 => PilotMsiOutcome.Busy,
            1625 => PilotMsiOutcome.PolicyDenied,
            _ => PilotMsiOutcome.Failed,
        }, code);
    }

    private byte[] Entropy() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Target, _root, _key }));

    // Inspect the current registration after reboot or an ambiguous return.
    // This report never executes the installer again, clears the pending claim,
    // uses a path from the record, or grants authorization for another update.
    internal PilotMsiOutcome Reconcile(PilotMsiReview consent)
    {
        var pins = new Stack<IDisposable>();
        try
        {
            PilotInventory.CheckDirectory(_root);
            foreach (var directory in PilotInventory.Ancestors(_root)) pins.Push(PilotInventory.PinFolder(directory));
            using var file = FileRevision.OpenOrdinaryFile(Path.Combine(Path.GetDirectoryName(_root)!, Pending));
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is <= 0 or > 32768)
                return PilotMsiOutcome.ReviewRequired;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            var clear = ProtectedData.Unprotect(bytes, Entropy(), DataProtectionScope.CurrentUser);
            var claim = JsonSerializer.Deserialize<Claim>(clear, PilotInstallation.Strict);
            if (claim?.Consent is null || claim.Consent != consent || consent.InstallLocation != _root ||
                claim.Package is null || claim.Package.ProductVersion != consent.ToVersion ||
                claim.FileIdentity is not { Length: > 0 } || claim.FileIdentity != FileRevision.ReadIdentity(file))
                return PilotMsiOutcome.ReviewRequired;
            CheckPackage(claim.Package);
            return Confirm(claim);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or CryptographicException or JsonException)
        {
            return PilotMsiOutcome.ReviewRequired;
        }
        finally { while (pins.TryPop(out var pin)) pin.Dispose(); }
    }

    private PilotMsiOutcome Confirm(Claim claim)
    {
        try
        {
            // Files can change during repair. A replacement directory at the
            // remembered name, or an unrelated registration, is not proof.
            if (claim.RootRevision is null || claim.ParentRevision is null ||
                !FileRevision.SameFolder(_root, claim.RootRevision) ||
                !FileRevision.SameFolder(Path.GetDirectoryName(_root)!, claim.ParentRevision))
                return PilotMsiOutcome.ReviewRequired;
            var current = ReadOwner();
            var target = claim.Package;
            if (current.Installed.ProductCode == target.ProductCode &&
                current.Installed.ProductVersion == target.ProductVersion &&
                current.Installed.ComponentMap == target.ComponentMap &&
                claim.PreviousFloor >= 0 && claim.Sequence > claim.PreviousFloor &&
                (current.SequenceFloor == claim.PreviousFloor || current.SequenceFloor == claim.Sequence) &&
                claim.Features is not null && current.InstalledFeatures.SequenceEqual(claim.Features))
                return PilotMsiOutcome.Verified;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        return PilotMsiOutcome.ReviewRequired;
    }

    private static InvalidDataException Invalid() => new("Cannot verify the MSI upgrade and its registered owner.");
}
