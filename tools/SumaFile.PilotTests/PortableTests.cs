using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static string PortableLocation()
    {
        var parent = Directory.CreateTempSubdirectory("sf-portable-");
        var location = parent.CreateSubdirectory("My files Ω").FullName;
        File.WriteAllText(Path.Combine(location, "notes.txt"), "unrelated");
        File.WriteAllText(Path.Combine(location, "SumaFile.exe"), "existing manual ZIP");
        return location;
    }

    private static void AssertPortableNeighbors(string location)
    {
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(location, "notes.txt")));
        Assert.Equal("existing manual ZIP", File.ReadAllText(Path.Combine(location, "SumaFile.exe")));
    }

    private sealed partial class ManagedSetup
    {
        internal PilotPortable EnrollPortable(bool optIn = true) => PilotPortable.Enroll(
            Path.GetDirectoryName(Root)!, optIn, Publisher, data => _key.SignData(data, HashAlgorithmName.SHA256));

        internal async Task StartPortableAsync(int count = 1, bool hybrid = false, bool launch = true)
        {
            using var owner = EnrollPortable();
            if (hybrid)
            {
                _packageWorkspace = Directory.CreateTempSubdirectory("sf-package-").FullName;
                StageHybrid();
            }
            else
            {
                Baseline = Stage(1);
                Candidate = Stage(2);
            }
            for (var i = 0; i < count; i++)
                Profiles.Add(await FrozenAdapterAsync(Ct, Path.Combine(Root, "profiles"), managed: true));
            Install.Initialize(Build, Baseline, Publisher, owner);
            Assert.Equal(owner.Digest, Install.Read().PortableDigest);
            if (launch)
                foreach (var profile in Profiles) await LaunchAsync(profile);
        }
    }

    [Fact]
    public void ManagedTransactionPortableRequiresOptInAndNeverAdoptsAnExistingFolder()
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        Assert.Throws<InvalidDataException>(() => setup.EnrollPortable(optIn: false));
        Assert.False(Directory.Exists(setup.Root));
        Directory.CreateDirectory(setup.Root);
        Assert.Throws<IOException>(() => setup.EnrollPortable());
        var foreign = Path.Combine(setup.Root, "user.txt");
        File.WriteAllText(foreign, "keep");
        Assert.Throws<IOException>(() => setup.EnrollPortable());
        Assert.Equal("keep", File.ReadAllText(foreign));
        Assert.Single(Directory.EnumerateFileSystemEntries(setup.Root));
        AssertPortableNeighbors(location);
    }

    [Fact]
    public void ManagedTransactionPortableRejectsRedirectsReadOnlyAndInstallerOverlap()
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        Assert.Throws<InvalidDataException>(() => PilotPortable.RequireSeparate(location, location + "\\"));
        Assert.Throws<InvalidDataException>(() => PilotPortable.RequireSeparate(location, setup.Root));
        Assert.Throws<InvalidDataException>(() => PilotPortable.RequireSeparate(location, Path.GetDirectoryName(location)!));
        PilotPortable.RequireSeparate(location, location + "-neighbor");
        foreach (var path in new[] { @"\\server\share\test", @"\\?\C:\test", "C:relative", "relative", location + @"\..\other" })
        {
            Assert.Throws<InvalidDataException>(() => PilotPortable.Enroll(path, true, setup.Publisher, _ => []));
            Assert.Throws<InvalidDataException>(() => PilotPortable.RequireSeparate(location, path));
        }
        var attributes = File.GetAttributes(location);
        File.SetAttributes(location, attributes | FileAttributes.ReadOnly);
        try { Assert.Throws<InvalidDataException>(() => setup.EnrollPortable()); }
        finally { File.SetAttributes(location, attributes); }
        Assert.False(Directory.Exists(setup.Root));
        AssertPortableNeighbors(location);
    }

    [Fact]
    public void ManagedTransactionPortableRejectsBadSignaturesAndPinsTheMarkerAndParents()
    {
        var bad = PortableLocation();
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        Assert.Throws<InvalidDataException>(() => PilotPortable.Enroll(bad, true, setup.Publisher, _ => new byte[64]));
        Assert.Throws<IOException>(() => PilotPortable.Enroll(bad, true, setup.Publisher, _ => []));
        using var owner = setup.EnrollPortable();
        Assert.Throws<IOException>(() => File.WriteAllText(Path.Combine(owner.Root, PilotPortable.Marker), "altered"));
        Assert.Throws<IOException>(() => Directory.Move(location, location + "-moved"));
        using var foreign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => owner.Revalidate(owner.Root, foreign.ExportSubjectPublicKeyInfo()));
        owner.Revalidate(owner.Root, setup.Publisher);
        AssertPortableNeighbors(location);
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("tampered")]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("wrong-type")]
    public async Task ManagedTransactionPortableRefusesAnUntrustedRootWithoutTouchingData(string change)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync(launch: false);
        var marker = Path.Combine(setup.Root, PilotPortable.Marker);
        var selected = Path.Combine(setup.Root, "selection.bin");
        var original = Hash(selected);
        var other = Path.Combine(location, "saved-marker");
        if (change is "copied" or "missing") File.Move(marker, other);
        if (change == "copied") File.Copy(other, marker);
        if (change == "tampered") File.WriteAllText(marker, "invalid");
        if (change == "foreign") File.WriteAllText(Path.Combine(setup.Root, "uninstall.exe"), "unrelated");
        if (change == "wrong-type") Directory.CreateDirectory(Path.Combine(setup.Root, "drain.lock"));
        var error = Record.Exception(() => setup.Install.Read());
        Assert.True(error is IOException or InvalidDataException, error?.ToString());
        var failure = Record.Exception(() => PilotInstallation.Enter(setup.Profiles.Single().Profile));
        Assert.True(failure is IOException or InvalidDataException, failure?.ToString());
        Assert.Equal(original, Hash(selected));
        if (change == "foreign") Assert.Equal("unrelated", File.ReadAllText(Path.Combine(setup.Root, "uninstall.exe")));
        AssertPortableNeighbors(location);
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Committed")]
    public async Task ManagedTransactionPortableRequiresOriginalVolumeAndPathAfterInterruption(string phase)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync();
        await setup.SubmitAsync(setup.Profiles.Single());
        await InterruptAsync(setup, setup.Request(), phase);
        var install = setup.Install;
        Assert.False(install.Read().AllowsLaunch);
        // Simulate disappearance by taking the now-idle disposable folder out
        // of the original namespace. This is not a hardware-removal test.
        var offline = location + "-offline";
        Directory.Move(location, offline);
        Assert.Throws<IOException>(() => install.Read());
        Assert.False(Directory.Exists(location));
        var relocated = new PilotInstallation(Path.Combine(offline, "pilot-install"));
        Assert.Throws<CryptographicException>(() => relocated.Read());
        AssertPortableNeighbors(offline);
        Directory.Move(offline, location);
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.RolledBack, state.Phase);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.NotNull(state.PortableDigest);
        Assert.Equal(2, state.Evidence.Single().ReceiptWatermark);
        AssertPortableNeighbors(location);
    }

    [DeltaTheory]
    [InlineData("normal")]
    [InlineData("fail")]
    public async Task ManagedTransactionPortableDefersForAnotherWriterAndKeepsTheLatestProfile(string startup)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync(count: 2, hybrid: true);
        var profile = setup.Profiles[0];
        await setup.SubmitAsync(profile);
        var request = setup.Request();
        await using (var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, setup.Profiles[1].Profile, setup.Ct))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                setup.Install.ActivateAsync(setup.Build, setup.Candidate, request, setup.Ct));
            Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
            Assert.All(setup.Supervisors, owner => Assert.False(owner.HasExited));
        }
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, request, setup.Ct, startupMode: startup);
        Assert.Equal(startup == "normal" ? PilotPhase.Stable : PilotPhase.RolledBack, state.Phase);
        Assert.Equal(startup == "normal" ? setup.Candidate.Digest : setup.Baseline.Digest, state.Selected.Digest);
        Assert.NotNull(state.PortableDigest);
        Assert.Null(state.Registration);
        Assert.Equal(2, state.Evidence.Length);
        await setup.LaunchAsync(profile);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, profile.Profile, setup.Ct);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(session.Client, profile.Profile, 64, setup.Ct));
        profile.CheckHistory(1, 1);
        AssertPortableNeighbors(location);
    }
}
