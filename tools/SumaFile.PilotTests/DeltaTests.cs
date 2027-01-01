using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class DeltaTheoryAttribute : TheoryAttribute
{
    public DeltaTheoryAttribute(bool bridge = false)
    {
        if (Environment.GetEnvironmentVariable("SUMAFILE_DELTA_PILOT") != "1")
            Skip = "Run test-engine-pilot.ps1 with -Delta for the bounded decoder.";
        if (bridge && Environment.GetEnvironmentVariable("SUMAFILE_BRIDGE_PILOT") != "1")
            Skip = "Run test-engine-pilot.ps1 with -Delta -Bridge to exercise the combined candidate.";
    }
}

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        private string? _packageWorkspace;
        internal string Packages => Path.Combine(_packageWorkspace ?? Root, "packages");
        internal PilotBundleSet Bundles { get; private set; } = null!;
        internal PilotBundleManifest Plans => JsonSerializer.Deserialize<PilotBundleManifest>(Bundles.Manifest)!;
        internal string Source(int n) => Path.Combine(_packageWorkspace ?? Root, "release-" + n);
        internal byte[] Publisher => _key.ExportSubjectPublicKeyInfo();
        private readonly Dictionary<int, PilotRelease> _releases = [];

        // Real trial assemblies plus a deterministic, incompressible optional
        // component with a small edit. These are disposable, signed fixtures.
        private PilotRelease DescribeRelease(int n, bool unchanged, bool includeData, string[]? directBases = null,
            int dataBytes = 512 * 1024)
        {
            var input = Path.Combine(Build.Root, n <= 2 ? "trial-baseline" : "trial-source");
            var source = Directory.CreateDirectory(Source(n)).FullName;
            foreach (var file in Directory.GetFiles(input))
                if (Path.GetFileName(file) != PilotInventory.DataFile)
                    File.Copy(file, Path.Combine(source, Path.GetFileName(file)));
            var data = new byte[dataBytes];
            new Random(8853).NextBytes(data);
            data[300000] = unchanged ? (byte)5 : (byte)n;
            File.WriteAllBytes(Path.Combine(source, PilotInventory.DataFile), data);
            var manifest = PilotInventory.Describe(Root, source, n, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            if (directBases is not null) manifest = manifest with { Version = 2, DirectBases = directBases };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            return new(bytes, _key.SignData(bytes, HashAlgorithmName.SHA256), includeData,
                PilotInventory.ComputeDigest(includeData, bytes), n);
        }

        internal void PreparePackages(int from = 4, bool unchanged = false, bool includeData = true,
            bool directWindow = false, (int Basis, int Target)? largePair = null)
        {
            int[] bases = directWindow ? [4, 3, 2] : [from];
            foreach (var n in bases.Append(from).Distinct().Order())
            {
                // Exercise a v2 release as a subsequent direct baseline too.
                string[]? earlier = directWindow && n == 4 ? [_releases[3].ManifestHash()] : null;
                _releases[n] = DescribeRelease(n, unchanged, true, earlier, largePair?.Basis ?? 512 * 1024);
            }
            Candidate = DescribeRelease(5, false, includeData, directWindow
                ? bases.Select(n => _releases[n].ManifestHash()).ToArray() : null, largePair?.Target ?? 512 * 1024);
            Baseline = _releases[from];
            using var staged = PilotInventory.Stage(Root, Source(from), Baseline.Manifest, Baseline.Signature,
                Publisher, from - 1, true);
            Bundles = DeltaPackageBuilder.Create(Build, Packages, Candidate, Source(5),
                bases.Select(i => (_releases[i], Source(i))).ToArray(), _key, segmented: largePair.HasValue);
        }

        internal void Resign(PilotBundleManifest manifest)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            Bundles = new(bytes, _key.SignData(bytes, HashAlgorithmName.SHA256));
        }

        internal PilotInventory Apply(Func<bool>? busy = null, CancellationToken? ct = null) =>
            PilotInventory.StageBundles(Build, Root, Packages, Candidate, Bundles, Publisher,
                Baseline.Sequence, Baseline, busy, ct ?? Ct);

        internal void StageHybrid()
        {
            PreparePackages(from: 2, directWindow: true);
            using var target = Apply();
            Assert.Equal("delta", target.Delivery!.Kind);
            Assert.Equal(Candidate.Digest, target.Digest);
        }

        internal void AssertTarget(PilotInventory result)
        {
            var target = JsonSerializer.Deserialize<PilotInventoryManifest>(Candidate.Manifest)!;
            var expected = target.Files.Where(f => Candidate.IncludeData || f.Component == "app").ToArray();
            Assert.Equal(expected.Select(e => e.Path).Order(), Directory.GetFiles(result.Root).Select(Path.GetFileName).Order());
            foreach (var e in expected)
            {
                var path = Path.Combine(result.Root, e.Path);
                Assert.Equal(e.Length, new FileInfo(path).Length);
                Assert.Equal(Hash(Path.Combine(Source(5), e.Path)), Hash(path));
            }
            result.Revalidate();
        }
    }

    [DeltaTheory]
    [InlineData(4, "delta")]
    [InlineData(3, "delta")]
    [InlineData(2, "delta")]
    [InlineData(1, "full")]
    public void ManagedTransactionDeltaRequiresDirectBase(int from, string kind)
    {
        using var setup = new ManagedSetup();
        setup.PreparePackages(from, directWindow: true);
        Assert.Equal(3, setup.Plans.Plans.Count(p => p.Kind == "whole"));
        using var result = setup.Apply();
        setup.AssertTarget(result);
        Assert.Equal(kind, result.Delivery!.Kind);
        Assert.Equal(1, result.Delivery.Attempts);
        Assert.Equal(result.Delivery.RequestedBytes, result.Delivery.EstimatedBytes);
        using var again = setup.Apply();
        Assert.Equal("existing", again.Delivery!.Kind);
        Assert.Equal(0, again.PayloadBytes);
    }

    [DeltaTheory]
    [InlineData("bad-base", "full", 1)]
    [InlineData("missing-base", "full", 1)]
    [InlineData("corrupt", "whole", 2)]
    [InlineData("oversized", "whole", 2)]
    [InlineData("truncated", "whole", 2)]
    [InlineData("damaged-both", "full", 3)]
    [InlineData("unsupported", "whole", 1)]
    [InlineData("wrong-base-hash", "whole", 2)]
    [InlineData("wrong-output", "whole", 2)]
    public void ManagedTransactionDeltaFallbackIsBounded(string fault, string kind, int attempts)
    {
        using var setup = new ManagedSetup();
        setup.PreparePackages();
        var manifest = setup.Plans;
        var delta = manifest.Plans.Single(p => p.Kind == "delta");
        var patchPath = Path.Combine(setup.Packages, delta.Sha256 + ".bin");
        var old = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, PilotInventory.DataFile);
        var original = Hash(old);
        switch (fault)
        {
            case "bad-base": File.WriteAllText(old, "damaged"); break;
            case "missing-base": File.Delete(old); break;
            case "corrupt":
                var bytes = File.ReadAllBytes(patchPath);
                bytes[0] ^= 1;
                File.WriteAllBytes(patchPath, bytes);
                break;
            case "oversized": File.AppendAllText(patchPath, "!"); break;
            case "truncated": File.WriteAllBytes(patchPath, [0]); break;
            case "damaged-both":
                File.Delete(patchPath);
                File.Delete(Path.Combine(setup.Packages, manifest.Plans.Single(p => p.Kind == "whole").Sha256 + ".bin"));
                break;
            case "unsupported":
                delta.Entries[0] = delta.Entries[0] with { Codec = "future-v3" };
                setup.Resign(manifest);
                break;
            case "wrong-base-hash":
                delta.Entries[0] = delta.Entries[0] with { BaseSha256 = new string('0', 64) };
                setup.Resign(manifest);
                break;
            case "wrong-output":
                var input = File.ReadAllBytes(old);
                var replacement = PilotDeltaWorker.Encode(setup.Build, input, input);
                var hash = Convert.ToHexStringLower(SHA256.HashData(replacement));
                File.WriteAllBytes(Path.Combine(setup.Packages, hash + ".bin"), replacement);
                var part = Assert.Single(delta.Entries) with { Length = replacement.Length, Sha256 = hash };
                manifest.Plans[Array.IndexOf(manifest.Plans, delta)] = delta with
                    { Length = replacement.Length, Sha256 = hash, Entries = [part] };
                setup.Resign(manifest);
                break;
        }
        using var result = setup.Apply();
        setup.AssertTarget(result);
        Assert.Equal(kind, result.Delivery!.Kind);
        Assert.Equal(attempts, result.Delivery.Attempts);
        Assert.True(result.FellBack);
        if (attempts > 1) Assert.True(result.Delivery.RequestedBytes > result.Delivery.EstimatedBytes);
        if (fault is not ("bad-base" or "missing-base")) Assert.Equal(original, Hash(old));
    }

    [DeltaTheory]
    [InlineData("untrusted")]
    [InlineData("mixed-target")]
    [InlineData("bad-path")]
    [InlineData("length")]
    [InlineData("duplicate")]
    [InlineData("all-corrupt")]
    [InlineData("cancel")]
    public void ManagedTransactionDeltaRejectsInvalidOffersWithoutPublication(string fault)
    {
        using var setup = new ManagedSetup();
        setup.PreparePackages();
        var manifest = setup.Plans;
        var delta = manifest.Plans.Single(p => p.Kind == "delta");
        switch (fault)
        {
            case "mixed-target": manifest = manifest with { Target = setup.Baseline.Digest }; break;
            case "bad-path": delta.Entries[0] = delta.Entries[0] with { Path = "../other" }; break;
            case "duplicate": manifest = manifest with { Plans = [.. manifest.Plans, delta] }; break;
            case "length": delta.Entries[0] = delta.Entries[0] with { Length = int.MaxValue }; break;
            case "all-corrupt":
                foreach (var file in Directory.GetFiles(setup.Packages)) File.WriteAllBytes(file, [1]);
                break;
        }
        setup.Resign(manifest);
        if (fault == "untrusted") setup.Bundles.Signature[0] ^= 1;
        if (fault == "cancel")
        {
            using var cancel = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() => setup.Apply(() => { cancel.Cancel(); return true; }, cancel.Token));
        }
        else if (fault == "all-corrupt") Assert.ThrowsAny<IOException>(() => setup.Apply());
        else Assert.Throws<InvalidDataException>(() => setup.Apply());
        Assert.False(Directory.Exists(Path.Combine(setup.Root, "generations", setup.Candidate.Digest)));
        using var original = setup.Baseline.Verify(setup.Root, setup.Publisher, setup.Baseline.Sequence - 1);
        original.Revalidate();
    }

    [DeltaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManagedTransactionDeltaNoChangesNeedNoPayload(bool includeData)
    {
        using var setup = new ManagedSetup();
        setup.PreparePackages(unchanged: true, includeData: includeData);
        using var result = setup.Apply();
        setup.AssertTarget(result);
        Assert.Equal(result.Delivery!.MetadataBytes, result.Delivery.RequestedBytes);
        Assert.Equal(0, result.PayloadBytes);
    }

    [DeltaTheory]
    [InlineData("too-large")]
    [InlineData("wrong-key")]
    [InlineData("four-bases")]
    [InlineData("unlisted")]
    public void ManagedTransactionDeltaPackagerRejectsUnpublishableInput(string cause)
    {
        using var setup = new ManagedSetup();
        setup.CheckPackagingRefusal(cause);
    }

    private sealed partial class ManagedSetup
    {
        internal void CheckPackagingRefusal(string cause)
        {
            var target = DescribeRelease(5, false, true, cause == "unlisted" ? [new('0', 64)] : null);
            var earlier = Enumerable.Range(1, cause == "four-bases" ? 4 : 1)
                .Select(n => (DescribeRelease(n, false, true), Source(n))).ToArray();
            if (cause == "too-large")
            {
                using (var data = File.OpenWrite(Path.Combine(Source(5), PilotInventory.DataFile)))
                    data.SetLength(PilotDeltaWorker.MaxBytes + 1L);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(PilotInventory.Describe(Root, Source(5), 5,
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));
                target = new(bytes, _key.SignData(bytes, HashAlgorithmName.SHA256), true,
                    PilotInventory.ComputeDigest(true, bytes), 5);
            }
            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Assert.Throws<InvalidDataException>(() => DeltaPackageBuilder.Create(Build, Packages, target, Source(5),
                earlier, cause == "wrong-key" ? other : _key));
            Assert.False(Directory.Exists(Packages));
        }
    }

    [DeltaTheory]
    [InlineData("normal")]
    [InlineData("fail")]
    public async Task ManagedTransactionDeltaReattachesLatestReceiptAfterSelection(string startup)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(delta: true);
        var profile = setup.Profiles.Single();
        await setup.SubmitAsync(profile);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(),
            setup.Ct, startupMode: startup);
        Assert.Equal(startup == "normal" ? PilotPhase.Stable : PilotPhase.RolledBack, result.Phase);
        Assert.Equal(startup == "normal" ? setup.Candidate.Digest : setup.Baseline.Digest, result.Selected.Digest);
        await setup.LaunchAsync(profile);
        await using var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, profile.Profile, setup.Ct);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(peer.Client, profile.Profile, 64, setup.Ct));
        profile.CheckHistory(1, 1);
        Assert.Equal(Hash(profile.Input("example.txt")), Hash(profile.Output("example.txt")));
    }

    [DeltaTheory(bridge: true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionDeltaBridgeReplaysOnceAndAcceptsNewWork(bool loseReply)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(count: 2, delta: true);
        var profile = setup.Profiles[0];
        await setup.SubmitAsync(profile);
        setup.PrepareLegacy(alternate: true);
        var approval = setup.ApproveBridge();
        // A second attached client must defer the entire installation.
        await using (var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, setup.Profiles[1].Profile, setup.Ct))
        {
            Assert.NotEqual(0, await setup.LaunchBridgeAsync(approval));
            Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
            Assert.All(setup.Supervisors, owner => Assert.False(owner.HasExited));
        }
        if (loseReply) Assert.Equal(73, await setup.LaunchBridgeAsync(approval, "Stable"));
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        var selected = setup.Install.Read();
        Assert.Equal(2, selected.Evidence.Length);
        Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(selected.Registration!.StartMenuShortcut));
        await setup.LaunchAsync(profile);
        await using var live = await PilotRuntime.ConnectAsync(setup.Build.Root, profile.Profile, setup.Ct);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(live.Client, profile.Profile, 64, setup.Ct));
        profile.CheckHistory(1, 1);
        var gate = await live.Client.GetLocalCopyAdmissionAsync(setup.Ct);
        if (gate.Frozen)
            await live.Client.SetLocalCopyAdmissionAsync(live.Epoch, Guid.NewGuid().ToString("N"),
                gate.Version, false, setup.Ct);
        var id = profile.Reserve("after.txt");
        var receipt = await profile.Submit(live.Client, id, "after.txt", setup.Ct);
        Assert.Equal("published", receipt.Reason);
        await LocalCopyReplay.CatchUpAsync(live.Client, profile.Profile, 64, setup.Ct);
        profile.CheckHistory(2, 2);
        Assert.Equal(Hash(profile.Input("after.txt")), Hash(profile.Output("after.txt")));
    }
}
