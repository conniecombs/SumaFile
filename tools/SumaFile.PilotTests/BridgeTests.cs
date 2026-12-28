using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class BridgeTheoryAttribute : TheoryAttribute
{
    public BridgeTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("SUMAFILE_BRIDGE_PILOT") != "1")
            Skip = "Run the local engine pilot with -Bridge to build the isolated NSIS adapter.";
    }
}

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal string Legacy => PilotBridge.LegacyRoot(Root);
        internal string Registry => Path.Combine(Path.GetDirectoryName(Legacy)!, PilotBridge.Registration);
        internal string BridgeRequest => Path.Combine(Root, PilotBridge.Request);
        internal byte[] AdapterSignature { get; private set; } = [];

        private PilotRelease StageChangedFiles()
        {
            var source = Path.Combine(Build.Root, "trial-source");
            var metadata = PilotInventory.Describe(Root, source, 2, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            var previous = JsonSerializer.Deserialize<PilotInventoryManifest>(Baseline.Manifest)!;
            var changes = Directory.CreateDirectory(Path.Combine(Root, "changes")).FullName;
            foreach (var entry in metadata.Files.Except(previous.Files))
                File.Copy(Path.Combine(source, entry.Path), Path.Combine(changes, entry.Path));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(metadata);
            var signature = _key.SignData(bytes, HashAlgorithmName.SHA256);
            using var staged = PilotInventory.StageIncremental(Root, changes, bytes, signature,
                _key.ExportSubjectPublicKeyInfo(), Baseline.Sequence, true, Baseline, source);
            Assert.False(staged.FellBack);
            Assert.True(staged.ReusedBytes > 0 && staged.PayloadBytes > 0);
            Assert.Equal(metadata.Files.Sum(x => x.Length), staged.ReusedBytes + staged.PayloadBytes);
            return new(bytes, signature, staged.IncludeData, staged.Digest, staged.Sequence);
        }

        internal PilotLegacyRegistration PrepareLegacy(string version = "0.8.5", bool alternate = false)
        {
            var choices = alternate ? new PilotSetupChoices(1, 0, 1, 0, 1) : new PilotSetupChoices(0, 1, 0, 1, 0);
            var registration = new PilotLegacyRegistration(Legacy, version, Path.Combine(Legacy, "SumaFile.exe"),
                "\"" + Path.Combine(Legacy, "uninstall.exe") + "\"", null, choices, HasUserPluginData: alternate);
            foreach (var name in PilotBridge.Files(registration))
            {
                var path = Path.Combine(Legacy, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // These inert bytes are never executed or uninstalled.
                File.WriteAllText(path, version + "/" + name);
            }
            RegisterSource(registration);
            return registration;
        }

        private void RegisterSource(PilotLegacyRegistration registration)
        {
            File.WriteAllBytes(Registry, JsonSerializer.SerializeToUtf8Bytes(registration));
            using var adapter = File.OpenRead(Path.Combine(Build.Root, PilotBridge.Executable));
            AdapterSignature = _key.SignData(adapter, HashAlgorithmName.SHA256);
        }

        internal PilotConsent ApproveBridge()
        {
            using var bridge = new PilotBridge(Build, Root, Candidate.Digest, Install.Read().Publisher);
            var signature = Convert.ToHexString(_key.SignData(bridge.Statement, HashAlgorithmName.SHA256));
            return Install.Consent(Candidate, DateTimeOffset.UtcNow.AddMinutes(2), signature);
        }

        internal async Task<int> LaunchBridgeAsync(PilotConsent approval, string? interrupt = null, string? args = null,
            string? waitProbe = null)
        {
            using var pin = PilotBridge.PinAdapter(Build, AdapterSignature, Install.Read().Publisher);
            File.WriteAllBytes(BridgeRequest, JsonSerializer.SerializeToUtf8Bytes(new
            {
                Root, Consent = approval, Target = Candidate, InterruptAfter = interrupt,
            }));
            var start = new ProcessStartInfo(Path.Combine(Build.Root, PilotBridge.Executable))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Build.Root,
                Arguments = args ?? "/S /D=" + Legacy,
            };
            start.Environment["SUMAFILE_BRIDGE_TEST_ROOT"] = Legacy;
            start.Environment["SUMAFILE_BRIDGE_WAIT_PROBE"] = waitProbe;
            using var process = Process.Start(start)!;
            Job.Assign(process);
            await process.WaitForExitAsync(Ct);
            return process.ExitCode;
        }

        internal async Task<string> ResolveAsync(PilotShortcut shortcut, int expectedExit = 0)
        {
            Assert.Equal(PilotBridge.Shortcut(Build, Root), shortcut);
            var start = new ProcessStartInfo(shortcut.Application)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Build.Root,
                ArgumentList = { shortcut.Command, shortcut.Install }, RedirectStandardOutput = true,
            };
            using var resolver = Process.Start(start)!;
            Job.Assign(resolver);
            await resolver.WaitForExitAsync(Ct);
            Assert.Equal(expectedExit, resolver.ExitCode);
            return (await resolver.StandardOutput.ReadToEndAsync(Ct)).Trim();
        }
    }

    [BridgeTheory]
    [InlineData("0.8.0", false)]
    [InlineData("0.8.2", false)]
    [InlineData("0.8.5", true)]
    public async Task ManagedTransactionBridgePreservesChoicesAndLatestReceipt(string version, bool alternate)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(incremental: true);
        var f = setup.Profiles.Single();
        await setup.SubmitAsync(f);
        var registration = setup.PrepareLegacy(version, alternate);
        var priorFiles = PilotBridge.Files(registration).ToDictionary(name => name, name => Hash(Path.Combine(setup.Legacy, name)));
        var userData = Path.Combine(f.Profile, "plugins-data");
        Directory.CreateDirectory(userData);
        var note = Path.Combine(userData, "keep.txt");
        File.WriteAllText(note, "user data");
        var approval = setup.ApproveBridge();
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        var selected = setup.Install.Read();
        Assert.Equal(PilotPhase.Stable, selected.Phase);
        Assert.Equal(setup.Candidate.Digest, selected.Selected.Digest);
        var installed = Assert.IsType<PilotManagedRegistration>(selected.Registration);
        Assert.Equal(registration, installed.Original);
        Assert.Equal(selected.Selected.Digest, await setup.ResolveAsync(installed.DesktopShortcut));
        Assert.Equal(installed.DesktopShortcut, installed.StartMenuShortcut);
        foreach (var (name, hash) in priorFiles) Assert.Equal(hash, Hash(Path.Combine(setup.Legacy, name)));
        Assert.Equal("user data", File.ReadAllText(note));
        Assert.Equal(2, selected.Evidence.Single().ReceiptWatermark);
        Assert.Equal(Hash(f.Input("example.txt")), Hash(f.Output("example.txt")));
        Assert.Equal(version + "/uninstall.exe", File.ReadAllText(Path.Combine(setup.Legacy, "uninstall.exe")));
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(selected.Revision, setup.Install.Read().Revision);
        await setup.LaunchAsync(f);
        await using var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(peer.Client, f.Profile, 64, setup.Ct));
        f.CheckHistory(1, 1);
    }

    [BridgeTheory]
    [InlineData("MSI")]
    [InlineData("portable")]
    [InlineData("other-root")]
    [InlineData("other-version")]
    [InlineData("choice")]
    [InlineData("missing-choices")]
    [InlineData("invalid-flag")]
    [InlineData("bundle")]
    [InlineData("foreign")]
    [InlineData("occupied")]
    [InlineData("missing-approval")]
    [InlineData("signature")]
    [InlineData("bad-switch")]
    [InlineData("copied")]
    public async Task ManagedTransactionBridgeRefusesBeforeFreezeOrReplacement(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var originalRegistration = setup.PrepareLegacy();
        var registration = originalRegistration;
        var approval = setup.ApproveBridge();
        var app = Path.Combine(setup.Legacy, "SumaFile.exe");
        var original = Hash(app);
        string? args = null;
        switch (fault)
        {
            case "MSI": registration = registration with { MsiInstallDir = setup.Legacy + "\\" }; break;
            case "portable": File.Delete(setup.Registry); break;
            case "other-root": registration = registration with { InstallLocation = setup.Root }; break;
            case "other-version": registration = registration with { DisplayVersion = "1.0.0" }; break;
            case "choice": registration = registration with { Choices = registration.Choices with { PluginGit = 1 } }; break;
            case "missing-choices": registration = registration with { Choices = null! }; break;
            case "invalid-flag": registration = registration with { Choices = registration.Choices with { PluginGit = 2 } }; break;
            case "bundle": File.WriteAllText(Directory.EnumerateFiles(setup.Legacy, "plugin.json",
                SearchOption.AllDirectories).First(), "substituted"); break;
            case "foreign": File.WriteAllText(Path.Combine(setup.Legacy, "notes.txt"), "keep"); break;
            case "missing-approval": approval = setup.Request(); break;
            case "signature": setup.AdapterSignature[0] ^= 1; break;
            case "bad-switch": args = "/S /D=\"" + setup.Legacy + "\""; break;
            case "copied":
                Directory.Move(setup.Legacy, setup.Legacy + "-original");
                setup.PrepareLegacy();
                break;
        }
        // Rewriting an unchanged registration would invalidate its signed
        // revision and mask failures in the other ownership checks.
        if (registration != originalRegistration)
            File.WriteAllBytes(setup.Registry, JsonSerializer.SerializeToUtf8Bytes(registration));
        if (fault == "signature")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => setup.LaunchBridgeAsync(approval));
            Assert.False(File.Exists(setup.BridgeRequest));
        }
        else
        {
            using var lease = fault == "occupied" ? File.OpenRead(app) : null;
            Assert.NotEqual(0, await setup.LaunchBridgeAsync(approval, args: args));
        }
        Assert.Equal(original, Hash(app));
        var state = setup.Install.Read();
        Assert.Equal(1, state.Revision);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.True(state.AllowsLaunch);
        Assert.Null(state.Registration);
        Assert.False(setup.Supervisors.Single().HasExited);
    }

    [BridgeTheory]
    [InlineData("Quiescing", false)]
    [InlineData("Draining", false)]
    [InlineData("Ready", false)]
    [InlineData("Trial", false)]
    [InlineData("Committed", false)]
    [InlineData("Committed", true)]
    [InlineData("RollingBack", false)]
    [InlineData("RollingBack", true)]
    [InlineData("Stable", false)]
    public async Task ManagedTransactionBridgeRestartsWithOneRegistration(string phase, bool damage)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(incremental: true);
        var source = setup.PrepareLegacy();
        var approval = setup.ApproveBridge();
        Assert.Equal(73, await setup.LaunchBridgeAsync(approval, phase));
        if (damage) File.WriteAllText(Path.Combine(setup.Legacy, "SumaFile.exe"), "changed");
        var before = setup.Install.Read();
        Assert.Equal(phase, before.Phase.ToString());
        Assert.Equal(phase == "Stable", before.AllowsLaunch);
        Assert.Equal(phase == "Stable", before.Registration is not null);
        if (phase != "Stable")
            Assert.Empty(await setup.ResolveAsync(PilotBridge.Shortcut(setup.Build, setup.Root), expectedExit: 3));
        var recovered = await setup.Install.RecoverAsync(setup.Build);
        var settled = setup.SelectionBytes();
        var again = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(settled, setup.SelectionBytes());
        Assert.Equal(recovered.Phase, again.Phase);
        Assert.Equal(recovered.Revision, again.Revision);
        Assert.Equal(recovered.Registration, again.Registration);
        Assert.Equal(phase == "Stable" ? source : null, again.Registration?.Original);
        Assert.Equal(!damage, again.AllowsLaunch);
        Assert.Equal(damage ? PilotPhase.Rescue : phase switch
        {
            "Quiescing" or "Draining" => PilotPhase.Deferred,
            "Ready" or "Trial" or "Committed" or "RollingBack" => PilotPhase.RolledBack,
            _ => PilotPhase.Stable,
        }, again.Phase);
        if (!damage)
            Assert.Equal(phase == "Stable" ? setup.Candidate.Digest : setup.Baseline.Digest, again.Selected.Digest);
        Assert.Equal(phase is "Committed" or "RollingBack" or "Stable" ? 2 : 1, again.SequenceFloor);
        if (phase == "Stable")
            Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(again.Registration!.DesktopShortcut));
        else
            Assert.Empty(await setup.ResolveAsync(PilotBridge.Shortcut(setup.Build, setup.Root), expectedExit: 3));
    }
}
