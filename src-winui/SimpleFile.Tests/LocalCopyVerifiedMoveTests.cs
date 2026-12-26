using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Ordinary tests use one volume. The physical runner supplies a private
    // profile and the corresponding output tree on a second volume.
    private sealed class VerifiedMoveFixture : IDisposable
    {
        private readonly bool _ownsFiles;
        internal ProfileFixture Files { get; }
        internal string Profile => Files.Profile;
        internal string Source { get; }
        internal string Target { get; }
        internal string Original { get; }
        internal Guid Id { get; }
        internal string Operation => Id.ToString("N");
        internal string Ticket => new TransferQueueStore(Profile).TicketPrefix(Id) + ".queue";
        internal string Retained => Path.Combine(Profile, $"move-{Operation}.kept");
        internal string Parked => Path.Combine(Path.GetDirectoryName(Target)!, $".sumafile-{Operation}.undo");

        internal VerifiedMoveFixture(bool nested = false, ProfileFixture? files = null, string? output = null)
        {
            _ownsFiles = files is null;
            Files = files ?? new();
            Source = Files.Input(nested ? @"inbox\写真.bin" : "report.txt");
            Target = Path.Combine(output ?? Files.Output(""), nested ? @"archive\写真.bin" : "report.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Source, "verified move contents");
            Original = FileRevision.Read(Source);
            Id = LocalCopyPilot.ReserveVerifiedMove(Profile, Source, Target, Original);
        }

        internal async Task RunAsync(Func<NamedPipeJsonClient, string, CancellationToken, Task> action,
            int promotions = 0, string? cut = null, bool compact = false)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            Assert.Equal(promotions, await WithServiceAsync(Profile, Id, cut, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await action(client, epoch, ct);
            }, ct, shared: true, compact: compact));
        }

        internal Task<LocalCopyReceipt> Move(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitMoveAsync(client, Profile, Id, epoch, ct);

        internal async Task<LocalCopyReceipt> PublishAsync(bool undo = false)
        {
            LocalCopyReceipt receipt = null!;
            await RunAsync(async (client, epoch, ct) =>
            {
                receipt = await Move(client, epoch, ct);
                Assert.Equal("verifiedMove", receipt.Reason);
                if (undo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
                CheckFiles(undo, undo, receipt.Revision);
            }, promotions: 1);
            return receipt;
        }

        // During an interrupted exchange both objects can be parked at once.
        internal void CheckFiles(bool sourceVisible, bool copyParked, string? published = null)
        {
            var source = sourceVisible ? Source : Retained;
            var copy = copyParked ? Parked : Target;
            Assert.False(File.Exists(sourceVisible ? Retained : Source));
            Assert.False(File.Exists(copyParked ? Target : Parked));
            Assert.Equal("verified move contents", File.ReadAllText(source));
            Assert.Equal(Hash(source), Hash(copy));
            Assert.True(LocalCopyPilot.SameMovedFile(Original, FileRevision.Read(source)));
            var actual = FileRevision.Read(copy);
            Assert.False(Original.Split('.').Take(2).SequenceEqual(actual.Split('.').Take(2)));
            if (published is not null) Assert.True(LocalCopyPilot.SameMovedFile(published, actual));
        }

        internal (string Path, string Revision, string Contents)[] Snapshot() =>
            new[] { Source, Target, Retained, Parked }.Where(File.Exists)
                .Select(path => (path, FileRevision.Read(path), File.ReadAllText(path))).ToArray();

        public void Dispose()
        {
            if (_ownsFiles) Directory.Delete(Files.Root, recursive: true);
        }
    }

    private static async Task RefuseVerifiedMoveAsync(Func<Task> command)
    {
        var error = await Assert.ThrowsAsync<IpcException>(command);
        Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalVerifiedMoveBindsTheReviewedSourceAndReplaysTwoIdentitiesAcrossRestarts(bool nested)
    {
        using var f = new VerifiedMoveFixture(nested);
        using (var db = new LocalDatabase(f.Ticket, readOnly: true))
            Assert.Equal(10, db.Scalar("PRAGMA user_version"));
        Assert.True(LocalCopyPilot.IsMove(f.Profile, f.Id, default));
        Assert.True(LocalCopyPilot.IsVerifiedMove(f.Profile, f.Id, default));
        Assert.False(LocalCopyPilot.IsReplacement(f.Profile, f.Id, default));
        Assert.Throws<InvalidDataException>(() => new TransferQueueStore(f.Profile).Claim(f.Id));
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, f.Id, ct));
            await RefuseVerifiedMoveAsync(() => client.SubmitLocalCopyAsync(f.Operation, f.Source, f.Target, ct));
            await RefuseVerifiedMoveAsync(() => client.SubmitLocalMoveAsync(epoch, f.Operation,
                f.Source, f.Target, "stale", ct));
            await RefuseVerifiedMoveAsync(() => client.SubmitLocalMoveAsync(epoch, f.Operation,
                f.Source, f.Target + ".other", f.Original, ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
            receipt = await f.Move(client, epoch, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("verifiedMove", receipt.Reason);
            Assert.True(receipt.UndoEligible);
            Assert.Equal(f.Original, receipt.SourceRevision);
            Assert.Equal(FileRevision.Read(f.Target), receipt.Revision);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, f.Id, receipt, ct));
            Assert.Throws<InvalidDataException>(() =>
                LocalCopyPilot.Project(f.Profile, f.Id, receipt with { Reason = "published" }, ct));
            var history = await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct);
            Assert.Equal("moved", history.State);
            Assert.Equal(receipt.Revision, history.Revision);
            Assert.Equal(FileRevision.Read(f.Retained), LocalCopyPilot.PublishedOriginal(f.Profile, f.Id, history, ct));
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
            f.CheckFiles(false, false, receipt.Revision);
        }, promotions: 1);

        var undo = HistoryCommand();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            if (nested) TerminalBody(f.Files, f.Id, 3, 1, true);
            Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct));
            var history = await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct);
            Assert.Equal("undone", history.State);
            Assert.Equal(FileRevision.Read(f.Parked), history.Revision);
            Assert.Equal(FileRevision.Read(f.Source), LocalCopyPilot.PublishedOriginal(f.Profile, f.Id, history, ct));
            Assert.Equal(history, await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct));
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
            f.CheckFiles(true, true, receipt.Revision);
        }, compact: nested);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var redo = HistoryCommand();
            var history = await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct);
            Assert.Equal("restored", history.State);
            Assert.Equal(FileRevision.Read(f.Target), history.Revision);
            Assert.Equal(history, await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct));
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct)).State);
            Assert.Equal(3, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
            f.CheckFiles(false, false, receipt.Revision);
        });
        f.Files.CheckHistory(1, 1);
    }

    [LocalCopyServiceTheory]
    [InlineData("changed")]
    [InlineData("renamed")]
    [InlineData("replaced")]
    [InlineData("target")]
    [InlineData("retained")]
    [InlineData("parked")]
    public async Task LocalVerifiedMoveRejectsStaleOrOccupiedNamesBeforeAcceptance(string fault)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var elsewhere = f.Files.Input("renamed.bin");
        switch (fault)
        {
            case "changed": File.WriteAllText(f.Source, "new contents"); break;
            case "renamed": File.Move(f.Source, elsewhere); break;
            case "replaced": File.Move(f.Source, elsewhere); File.Copy(elsewhere, f.Source); break;
            case "target": File.WriteAllText(f.Target, "occupied"); break;
            case "retained": File.WriteAllText(f.Retained, "unrelated"); break;
            case "parked": File.WriteAllText(f.Parked, "unrelated"); break;
        }
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RefuseVerifiedMoveAsync(() => f.Move(client, epoch, ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(f.Operation, ct)).State);
        });
        Assert.Equal(before, f.Snapshot());
        if (fault is "renamed" or "replaced")
            Assert.True(LocalCopyPilot.SameMovedFile(f.Original, FileRevision.Read(elsewhere)));
    }

    private static async Task AwaitVerifiedMoveMarkerAsync(Task pending, string marker, CancellationToken ct)
    {
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        if (pending.IsCompleted) await pending;
        Assert.False(pending.IsCompleted);
    }

    [LocalCopyServiceTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalVerifiedMoveProtectsSourceWhenAnOccupantArrivesDuringCopy(bool nested, bool retention)
    {
        using var f = new VerifiedMoveFixture(nested);
        await AssertVerifiedMoveCollisionAsync(f, retention);
    }

    private static async Task AssertVerifiedMoveCollisionAsync(VerifiedMoveFixture f, bool retention)
    {
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Move(client, epoch, ct);
            var marker = Path.Combine(f.Profile, "promotion.ready");
            await AwaitVerifiedMoveMarkerAsync(pending, marker, ct);
            var claimed = retention ? f.Retained : f.Target;
            using (var file = File.Open(claimed, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write("late occupant"u8);
            var occupant = FileRevision.Read(claimed);
            File.Delete(marker);
            var receipt = await pending;
            Assert.Equal("needsReview", receipt.Status);
            Assert.False(receipt.UndoEligible);
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
            Assert.Equal(f.Original, FileRevision.Read(f.Source));
            Assert.Equal(occupant, FileRevision.Read(claimed));
            Assert.Equal("late occupant", File.ReadAllText(claimed));
            Assert.False(File.Exists(f.Parked));
            if (retention) Assert.Equal(Hash(f.Source), Hash(f.Target));
            else Assert.False(File.Exists(f.Retained));
        }, promotions: retention ? 1 : 0, cut: "hold-before-promotion");
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalVerifiedMoveRefusesASubstituteSourceEvenWithIdenticalContents(bool identical)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var original = f.Files.Input("original.bin");
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Move(client, epoch, ct);
            var marker = Path.Combine(f.Profile, "retirement.ready");
            await AwaitVerifiedMoveMarkerAsync(pending, marker, ct);
            var published = FileRevision.Read(f.Target);
            Assert.NotEmpty(published);
            File.Move(f.Source, original);
            if (identical) File.Copy(original, f.Source);
            else File.WriteAllText(f.Source, "another owner's input");
            var substitute = FileRevision.Read(f.Source);
            Assert.False(LocalCopyPilot.SameMovedFile(f.Original, substitute));
            File.Delete(marker);

            var receipt = await pending;
            Assert.Equal("needsReview", receipt.Status);
            Assert.False(receipt.UndoEligible);
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
            Assert.Equal(substitute, FileRevision.Read(f.Source));
            Assert.Equal(published, FileRevision.Read(f.Target));
            Assert.True(LocalCopyPilot.SameMovedFile(f.Original, FileRevision.Read(original)));
            Assert.Equal(Hash(original), Hash(f.Target));
            Assert.False(File.Exists(f.Retained) || File.Exists(f.Parked));
        }, promotions: 1, cut: "hold-before-source-retirement");
    }

    [LocalCopyServiceTheory]
    [InlineData("after-promotion", true)]
    [InlineData("before-source-retirement", true)]
    [InlineData("after-retirement-prepared", true)]
    [InlineData("after-source-retirement", false)]
    [InlineData("after-retirement-parked", false)]
    [InlineData("after-retirement-published", false)]
    [InlineData("after-receipt", false)]
    public async Task LocalVerifiedMoveNeverRetriesSourceRetirementAfterInterruption(string cut, bool sourceVisible)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        await AssertVerifiedMoveInterruptionAsync(f, cut, sourceVisible);
    }

    // Even a complete three-row journal is not a committed terminal receipt.
    private static (string Phase, string Original, string Copy, string Checksum)[] RetirementJournal(VerifiedMoveFixture f)
    {
        using var db = new LocalDatabase(f.Ticket, readOnly: true);
        using var query = db.Prepare("SELECT version,phase,original,replacement,checksum FROM replacement_steps ORDER BY rowid");
        var rows = new List<(string, string, string, string)>();
        while (query.Read())
        {
            Assert.Equal(0, query.Int(0));
            rows.Add((query.Text(1), query.Text(2), query.Text(3), query.Text(4)));
        }
        return rows.ToArray();
    }

    private static async Task AssertVerifiedMoveInterruptionAsync(VerifiedMoveFixture f, string cut, bool sourceVisible)
    {
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => f.Move(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, promotions: 1, cut: cut);
        f.CheckFiles(sourceVisible, false);
        var journal = RetirementJournal(f);
        var count = cut switch
        {
            "after-promotion" or "before-source-retirement" => 0,
            "after-retirement-prepared" or "after-source-retirement" => 1,
            "after-retirement-parked" => 2,
            "after-retirement-published" or "after-receipt" => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(cut)),
        };
        Assert.Equal(new[] { "prepared", "parked", "published" }.Take(count), journal.Select(row => row.Phase));
        foreach (var row in journal)
        {
            Assert.Equal(row.Phase == "prepared" ? f.Original : FileRevision.Read(f.Retained), row.Original);
            Assert.Equal(FileRevision.Read(f.Target), row.Copy);
            Assert.Equal(64, row.Checksum.Length);
        }
        if (!sourceVisible) File.WriteAllText(f.Source, "fresh occupant");
        var before = f.Snapshot();
        var committed = cut == "after-receipt";
        LocalCopyReceipt? first = null;
        for (var restart = 0; restart < 2; restart++)
        {
            await f.RunAsync(async (client, epoch, ct) =>
            {
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct);
                first ??= receipt;
                Assert.Equal(first, receipt);
                Assert.Equal(committed ? "completed" : "needsReview", receipt.Status);
                Assert.Equal(committed ? "verifiedMove" : "interrupted", receipt.Reason);
                Assert.Equal(committed, receipt.UndoEligible);
                Assert.Equal(receipt, await f.Move(client, epoch, ct));
            });
            Assert.Equal(before, f.Snapshot());
            Assert.Equal(journal, RetirementJournal(f));
            f.Files.CheckHistory(1, committed ? 1 : 0);
        }
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "copy")]
    [InlineData(false, "original")]
    [InlineData(false, "late-input")]
    [InlineData(false, "late-parking")]
    [InlineData(true, "copy")]
    [InlineData(true, "original")]
    [InlineData(true, "late-output")]
    [InlineData(true, "late-retention")]
    public async Task LocalVerifiedMoveHistoryRejectsChangedOrOccupiedParticipants(bool redo, string fault)
    {
        using var f = new VerifiedMoveFixture();
        var receipt = await f.PublishAsync(undo: redo);
        var path = fault switch
        {
            "copy" => redo ? f.Parked : f.Target,
            "original" => redo ? f.Source : f.Retained,
            "late-input" => f.Source,
            "late-output" => f.Target,
            "late-retention" => f.Retained,
            _ => f.Parked,
        };
        File.WriteAllText(path, "foreign contents");
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var history = await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct);
            await RefuseVerifiedMoveAsync(() => ApplyHistory(client, epoch, receipt, HistoryCommand(),
                redo ? 1 : 0, redo ? "redo" : "undo", ct));
            Assert.Equal(history, await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct));
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData("DELETE FROM replacement_steps WHERE version=0 AND phase='parked'")]
    [InlineData("UPDATE replacement_steps SET original=replacement WHERE version=1 AND phase='published'")]
    [InlineData("UPDATE replacement_steps SET checksum='lost' WHERE version=0 AND phase='prepared'")]
    public async Task LocalVerifiedMoveRedoRequiresAnIntactJournalIncludingInitialRetirement(string damage)
    {
        using var f = new VerifiedMoveFixture();
        var receipt = await f.PublishAsync(undo: true);
        using (var db = new LocalDatabase(f.Ticket))
        {
            db.Execute(damage);
            Assert.Equal(1, db.Changes);
        }
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RefuseVerifiedMoveAsync(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct));
            Assert.Equal(1, (await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct)).Version);
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "after-history-park")]
    [InlineData(false, "after-history-rename")]
    [InlineData(true, "after-history-park")]
    [InlineData(true, "after-history-rename")]
    public async Task LocalVerifiedMoveInterruptedHistoryNeverReplaysEitherRename(bool redo, string cut)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var receipt = await f.PublishAsync(undo: redo);
        var command = HistoryCommand();
        Task Execute(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            ApplyHistory(client, epoch, receipt, command, redo ? 1 : 0, redo ? "redo" : "undo", ct);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => Execute(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, cut: cut);

        var parked = cut == "after-history-park";
        f.CheckFiles(!parked && !redo, parked || !redo, receipt.Revision);
        if (parked) File.WriteAllText(redo ? f.Target : f.Source, "new occupant");
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            Assert.Equal("needsReview", (await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct)).State);
            await RefuseVerifiedMoveAsync(() => Execute(client, epoch, ct));
            Assert.Equal(receipt, await f.Move(client, epoch, ct));
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalVerifiedMoveAbandonedHistoryProtectsBothFilesAfterExternalRename(bool original)
    {
        using var f = new VerifiedMoveFixture();
        var receipt = await f.PublishAsync();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, cut: "after-history-park");
        var renamed = f.Files.Input("renamed.txt");
        var destination = f.Files.Output("renamed.txt");
        File.Move(original ? f.Retained : f.Parked, renamed);
        var revision = FileRevision.Read(renamed);
        var next = LocalCopyPilot.ReserveMove(f.Profile, renamed, destination, revision);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RefuseVerifiedMoveAsync(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, next, epoch, ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(next.ToString("N"), ct)).State);
        });
        Assert.Equal(revision, FileRevision.Read(renamed));
        Assert.False(File.Exists(destination));
    }

    // Lexical checks only. These strings are never passed to the filesystem.
    [Fact]
    public void LocalVerifiedMoveRequiresExplicitDriveAndAnExactMirrorOfTheOutputRoot()
    {
        const string profile = @"Q:\Fixture\profile", source = @"Q:\Fixture\input\nested\file.txt";
        const string destination = @"P:\Fixture\output\other\file.txt";
        string Resolve(string path, string? drive) => LocalCopyScope.VerifiedMoveOutput(profile, source, path, drive);
        Assert.Equal(@"P:\Fixture\output", Resolve(destination, "P"));
        Assert.Equal(@"Q:\Fixture\output", Resolve(@"Q:\Fixture\output\other\file.txt", null));
        Assert.Throws<InvalidDataException>(() => Resolve(destination, null));
        Assert.Throws<InvalidDataException>(() => Resolve(destination, "X"));
        Assert.Throws<InvalidDataException>(() => Resolve(@"P:\Other\output\other\file.txt", "P"));
        Assert.Throws<InvalidDataException>(() => Resolve(@"P:\Fixture\output\..\other\file.txt", "P"));
        Assert.Throws<InvalidDataException>(() => Resolve(@"P:\Fixture\output\other\renamed.txt", "P"));
    }
}
