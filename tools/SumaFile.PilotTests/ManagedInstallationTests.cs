using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal readonly PilotGeneration Build = new(Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!);
        internal readonly JobObject Job = JobObject.CreateKillOnCloseOnly();
        internal readonly CancellationTokenSource Deadline = new(TimeSpan.FromSeconds(55));
        internal readonly List<Process> Supervisors = [];
        internal readonly List<ProfileFixture> Profiles = [];
        internal readonly string Root;
        internal ManagedSetup(string? portableRoot = null) =>
            Root = portableRoot ?? Directory.CreateDirectory(Path.Combine(
                Directory.CreateTempSubdirectory("sf-managed-").FullName, "pilot-install")).FullName;
        internal PilotInstallation Install => new(Root);
        internal CancellationToken Ct => Deadline.Token;
        internal PilotRelease Baseline { get; private set; } = null!;
        internal PilotRelease Candidate { get; private set; } = null!;
        internal PilotConsent Request() => Install.Consent(Candidate, DateTimeOffset.UtcNow.AddMinutes(2));

        internal Guid Held { get; private set; }

        internal async Task StartAsync(int count = 1, bool hold = false, bool incremental = false, bool delta = false,
            Func<ProfileFixture, Task>? beforeLaunch = null)
        {
            await EnrollAsync(count, incremental, delta);
            if (beforeLaunch is not null) await beforeLaunch(Profiles.Single());
            if (hold) Held = Profiles.Single().Reserve("active.txt");
            foreach (var f in Profiles) await LaunchAsync(f, hold ? Held.ToString("N") : null);
        }

        internal async Task EnrollAsync(int count = 1, bool incremental = false, bool delta = false)
        {
            if (delta) StageHybrid();
            else
            {
                Baseline = Stage(1);
                Candidate = incremental ? StageChangedFiles() : Stage(2);
            }
            await EnrollProfilesAsync(count);
        }

        private async Task EnrollProfilesAsync(int count)
        {
            for (int i = 0; i < count; i++)
                Profiles.Add(await FrozenAdapterAsync(Ct, Path.Combine(Root, "profiles"), managed: true));
            Install.Initialize(Build, Baseline, _key.ExportSubjectPublicKeyInfo());
        }

        internal PilotRelease Stage(long sequence)
        {
            var source = Path.Combine(Build.Root, sequence == 1 ? "trial-baseline" : "trial-source");
            if (MissingReader is { } missing && sequence == missing.Sequence)
                source = LegacyReaderSource(source, missing.Reader);
            return StageSource(source, sequence, includeData: sequence != 1);
        }

        private PilotRelease StageSource(string source, long sequence, bool includeData)
        {
            var manifest = PilotInventory.Describe(Root, source, sequence, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            var signature = _key.SignData(bytes, HashAlgorithmName.SHA256);
            using var staged = PilotInventory.Stage(Root, source, bytes, signature,
                _key.ExportSubjectPublicKeyInfo(), sequence - 1, includeData);
            return new(bytes, signature, staged.IncludeData, staged.Digest, staged.Sequence);
        }

        internal async Task LaunchAsync(ProfileFixture profile, string? hold = null)
        {
            var supervisor = await PilotRuntime.StartAsync(Build.Root, profile.Profile, Ct, Job, hold);
            Supervisors.Add(supervisor);
            await PilotRuntime.WaitForSupervisorAsync(Build.Root, profile.Profile, supervisor, Ct);
        }

        internal async Task SubmitAsync(ProfileFixture f)
        {
            await using var session = await PilotRuntime.ConnectAsync(Build.Root, f.Profile, Ct);
            var before = await session.Client.GetLocalCopyAdmissionAsync(Ct);
            await session.Client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
                before.Version, false, Ct);
            var id = f.Reserve("example.txt");
            Assert.Equal("published", (await f.Submit(session.Client, id, "example.txt", Ct)).Reason);
        }

        public void Dispose()
        {
            Job.Dispose();
            foreach (var supervisor in Supervisors) supervisor.Dispose();
            Build.Dispose();
            Deadline.Dispose();
            _key.Dispose();
        }
    }

    private static async Task PauseManagedCopyAsync(ManagedSetup setup)
    {
        await setup.StartAsync(hold: true);
        var f = setup.Profiles.Single();
        var ct = setup.Ct;
        var op = setup.Held.ToString("N");
        var ready = Path.Combine(f.Profile, "acceptance.ready");
        Task pending;
        await using (var first = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var original = await first.Client.GetLocalCopyAdmissionAsync(ct);
            await first.Client.SetLocalCopyAdmissionAsync(first.Epoch, Guid.NewGuid().ToString("N"),
                original.Version, false, ct);
            pending = f.Submit(first.Client, setup.Held, "active.txt", ct);
            while (!File.Exists(ready) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        await using (var control = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            await control.Client.SetLocalCopyPauseAsync(control.Epoch, op, Guid.NewGuid().ToString("N"), 0, true, ct);
            File.Delete(ready);
            while (!(await control.Client.GetLocalCopyPauseAsync(control.Epoch, op, ct)).Paused) await Task.Delay(10, ct);
        }
    }

    [Theory]
    [InlineData("defer")]
    [InlineData("resume")]
    [InlineData("cancel")]
    public async Task ManagedTransactionControlsOnlyTheCapturedParkedCopy(string result)
    {
        using var setup = new ManagedSetup();
        await PauseManagedCopyAsync(setup);
        var f = setup.Profiles.Single();
        var ct = setup.Ct;
        var op = setup.Held.ToString("N");
        var request = setup.Request();
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = setup.Install.ActivateAsync(setup.Build, setup.Candidate, request, ct,
            cut: phase => { if (phase == PilotPhase.Draining) draining.TrySetResult(); });
        if (await Task.WhenAny(draining.Task, update) != draining.Task)
            Assert.Fail("Skipped drain: " + (await update).Result);
        var member = PilotEndpoint.Identity(f.Profile);
        var captured = (await setup.Install.ControlAsync(setup.Build, request, member, setup.Held,
            PilotDrainAction.Status, Guid.Empty, 0, ct)).Observed;
        Assert.True(captured.Paused);
        using (FileRevision.AcquirePilotTransitionLock(setup.Root, "drain.lock"))
            await Assert.ThrowsAsync<IOException>(() => setup.Install.ControlAsync(setup.Build,
                request, member, setup.Held, PilotDrainAction.Cancel, Guid.NewGuid(), captured.Version, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Install.ControlAsync(setup.Build,
            request, member, Guid.NewGuid(), PilotDrainAction.Cancel, Guid.NewGuid(), captured.Version, ct));
        Assert.Throws<IOException>(() => f.Reserve("blocked.txt"));
        if (result != "defer")
        {
            var reply = await setup.Install.ControlAsync(setup.Build, request, member, setup.Held,
                result == "resume" ? PilotDrainAction.Resume : PilotDrainAction.Cancel,
                Guid.NewGuid(), captured.Version, ct);
            Assert.Equal(result == "cancel", reply.CancellationAccepted);
            var completed = await update;
            Assert.True(completed.Phase == PilotPhase.Stable, completed.Result);
            Assert.Equal(1, completed.Evidence.Single().FrozenThrough);
            Assert.Equal(2, completed.Evidence.Single().ReceiptWatermark);
            Assert.Equal(result == "resume", File.Exists(f.Output("active.txt")));
            return;
        }
        var outcome = await update;
        Assert.Equal(PilotPhase.Deferred, outcome.Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Install.ControlAsync(setup.Build,
            request, member, setup.Held, PilotDrainAction.Resume, Guid.NewGuid(), captured.Version, ct));
        Assert.False(File.Exists(f.Output("active.txt")));
        await using var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        Assert.False((await peer.Client.GetLocalCopyAdmissionAsync(ct)).Frozen);
        Assert.True((await peer.Client.GetLocalCopyPauseAsync(peer.Epoch, op, ct)).Paused);
        await peer.Client.SetLocalCopyPauseAsync(peer.Epoch, op, Guid.NewGuid().ToString("N"), 1, false, ct);
        while ((await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, setup.Held, ct)).Receipt is null)
            await Task.Delay(10, ct);
        Assert.Equal(Hash(f.Input("active.txt")), Hash(f.Output("active.txt")));
    }

    [Theory]
    [InlineData("predecessor")]
    [InlineData("membership")]
    [InlineData("profile")]
    public async Task ManagedTransactionRefusesRollbackIfAnyEvidenceChanged(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = setup.Profiles.Single();
        await setup.SubmitAsync(f);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var damaged = fault switch
        {
            "predecessor" => Path.Combine(setup.Root, "generations", setup.Baseline.Digest, "SumaFile.PilotTrial.dll"),
            "membership" => Path.Combine(f.Profile, "pilot-member.bin"),
            _ => Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName),
        };
        File.WriteAllText(damaged, "newer or invalid bytes");
        var result = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, result.Phase);
        Assert.False(result.AllowsLaunch);
        Assert.Equal("newer or invalid bytes", File.ReadAllText(damaged));
        Assert.Equal(Hash(f.Input("example.txt")), Hash(f.Output("example.txt")));
        var refusal = Record.Exception(() => { using var access = PilotInstallation.Enter(f.Profile); });
        Assert.True(refusal is IOException or InvalidDataException);
    }

    [Fact]
    public async Task ManagedTransactionRejectsSwappedTicketContents()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = setup.Profiles.Single();
        await setup.SubmitAsync(f);
        await using (var peer = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct))
        {
            var id = f.Reserve("second.txt");
            Assert.Equal("published", (await f.Submit(peer.Client, id, "second.txt", setup.Ct)).Reason);
        }
        var files = Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue");
        Assert.Equal(2, files.Length);
        var first = File.ReadAllBytes(files[0]);
        File.WriteAllBytes(files[0], File.ReadAllBytes(files[1]));
        File.WriteAllBytes(files[1], first);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.NotEqual(PilotPhase.Stable, result.Phase);
        Assert.Equal(setup.Baseline.Digest, result.Selected.Digest);
        Assert.False(result.Evidence.Single().Exited);
    }

    [Fact]
    public async Task ManagedTransactionPersistsOnlyTheSignedBytesItVerified()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var consent = setup.Request();
        var supplied = setup.Candidate.Snapshot();
        var outcome = await setup.Install.ActivateAsync(setup.Build, supplied, consent, setup.Ct, cut: phase =>
        {
            if (phase != PilotPhase.Trial) return;
            supplied.Signature[0] ^= 1;
            supplied.Manifest[0] ^= 1;
        });
        Assert.Equal(PilotPhase.Stable, outcome.Phase);
        var saved = setup.Install.Read();
        Assert.Equal(setup.Candidate.Manifest, saved.Selected.Manifest);
        Assert.Equal(setup.Candidate.Signature, saved.Selected.Signature);
        await setup.LaunchAsync(setup.Profiles.Single());
    }

    [Fact]
    public async Task ManagedTransactionStopsEveryOwnerAndChecksLatestUnacknowledgedWork()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync(2);
        var f = setup.Profiles[0];
        await setup.SubmitAsync(f);
        var consent = setup.Request();
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, consent, setup.Ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Predecessor?.Digest);
        Assert.Equal(setup.Candidate.Digest, state.Selected.Digest);
        var prior = Path.Combine(setup.Root, "generations", setup.Baseline.Digest);
        var current = Path.Combine(setup.Root, "generations", state.Selected.Digest);
        Assert.NotEqual(Hash(Path.Combine(prior, "SumaFile.PilotTrial.dll")), Hash(Path.Combine(current, "SumaFile.PilotTrial.dll")));
        Assert.False(File.Exists(Path.Combine(prior, PilotInventory.DataFile)));
        Assert.True(File.Exists(Path.Combine(current, PilotInventory.DataFile)));
        Assert.Equal(2, state.SequenceFloor);
        Assert.Equal(2, state.Evidence.Length);
        Assert.All(state.Evidence, owner =>
        {
            Assert.True(owner.Exited && owner.StateDigest.Length == 64);
            Assert.Equal(64, owner.TrialProof?.Length);
            Assert.Equal(64, owner.StartupProof?.Length);
            Assert.NotEqual(owner.TrialProof, owner.StartupProof);
        });
        var receipt = Assert.Single(state.Evidence, owner => owner.ProfileId == PilotEndpoint.Identity(f.Profile));
        Assert.Equal(2, receipt.ReceiptWatermark);
        Assert.Equal(2, receipt.CatalogWatermark);
        Assert.Equal(Hash(f.Input("example.txt")), Hash(f.Output("example.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(setup.Root, "shadows")));
        var replay = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, consent, setup.Ct);
        Assert.Equal(state.Revision, replay.Revision);
        Assert.Throws<InvalidOperationException>(() =>
            setup.Install.Consent(setup.Baseline, DateTimeOffset.UtcNow.AddMinutes(1)));
        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        Assert.NotEqual(receipt.Epoch, session.Epoch);
        Assert.Equal(2, await LocalCopyReplay.CatchUpAsync(session.Client, f.Profile, 64, setup.Ct));
        f.CheckHistory(1, 1);
    }

    [Theory]
    [InlineData("fail", "normal", 1)]
    [InlineData("timeout", "normal", 1)]
    [InlineData("normal", "fail", 2)]
    public async Task ManagedTransactionRollsBackWithoutRestoringUserData(string trial, string startup, long floor)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = setup.Profiles.Single();
        await setup.SubmitAsync(f);
        var consent = setup.Request();
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, consent, setup.Ct,
            trialMode: trial, startupMode: startup);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(64, state.Evidence.Single().RollbackProof?.Length);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.Equal(floor, state.SequenceFloor);
        Assert.Equal(Hash(f.Input("example.txt")), Hash(f.Output("example.txt")));
        Assert.Equal(2, state.Evidence.Single().ReceiptWatermark);
        Assert.Equal(PilotPhase.RolledBack, (await setup.Install.RecoverAsync(setup.Build)).Phase);
    }

    [Fact]
    public async Task ManagedTransactionBindsTheRuntimeEpochAndRejectsExpiredOrDamagedInput()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var consent = setup.Request();
        var expired = setup.Install.Consent(setup.Candidate, DateTimeOffset.UtcNow.AddSeconds(-2));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, expired, setup.Ct));
        var f = setup.Profiles.Single();
        await using (var old = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct))
            await old.Client.ShutdownAsync(setup.Ct);
        await setup.Supervisors.Single().WaitForExitAsync(setup.Ct);
        await setup.LaunchAsync(f);
        await Assert.ThrowsAsync<IOException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, consent, setup.Ct));
        var current = setup.Request();
        var data = Path.Combine(setup.Root, "generations", setup.Candidate.Digest, PilotInventory.DataFile);
        File.WriteAllText(data, "wrong payload");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, current, setup.Ct));
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
        await using var live = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        Assert.Equal(live.Epoch, (await live.Client.GetLocalCopyAdmissionAsync(setup.Ct)).Epoch);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ManagedTransactionReadsAcrossPublicationButRefusesAHeldJournal(int readers)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var journal = Path.Combine(setup.Root, "selection.bin");
        var original = setup.Install.Read();
        var bytes = await File.ReadAllBytesAsync(journal, setup.Ct);
        using (File.Open(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => setup.Install.Read());

        // Give each observer its own installation, as reopening Settings
        // does. Start publication only after all first reads succeeded.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = Task.Run(async () =>
        {
            await start.Task.WaitAsync(setup.Ct);
            for (var i = 0; i < 40; i++) FileRevision.PublishPilotRecord(journal, bytes);
        }, setup.Ct);
        async Task Observe()
        {
            var observer = setup.Install;
            do
            {
                Assert.Equal(original.Revision, observer.Read().Revision);
                await Task.Yield();
            } while (!writing.IsCompleted);
        }
        var watching = Enumerable.Range(0, readers).Select(_ => Observe()).ToArray();
        start.SetResult();
        await Task.WhenAll(watching.Append(writing));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(journal, setup.Ct));
    }

    [Fact]
    public async Task ManagedTransactionDoesNotReinitializeADamagedJournal()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var profile = setup.Profiles.Single().Profile;
        var journal = Path.Combine(setup.Root, "selection.bin");
        var bytes = await File.ReadAllBytesAsync(journal, setup.Ct);
        bytes[bytes.Length / 2] ^= 1;
        await File.WriteAllBytesAsync(journal, bytes, setup.Ct);
        Assert.Throws<CryptographicException>(() => setup.Install.Read());
        await Assert.ThrowsAsync<CryptographicException>(() => setup.Install.RecoverAsync(setup.Build));
        Assert.Throws<CryptographicException>(() => PilotInstallation.Enter(profile));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(journal, setup.Ct));
    }

    [Fact]
    public async Task ManagedTransactionBindsConsentAndDefersForAnAttachedWriter()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var request = setup.Request();
        var f = setup.Profiles.Single();
        await using var live = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, setup.Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Install.ActivateAsync(setup.Build,
            setup.Candidate, request with { Deadline = request.Deadline + 1 }, setup.Ct));
        await Assert.ThrowsAsync<IOException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, request, setup.Ct));
        Assert.Equal(PilotPhase.Stable, setup.Install.Read().Phase);
        Assert.Equal(live.Epoch, (await live.Client.GetLocalCopyAdmissionAsync(setup.Ct)).Epoch);
        Directory.CreateDirectory(Path.Combine(setup.Root, "profiles", "unexpected"));
        Assert.Throws<InvalidDataException>(() => setup.Install.Read());
    }

    [Theory]
    [InlineData("Quiescing")]
    [InlineData("Draining")]
    [InlineData("Ready")]
    [InlineData("Trial")]
    [InlineData("Committed")]
    [InlineData("RollingBack")]
    public async Task ManagedTransactionRecoversWithLaunchFenceIntact(string at)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var consent = setup.Request();
        var f = setup.Profiles.Single();
        await InterruptAsync(setup, consent, at);
        var pending = setup.Install.Read();
        Assert.False(pending.AllowsLaunch);
        Assert.Equal(at, pending.Phase.ToString());
        Assert.Throws<IOException>(() => f.Reserve("late.bin"));
        using var contender = await PilotRuntime.StartAsync(setup.Build.Root, f.Profile, setup.Ct, setup.Job);
        await contender.WaitForExitAsync(setup.Ct);
        Assert.NotEqual(0, contender.ExitCode);
        var recovered = await new PilotInstallation(setup.Root).RecoverAsync(setup.Build);
        Assert.Equal(at is "Quiescing" or "Draining" ? PilotPhase.Deferred : PilotPhase.RolledBack, recovered.Phase);
        Assert.Equal(setup.Baseline.Digest, recovered.Selected.Digest);
        Assert.True(recovered.AllowsLaunch);
    }

    private static async Task InterruptAsync(ManagedSetup setup, PilotConsent consent, string phase,
        PilotRelease? feedTarget = null)
    {
        var start = new ProcessStartInfo(Path.Combine(setup.Build.Root, PilotGeneration.Launcher))
        {
            WorkingDirectory = setup.Build.Root, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { feedTarget is null ? "--update-trial" : "--feed-trial" },
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        using var bootstrap = Process.Start(start)!;
        setup.Job.Assign(bootstrap);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            setup.Root, Consent = consent, Target = feedTarget ?? setup.Candidate, InterruptAfter = phase,
        });
        await bootstrap.StandardInput.BaseStream.WriteAsync(bytes, setup.Ct);
        bootstrap.StandardInput.Close();
        await bootstrap.WaitForExitAsync(setup.Ct);
        Assert.Equal(73, bootstrap.ExitCode);
    }
}
