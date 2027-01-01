using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(6)]  // Unsettled conflict choice.
    [InlineData(12)] // Production-only cross-volume folder.
    public void ManagedTransactionFolderRejectsUnsettledOrProductionOnlyLayouts(int layout)
    {
        Assert.Throws<InvalidDataException>(() => PilotSelection.MinimumVersion(layout));
        Assert.Throws<InvalidDataException>(() => PilotSelection.ShadowVersion(layout));
    }

    private static async Task<LocalCopyReceipt> CreateManagedFolderAsync(ManagedSetup setup, bool addChildren = false)
    {
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(session.Client, ct);

        async Task<LocalCopyReceipt> CreateAsync(string source, string target)
        {
            Directory.CreateDirectory(source);
            var revision = FileRevision.Read(source);
            var id = LocalCopyPilot.ReserveFolder(f.Profile, source, target, revision);
            var receipt = await LocalCopyPilot.SubmitFolderAsync(session.Client, f.Profile, id, epoch, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("folderCreated", receipt.Reason);
            Assert.False(receipt.UndoEligible);
            Assert.Equal(revision, receipt.SourceRevision);
            Assert.Equal(FileRevision.Read(target), receipt.Revision);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            return receipt;
        }

        var output = Directory.CreateDirectory(f.Output("archive")).FullName;
        var folder = await CreateAsync(f.Input(@"shelf\写真"), Path.Combine(output, "写真"));
        if (addChildren)
        {
            // Later directory and file tickets legitimately change both directory timestamps.
            var child = await CreateAsync(Path.Combine(folder.Source, "child"), Path.Combine(folder.Destination, "child"));
            var source = Path.Combine(child.Source, "page.txt");
            var target = Path.Combine(child.Destination, "page.txt");
            File.WriteAllText(source, "preserve child contents");
            var copy = LocalCopyPilot.ReserveShared(f.Profile, source, target);
            Assert.Equal("published", (await LocalCopyPilot.SubmitAsync(session.Client, f.Profile, copy, ct)).Reason);
            var earlier = DateTime.UtcNow.AddHours(-1);
            Directory.SetLastWriteTimeUtc(folder.Source, earlier);
            Directory.SetLastWriteTimeUtc(folder.Destination, earlier);
            Assert.NotEqual(folder.SourceRevision, FileRevision.Read(folder.Source));
            Assert.NotEqual(folder.Revision, FileRevision.Read(folder.Destination));
        }
        return folder;
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ManagedTransactionFolderPreservesIdentitiesAcrossHandoff(bool children, bool rollback, bool olderReader)
    {
        using var setup = new ManagedSetup { MissingReader = olderReader ? (1, TrialReader.ReviewLedger) : null };
        await setup.StartAsync();
        Assert.Equal(olderReader ? PilotSelection.FolderCreation : PilotSelection.Latest, setup.Install.Read().Version);
        var f = Assert.Single(setup.Profiles);
        var folder = await CreateManagedFolderAsync(setup, children);
        var ct = setup.Ct;
        var before = (FileRevision.Read(folder.Source), FileRevision.Read(folder.Destination));
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : setup.Candidate.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Equal(children ? 5 : 11, evidence.MinTicketVersion);
        Assert.Equal(11, evidence.MaxTicketVersion);
        Assert.Equal(64, evidence.TrialProof?.Length);
        Assert.Equal(64, (rollback ? evidence.RollbackProof : evidence.StartupProof)?.Length);

        await setup.LaunchAsync(f);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(session.Client, ct);
        var id = Guid.ParseExact(folder.OperationId, "N");
        Assert.Equal(folder, await LocalCopyPilot.GetReceiptAsync(session.Client, f.Profile, id, ct));
        Assert.Equal(folder, await LocalCopyPilot.SubmitFolderAsync(session.Client, f.Profile, id, epoch, ct));
        Assert.Equal(before, (FileRevision.Read(folder.Source), FileRevision.Read(folder.Destination)));
        Assert.True(FileRevision.SameFolder(folder.Source, folder.SourceRevision));
        Assert.True(FileRevision.SameFolder(folder.Destination, Assert.IsType<string>(folder.Revision)));
        foreach (var path in new[] { folder.Source, folder.Destination })
        {
            if (children) Assert.Equal("preserve child contents", File.ReadAllText(Path.Combine(path, "child", "page.txt")));
            else Assert.Empty(Directory.EnumerateFileSystemEntries(path));
        }
        f.CheckHistory(children ? 3 : 1, children ? 1 : 0);
    }

    [Theory]
    [InlineData("source", "missing")]
    [InlineData("destination", "missing")]
    [InlineData("source", "substitute")]
    [InlineData("destination", "substitute")]
    [InlineData("source", "parent")]
    [InlineData("destination", "parent")]
    public async Task ManagedTransactionFolderRejectsMissingOrSubstitutedDirectories(string side, string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var folder = await CreateManagedFolderAsync(setup);
        var leaf = side == "source" ? folder.Source : folder.Destination;
        var path = fault == "parent" ? Path.GetDirectoryName(leaf)! : leaf;
        var removed = path + ".previous";
        Directory.Move(path, removed);
        if (fault != "missing")
        {
            Directory.CreateDirectory(path);
            // Keep the leaf itself intact when testing the parent binding.
            if (fault == "parent") Directory.Move(Path.Combine(removed, Path.GetFileName(leaf)), leaf);
        }
        var before = (FileRevision.Read(path), FileRevision.Read(removed), FileRevision.Read(leaf));
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
        Assert.False(Assert.Single(state.Evidence).Exited);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.Equal(before, (FileRevision.Read(path), FileRevision.Read(removed), FileRevision.Read(leaf)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("file")]
    [InlineData("directory")]
    public async Task ManagedTransactionFolderCanOccupyAnUndoneVerifiedMoveNameOnlyWithItsOwnIdentity(string? substitute)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var ct = setup.Ct;
        var (move, receipt) = await PublishVerifiedMoveAsync(setup, historyVersion: 1);
        var original = FileRevision.Read(move.Source);
        var parked = FileRevision.Read(move.Parked);
        var source = Directory.CreateDirectory(f.Input(Path.Combine("other", Path.GetFileName(move.Target)))).FullName;
        var id = LocalCopyPilot.ReserveFolder(f.Profile, source, move.Target, FileRevision.Read(source));
        await using (var session = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct))
        {
            var folder = await LocalCopyPilot.SubmitFolderAsync(session.Client, f.Profile, id, session.Epoch, ct);
            Assert.Equal("folderCreated", folder.Reason);
            Assert.Equal(move.Target, folder.Destination);
            Assert.Equal(FileRevision.Read(move.Target), folder.Revision);
        }
        File.WriteAllText(Path.Combine(move.Target, "child.txt"), "keep this child");
        var created = move.Target;
        if (substitute is not null)
        {
            created += ".original";
            Directory.Move(move.Target, created);
            if (substitute == "file") File.WriteAllText(move.Target, "unrelated");
            else Directory.CreateDirectory(move.Target);
        }
        var occupant = FileRevision.Read(move.Target);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), ct);
        Assert.Equal(original, FileRevision.Read(move.Source));
        Assert.Equal(parked, FileRevision.Read(move.Parked));
        Assert.Equal(occupant, FileRevision.Read(move.Target));
        Assert.Equal("keep this child", File.ReadAllText(Path.Combine(created, "child.txt")));
        var evidence = Assert.Single(state.Evidence);
        if (substitute is not null)
        {
            Assert.True(state.Phase == PilotPhase.Deferred, state.Result);
            Assert.False(evidence.Exited);
            return;
        }
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(10, evidence.MinTicketVersion);
        Assert.Equal(11, evidence.MaxTicketVersion);
        await setup.LaunchAsync(f);
        await using var reopened = await PilotRuntime.ConnectAsync(setup.Build.Root, f.Profile, ct);
        var epoch = await OpenManagedAdmission(reopened.Client, ct);
        var history = await reopened.Client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct);
        Assert.Equal("undone", history.State);
        Assert.Equal(parked, history.Revision);
        Assert.False(LocalCopyPilot.CanChangeVerifiedMove(f.Profile, move.Id, receipt, history, ct));
        f.CheckHistory(2, 1);
    }

    [Fact]
    public async Task ManagedTransactionFolderRefusesOfflineRollbackAfterSubstitution()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var folder = await CreateManagedFolderAsync(setup);
        await InterruptAsync(setup, setup.Request(), "Committed");
        var target = folder.Destination;
        Directory.Move(target, target + ".original");
        Directory.CreateDirectory(target);
        var replacement = FileRevision.Read(target);
        var state = await setup.Install.RecoverAsync(setup.Build);
        Assert.Equal(PilotPhase.Rescue, state.Phase);
        Assert.False(state.AllowsLaunch);
        Assert.Equal(replacement, FileRevision.Read(target));
        Assert.True(FileRevision.SameFolder(target + ".original", Assert.IsType<string>(folder.Revision)));
    }

    [Fact]
    public async Task ManagedTransactionFolderRequiresTheCandidateReaderBeforeTrial()
    {
        using var setup = new ManagedSetup { MissingReader = (2, TrialReader.FolderCreation) };
        await setup.StartAsync();
        var folder = await CreateManagedFolderAsync(setup);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.RolledBack, state.Result);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        var evidence = Assert.Single(state.Evidence);
        Assert.Null(evidence.TrialProof);
        Assert.Equal(64, evidence.RollbackProof?.Length);
        Assert.Equal(folder.Revision, FileRevision.Read(folder.Destination));
    }

    [Fact]
    public async Task ManagedTransactionFolderLegacyV4KeepsVerifiedMovesWithoutEnablingCreation()
    {
        using var setup = new ManagedSetup { MissingReader = (1, TrialReader.FolderCreation) };
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var source = Directory.CreateDirectory(f.Input("books")).FullName;
        var target = f.Output("books");
        var queue = Path.Combine(f.Profile, "transfer-queue");
        void RejectCreation() => Assert.Throws<IOException>(() =>
            LocalCopyPilot.ReserveFolder(f.Profile, source, target, FileRevision.Read(source)));
        Assert.Equal(PilotSelection.VerifiedMoves, setup.Install.Read().Version);
        RejectCreation();
        Assert.Empty(Directory.EnumerateFiles(queue, "*.queue"));
        var (move, receipt) = await PublishVerifiedMoveAsync(setup);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(PilotSelection.VerifiedMoves, state.Version);
        RejectCreation();
        Assert.Single(Directory.EnumerateFiles(queue, "*.queue"));
        Assert.False(Directory.Exists(target));
        move.CheckVerified(receipt, undone: false);
    }
}
