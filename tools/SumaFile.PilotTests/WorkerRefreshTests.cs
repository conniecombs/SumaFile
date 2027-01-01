using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class WorkerRefreshTheoryAttribute : TheoryAttribute
{
    public WorkerRefreshTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SOAK") != "1")
            Skip = "Use the local -Soak runner to build both worker versions.";
    }
}

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal async Task<PilotWorkerManifest> EnrollWorkerAsync(bool packages = false)
        {
            if (packages) PreparePackages(from: 2, unchanged: true);
            else Baseline = Stage(1);
            Profiles.Add(await FrozenAdapterAsync(Ct, Path.Combine(Root, "profiles"), managed: true));
            Install.Initialize(Build, Baseline, Publisher);
            var owner = Install.Read();
            return new(PilotInstallation.WorkerTarget, 2, 1, owner.InstallId, owner.Runtime,
                Build.NextWorkerDigest!, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), false);
        }

        internal PilotWorkerTicket SignWorker(PilotWorkerManifest manifest)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            return new(bytes, _key.SignData(bytes, HashAlgorithmName.SHA256));
        }
    }

    [WorkerRefreshTheory]
    [InlineData("signature")]
    [InlineData("bootstrap")]
    [InlineData("downgrade")]
    [InlineData("target")]
    [InlineData("runtime")]
    [InlineData("owner")]
    [InlineData("digest")]
    [InlineData("expired")]
    [InlineData("held")]
    public async Task ManagedTransactionWorkerRefreshRefusesBeforePublication(string fault)
    {
        using var setup = new ManagedSetup();
        var m = await setup.EnrollWorkerAsync();
        var ticket = setup.SignWorker(fault switch
        {
            "bootstrap" => m with { Bootstrap = 2 },
            "downgrade" => m with { Version = 1 },
            "target" => m with { Target = "../other.exe" },
            "runtime" => m with { Runtime = m.InstallId },
            "owner" => m with { InstallId = m.Runtime },
            "digest" => m with { Sha256 = m.Runtime },
            "expired" => m with { Expires = 0 },
            "held" => m with { Held = true },
            _ => m,
        });
        if (fault == "signature") ticket.Signature[0] ^= 1;
        var record = Path.Combine(setup.Root, "selection.bin");
        var original = Hash(record);
        Assert.Throws<InvalidDataException>(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct,
            () => throw new InvalidOperationException("An unauthorized worker was probed.")));
        Assert.Equal(original, Hash(record));
        Assert.Null(setup.Install.Read().Worker);
    }

    [WorkerRefreshTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionWorkerRefreshChangesOnlyTheNextInvocation(bool interrupt)
    {
        using var setup = new ManagedSetup();
        var ticket = setup.SignWorker(await setup.EnrollWorkerAsync(packages: true));
        var before = setup.Install.Read();
        var previous = Path.Combine(setup.Build.Root, PilotDeltaWorker.Executable);
        var digest = Hash(previous);
        if (interrupt)
        {
            Assert.Throws<IOException>(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct,
                () => throw new IOException("Lost coordinator after health check.")));
            Assert.Null(setup.Install.Read().Worker);
            Assert.Equal(before.Revision, setup.Install.Read().Revision);
        }
        setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct, () =>
        {
            Assert.Null(setup.Install.Read().Worker);
            Assert.Throws<IOException>(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct));
        });
        var after = setup.Install.Read();
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Equal(before.Selected.Digest, after.Selected.Digest);
        Assert.Equal(before.SequenceFloor, after.SequenceFloor);
        Assert.Equal(ticket.Manifest, after.Worker!.Manifest);
        Assert.Throws<InvalidDataException>(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct));
        ticket.Signature[0] ^= 1;
        using var reopened = new PilotGeneration(setup.Build.Root);
        using var staged = PilotInventory.StageBundles(reopened, setup.Root, setup.Packages, setup.Candidate,
            setup.Bundles, setup.Publisher, setup.Baseline.Sequence, setup.Baseline, ct: setup.Ct);
        Assert.Equal("delta", staged.Delivery!.Kind);
        Assert.Single(staged.DecoderRuns);
        setup.AssertTarget(staged);
        Assert.Equal(digest, Hash(previous));
    }

    [WorkerRefreshTheory]
    [InlineData("substitution")]
    [InlineData("missing")]
    [InlineData("membership")]
    public async Task ManagedTransactionWorkerRefreshRechecksOwnerAfterProbe(string fault)
    {
        using var setup = new ManagedSetup();
        var ticket = setup.SignWorker(await setup.EnrollWorkerAsync());
        var before = setup.SelectionBytes();
        var journal = Path.Combine(setup.Root, "selection.bin");
        var saved = journal + ".saved";
        var marker = Path.Combine(setup.Profiles.Single().Profile, "pilot-member.bin");
        var error = Record.Exception(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct, () =>
        {
            if (fault == "membership") File.WriteAllText(marker, "foreign owner");
            else
            {
                File.Move(journal, saved);
                if (fault == "substitution") File.Copy(saved, journal);
            }
        }));
        Assert.True(error is IOException or InvalidDataException, error?.ToString());
        if (fault == "membership") Assert.Equal("foreign owner", File.ReadAllText(marker));
        else Assert.Equal(before, File.ReadAllBytes(saved));
        if (fault == "missing") Assert.False(File.Exists(journal));
        else Assert.Equal(before, setup.SelectionBytes());
    }

    private sealed class WorkerReplyLost : Exception;

    [WorkerRefreshTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionWorkerRefreshReconcilesLostReply(bool published)
    {
        using var setup = new ManagedSetup();
        var manifest = await setup.EnrollWorkerAsync(packages: true);
        var ticket = setup.SignWorker(manifest);
        var initial = setup.Install.Read();
        static void LostReply() => throw new WorkerReplyLost();
        Assert.Throws<WorkerReplyLost>(() => setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct,
            afterProbe: () =>
            {
                Assert.Throws<IOException>(() => setup.Install.ConfirmWorkerRefresh(setup.Build, ticket));
                if (!published) LostReply();
            }, afterPublish: LostReply));

        var recorded = setup.SelectionBytes();
        var recovery = new PilotInstallation(setup.Root);
        using var reopened = new PilotGeneration(setup.Build.Root);
        Assert.Equal(published, recovery.ConfirmWorkerRefresh(reopened, ticket));
        Assert.Equal(initial.Revision + (published ? 1 : 0), recovery.Read().Revision);
        if (published)
        {
            var other = setup.SignWorker(manifest with { Expires = manifest.Expires + 60 });
            Assert.Throws<InvalidDataException>(() => recovery.ConfirmWorkerRefresh(reopened, other));
        }
        Assert.Equal(recorded, setup.SelectionBytes());
        if (!published) recovery.RefreshWorker(reopened, ticket, setup.Ct);
        Assert.True(recovery.ConfirmWorkerRefresh(reopened, ticket));
        var final = recovery.Read();
        Assert.Equal(initial.Revision + 1, final.Revision);
        Assert.Equal(initial.Selected.Digest, final.Selected.Digest);
        Assert.Equal(initial.SequenceFloor, final.SequenceFloor);
        using var staged = setup.Apply();
        Assert.Equal("delta", staged.Delivery!.Kind);
        setup.AssertTarget(staged);
    }

    [WorkerRefreshTheory]
    [InlineData("missing")]
    [InlineData("damaged")]
    public async Task ManagedTransactionWorkerRefreshNeverBypassesUnreadableSelection(string fault)
    {
        using var setup = new ManagedSetup();
        var ticket = setup.SignWorker(await setup.EnrollWorkerAsync(packages: true));
        setup.Install.RefreshWorker(setup.Build, ticket, setup.Ct);
        var record = Path.Combine(setup.Root, "selection.bin");
        if (fault == "missing") File.Move(record, record + ".saved");
        else File.WriteAllText(record, "damaged");
        Assert.Throws<PilotWorkerSelectionException>(() => setup.Apply());
        Assert.False(Directory.Exists(Path.Combine(setup.Root, "generations", setup.Candidate.Digest)));
    }
}
