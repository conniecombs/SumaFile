using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class MsiTheoryAttribute : TheoryAttribute
{
    public MsiTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("SUMAFILE_MSI_PILOT") != "1")
            Skip = "Run test-engine-pilot.ps1 with -Msi for the disposable Windows Installer databases.";
    }
}

public sealed partial class LocalCopyPilotTests
{
    private sealed class MsiFixture : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal readonly string Root = Directory.CreateDirectory(Path.Combine(
            Directory.CreateTempSubdirectory("sf-msi-").FullName, "Custom SumaFile")).FullName;
        internal PilotMsiState State;
        internal PilotMsiManifest Manifest;
        internal PilotMsiOffer Offer;
        internal readonly PilotMsiUpdate Update;
        internal byte[] Content = [1, 2, 3, 4];
        internal int Calls;
        internal string Notes => Path.Combine(Root, "插件 data.txt");

        internal MsiFixture()
        {
            File.WriteAllText(Notes, "leave this alone");
            var old = new PilotMsiPackage(Guid.NewGuid(), PilotMsiUpdate.Upgrade, "0.8.6", "SumaFile",
                "SumaFile Team", true, true, ["MainFeature", "SevenZip", "Remote", "Git", "TextInspector",
                    "FileMix", "IntelligentAutoTagger"], new("DC3A2594-BB18-4FA4-87D6-2E500438BA5A"),
                new("9CC78BB1-0DA6-4717-8926-14E131ACA2CD"), Digest(Content));
            State = new(old, Root, ["TextInspector", "MainFeature", "Git"], true, true, true, false, 5);
            Manifest = new(PilotMsiUpdate.Target, 6, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), true,
                old.UpgradeCode, Guid.NewGuid(), "0.8.7", Content.Length, Digest(Content));
            Offer = Sign(Manifest);
            Update = Reopen();
        }

        internal PilotMsiUpdate Reopen() => new(Root, _key.ExportSubjectPublicKeyInfo(), () => State, () => Offer);

        private static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

        internal PilotMsiOffer Sign(PilotMsiManifest manifest)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            return new(bytes, _key.SignData(bytes, HashAlgorithmName.SHA256));
        }

        internal PilotMsiPackage LoadDatabases()
        {
            string PathFor(string version) => Path.Combine(
                Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!,
                "msi-source", $"SumaFile_{version}_x64-winui.msi");
            var old = PilotMsiDatabase.Read(PathFor("0.8.6"));
            var next = PilotMsiDatabase.Read(PathFor("0.8.7"));
            Assert.Equal("0.8.6", old.ProductVersion);
            Assert.Equal("0.8.7", next.ProductVersion);
            Assert.NotEqual(old.ProductCode, next.ProductCode);
            State = State with { Installed = old };
            Content = File.ReadAllBytes(PathFor("0.8.7"));
            Manifest = Manifest with { ProductCode = next.ProductCode, Sha256 = Digest(Content), Length = Content.Length };
            Offer = Sign(Manifest);
            return next;
        }

        internal Task<Stream> Download(string name, CancellationToken ct)
        {
            Assert.Equal("SumaFile_0.8.7_x64-winui.msi", name);
            ct.ThrowIfCancellationRequested();
            ++Calls;
            return Task.FromResult<Stream>(new MemoryStream(Content, writable: false));
        }

        public void Dispose() => _key.Dispose();
    }

    [Theory]
    [InlineData("held")]
    [InlineData("expired")]
    [InlineData("replay")]
    [InlineData("setup")]
    [InlineData("same-product")]
    [InlineData("wrong-family")]
    [InlineData("downgrade")]
    [InlineData("fourth-version-field")]
    [InlineData("oversized")]
    [InlineData("signature")]
    [InlineData("policy")]
    [InlineData("writers")]
    [InlineData("reboot")]
    [InlineData("ambiguous")]
    [InlineData("moved")]
    [InlineData("nsis-marker")]
    [InlineData("feature")]
    [InlineData("component")]
    public void ManagedTransactionMsiRejectsIneligibleOffersAndOwners(string fault)
    {
        using var f = new MsiFixture();
        var m = f.Manifest;
        var s = f.State;
        f.Offer = f.Sign(fault switch
        {
            "held" => m with { InstallReady = false },
            "expired" => m with { Expires = 1 },
            "replay" => m with { Sequence = 5 },
            "setup" => m with { Target = "winui-setup.exe" },
            "same-product" => m with { ProductCode = s.Installed.ProductCode },
            "wrong-family" => m with { UpgradeCode = new("8F3C1B6A-4D2E-4E91-9C77-2A6B5E1D0C44") },
            "downgrade" => m with { ProductVersion = "0.8.5" },
            "fourth-version-field" => m with { ProductVersion = "0.8.6.1" },
            "oversized" => m with { Length = 134217729 },
            _ => m,
        });
        if (fault == "signature") f.Offer.Signature[0] ^= 1;
        if (fault == "nsis-marker") File.WriteAllText(Path.Combine(f.Root, "uninstall.exe"), "foreign");
        f.State = fault switch
        {
            "policy" => s with { PolicyAllowsUpgrade = false },
            "writers" => s with { Quiescent = false },
            "reboot" => s with { RebootPending = true },
            "ambiguous" => s with { SinglePerUserOwner = false },
            "moved" => s with { InstallLocation = f.Root + " copy" },
            "feature" => s with { InstalledFeatures = ["MainFeature", "unknown"] },
            "component" => s with { Installed = s.Installed with { InstallDirComponent = Guid.NewGuid() } },
            _ => s,
        };
        Assert.Throws<InvalidDataException>(() => f.Update.Review());
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("extra")]
    [InlineData("corrupt")]
    [InlineData("wrong-consent")]
    public async Task ManagedTransactionMsiValidatesWholePayloadBeforeReadingIt(string fault)
    {
        using var f = new MsiFixture();
        var consent = f.Update.Review();
        if (fault == "wrong-consent") consent = consent with { Owner = "" };
        if (fault == "truncated") f.Content = f.Content[..^1];
        if (fault == "extra") f.Content = [.. f.Content, 0];
        if (fault == "corrupt") f.Content[0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            f.Update.ApplyAsync(consent, f.Download, _ => throw new InvalidOperationException()));
        Assert.Equal(fault == "wrong-consent" ? 0 : 1, f.Calls);
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }

    [MsiTheory]
    [InlineData("withdrawn")]
    [InlineData("features")]
    [InlineData("owner")]
    [InlineData("database")]
    [InlineData("active")]
    public async Task ManagedTransactionMsiChecksAgainAfterTransfer(string fault)
    {
        using var f = new MsiFixture();
        f.LoadDatabases();
        if (fault == "database") f.Offer = f.Sign(f.Manifest with { ProductCode = Guid.NewGuid() });
        var consent = f.Update.Review();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Update.ApplyAsync(consent, (name, ct) =>
        {
            if (fault == "withdrawn") f.Offer = f.Sign(f.Manifest with { InstallReady = false });
            if (fault == "features") f.State.InstalledFeatures[0] = "Remote";
            if (fault == "owner") f.State = f.State with { SinglePerUserOwner = false };
            if (fault == "active") f.State = f.State with { Quiescent = false };
            return f.Download(name, ct);
        }, _ => throw new InvalidOperationException()));
        Assert.Equal(1, f.Calls);
    }

    [MsiTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionMsiRechecksAnInterruptedHandoff(bool lostReply)
    {
        using var f = new MsiFixture();
        f.LoadDatabases();
        var consent = f.Update.Review();
        using var cancelled = new CancellationTokenSource();
        if (lostReply)
        {
            await Assert.ThrowsAsync<IOException>(() => f.Update.ApplyAsync(consent, f.Download,
                _ => throw new IOException("Installer result unavailable.")));
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Reopen().ApplyAsync(consent, f.Download,
                _ => throw new InvalidOperationException()));
            Assert.Equal(1, f.Calls);
        }
        else
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Update.ApplyAsync(consent, f.Download,
                _ => throw new InvalidOperationException(), cancelled.Token));
            Assert.Equal(0, f.Calls);
        }
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }

    [MsiTheory]
    [InlineData("reboot")]
    [InlineData("lost-reply")]
    [InlineData("wrong-features")]
    [InlineData("corrupt-claim")]
    public async Task ManagedTransactionMsiReconcilesTheRegisteredResultWithoutRepeatingSetup(string scenario)
    {
        using var f = new MsiFixture();
        var target = f.LoadDatabases();
        var consent = f.Update.Review();
        if (scenario == "lost-reply")
            await Assert.ThrowsAsync<IOException>(() => f.Update.ApplyAsync(consent, f.Download,
                _ => throw new IOException("Lost result.")));
        else
            Assert.Equal(PilotMsiOutcome.RestartRequired,
                (await f.Update.ApplyAsync(consent, f.Download, _ => 3010)).Outcome);

        Assert.Equal(PilotMsiOutcome.ReviewRequired, f.Reopen().Reconcile(consent));
        f.State = f.State with { Installed = target, RebootPending = true };
        Assert.Equal(PilotMsiOutcome.ReviewRequired, f.Reopen().Reconcile(consent));
        f.State = f.State with { RebootPending = false };
        if (scenario == "wrong-features") f.State = f.State with { InstalledFeatures = ["MainFeature"] };
        if (scenario == "corrupt-claim")
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(f.Root)!, "msi-handoff.pending"), "changed");
        var expected = scenario is "reboot" or "lost-reply" ? PilotMsiOutcome.Verified : PilotMsiOutcome.ReviewRequired;
        Assert.Equal(expected, f.Reopen().Reconcile(consent));
        Assert.Equal(PilotMsiOutcome.ReviewRequired, f.Reopen().Reconcile(consent with { Bytes = 1 }));
        Assert.Equal(1, f.Calls);
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
    }

    [MsiTheory]
    [InlineData(0, "Verified")]
    [InlineData(0, "ReviewRequired")]
    [InlineData(1641, "RestartRequired")]
    [InlineData(3010, "RestartRequired")]
    [InlineData(1602, "Cancelled")]
    [InlineData(1618, "Busy")]
    [InlineData(1625, "PolicyDenied")]
    [InlineData(1603, "Failed")]
    public async Task ManagedTransactionMsiReportsInstallerOutcomeWithoutPatchingFiles(int code, string expected)
    {
        using var f = new MsiFixture();
        var target = f.LoadDatabases();
        var consent = f.Update.Review();
        var launches = 0;
        var result = await f.Update.ApplyAsync(consent, f.Download, request =>
        {
            ++launches;
            Assert.Equal(f.Root, request.ExpectedLocation);
            Assert.Equal(f.State.Installed.ProductCode, request.InstalledProduct);
            Assert.Equal(target.ProductCode, request.TargetProduct);
            Assert.Equal(new[] { "Git", "MainFeature", "TextInspector" }, request.ExpectedFeatures);
            Assert.Equal(consent.FileName, Path.GetFileName(request.PackagePath));
            Assert.False(SyncPaths.Under(request.PackagePath, f.Root));
            Assert.Equal(f.Content, File.ReadAllBytes(request.PackagePath));
            Assert.Throws<IOException>(() => File.WriteAllText(request.PackagePath, "changed"));
            // Simulate Windows Installer's registration result. No installation is run.
            if (code == 0) f.State = f.State with { Installed = target,
                InstalledFeatures = expected == "Verified" ? f.State.InstalledFeatures : ["MainFeature"] };
            return code;
        });
        Assert.Equal(code, result.InstallerCode);
        Assert.Equal(expected, result.Outcome.ToString());
        Assert.Equal("leave this alone", File.ReadAllText(f.Notes));
        Assert.Single(Directory.EnumerateFileSystemEntries(f.Root));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            f.Update.ApplyAsync(consent, f.Download, _ => ++launches));
        Assert.Equal(1, launches);
        Assert.Equal(1, f.Calls);
    }
}
