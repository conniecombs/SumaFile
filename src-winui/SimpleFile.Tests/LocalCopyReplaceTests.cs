using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class ReplaceFixture : IDisposable
    {
        internal ProfileFixture Files { get; } = new();
        internal string Profile => Files.Profile;
        internal string Source { get; }
        internal string Target { get; }
        internal string Incoming { get; }
        internal string Existing { get; }
        internal Guid Id { get; }
        internal string Operation => Id.ToString("N");
        internal string Original => Path.Combine(Profile, $"replace-{Operation}.kept");
        internal string Undo => Path.Combine(Profile, $"undo-{Operation}.kept");
        internal string Ready => Path.Combine(Path.GetDirectoryName(Target)!, $".sumafile-{Operation}.ready");

        internal ReplaceFixture(bool nested = false)
        {
            Source = Files.Input(nested ? @"inbox\page.txt" : "page.txt");
            Target = Files.Output(nested ? @"archive\page.txt" : "page.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Source, "incoming");
            File.WriteAllText(Target, "original");
            Incoming = FileRevision.Read(Source);
            Existing = FileRevision.Read(Target);
            Id = LocalCopyPilot.ReserveReplace(Profile, Source, Target, Incoming, Existing);
        }

        internal async Task RunAsync(Func<NamedPipeJsonClient, string, CancellationToken, Task> action,
            int promotions = 0, string? cut = null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            Assert.Equal(promotions, await WithServiceAsync(Profile, Id, cut, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await action(client, epoch, ct);
            }, ct, shared: true));
        }

        internal Task<LocalCopyReceipt> Submit(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitReplaceAsync(client, Profile, Id, epoch, ct);

        // Across a rename the change time can advance, but the volume and
        // file IDs must prove that both files survived the exchange.
        internal void CheckFiles(string oldPath, string newPath, string? newRevision = null)
        {
            Assert.Equal(Incoming, FileRevision.Read(Source));
            Assert.Equal("incoming", File.ReadAllText(Source));
            Assert.Equal("original", File.ReadAllText(oldPath));
            Assert.Equal(Existing.Split('.').Take(2), FileRevision.Read(oldPath).Split('.').Take(2));
            Assert.Equal("incoming", File.ReadAllText(newPath));
            var published = FileRevision.Read(newPath).Split('.').Take(2);
            Assert.False(Incoming.Split('.').Take(2).SequenceEqual(published));
            if (newRevision is not null) Assert.Equal(newRevision.Split('.').Take(2), published);
            foreach (var path in new[] { Target, Original, Ready, Undo }.Except([oldPath, newPath]))
                Assert.False(File.Exists(path), path);
        }

        internal (string Path, string Revision, string Contents)[] Snapshot() =>
            new[] { Source, Target, Original, Ready, Undo }.Where(File.Exists)
                .Select(path => (path, FileRevision.Read(path), File.ReadAllText(path))).ToArray();

        public void Dispose() => Directory.Delete(Files.Root, recursive: true);
    }

    private static async Task RejectReplaceCommandAsync(Func<Task> call)
    {
        var refused = await Assert.ThrowsAsync<IpcException>(call);
        Assert.NotEqual(IpcErrorKind.Transport, refused.Kind);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalReplaceBindsBothRevisionsAndReplaysTheSameTwoFilesAcrossRestarts(bool nested)
    {
        using var f = new ReplaceFixture(nested);
        var op = f.Operation;
        using (var db = new LocalDatabase(new TransferQueueStore(f.Profile).TicketPrefix(f.Id) + ".queue", readOnly: true))
            Assert.Equal(9, db.Scalar("PRAGMA user_version"));
        Assert.Throws<InvalidDataException>(() => new TransferQueueStore(f.Profile).Claim(f.Id));
        LocalCopyReceipt? published = null;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var before = f.Snapshot();
            var skip = new LocalCopyPilot.SkipChoice(HistoryCommand(), f.Incoming, f.Existing);
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, f.Id, ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, f.Id, epoch, ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SkipReviewedAsync(client, f.Profile, f.Id, epoch, skip, ct));
            await RejectReplaceCommandAsync(() => client.SubmitLocalCopyAsync(op, f.Source, f.Target, ct));
            await RejectReplaceCommandAsync(() => client.SubmitLocalMoveAsync(epoch, op, f.Source, f.Target, f.Incoming, ct));
            await RejectReplaceCommandAsync(() => client.GetLocalCopyConflictAsync(epoch, op, ct));
            await RejectReplaceCommandAsync(() => client.ResolveLocalCopyConflictAsync(epoch, op, skip.CommandId,
                op + "-destination", skip.Version(op), "skip", ct));
            Task Replace(string session, string input, string existing) =>
                client.SubmitLocalReplaceAsync(session, op, f.Source, f.Target, input, existing, ct);
            await RejectReplaceCommandAsync(() => Replace("stale", f.Incoming, f.Existing));
            await RejectReplaceCommandAsync(() => Replace(epoch, f.Existing, f.Existing));
            await RejectReplaceCommandAsync(() => Replace(epoch, f.Incoming, f.Incoming));
            await RejectReplaceCommandAsync(() => client.SubmitLocalReplaceAsync(epoch, op, f.Source, f.Target + ".other",
                f.Incoming, f.Existing, ct));
            // A caller with both current revisions still cannot upgrade an ordinary copy.
            var plain = LocalCopyPilot.ReserveShared(f.Profile, f.Source, f.Target);
            await RejectReplaceCommandAsync(() => client.SubmitLocalReplaceAsync(epoch, plain.ToString("N"),
                f.Source, f.Target, f.Incoming, f.Existing, ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
            Assert.Equal(before, f.Snapshot());

            published = await f.Submit(client, epoch, ct);
            Assert.Equal("completed", published.Status);
            Assert.Equal("published", published.Reason);
            Assert.Equal(f.Incoming, published.SourceRevision);
            Assert.Equal(f.Target, published.Destination);
            Assert.Equal(FileRevision.Read(f.Target), published.Revision);
            Assert.True(published.UndoEligible);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, f.Id, published, ct));
            Assert.Equal("copied", (await client.GetLocalCopyHistoryAsync(epoch, op, ct)).State);
            Assert.Equal(published, await f.Submit(client, epoch, ct));
            f.CheckFiles(f.Original, f.Target, published.Revision);
        }, promotions: 1);

        var receipt = Assert.IsType<LocalCopyReceipt>(published);
        var undo = HistoryCommand();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var result = await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct);
            Assert.Equal("undone", result.State);
            Assert.Equal(result, await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct));
            Assert.Equal(receipt, await f.Submit(client, epoch, ct));
            f.CheckFiles(f.Target, f.Undo, receipt.Revision);
        });
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var redo = HistoryCommand();
            var result = await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct);
            Assert.Equal("restored", result.State);
            Assert.Equal(result, await ApplyHistory(client, epoch, receipt, redo, 1, "redo", ct));
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, undo, 0, "undo", ct)).State);
            Assert.Equal(result, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
            f.CheckFiles(f.Original, f.Target, receipt.Revision);
        });
        f.Files.CheckHistory(1, 1);
    }

    [LocalCopyServiceTheory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("recased")]
    [InlineData("missing")]
    [InlineData("retained")]
    [InlineData("ready")]
    public async Task LocalReplaceRefusesChangedNamesOrOccupiedPrivateStorage(string fault)
    {
        using var f = new ReplaceFixture();
        switch (fault)
        {
            case "source": File.WriteAllText(f.Source, "new selection"); break;
            case "recased": File.Move(f.Target, f.Files.Output("Page.txt")); break;
            case "target":
                File.Move(f.Target, f.Files.Output("removed.txt"));
                File.WriteAllText(f.Target, "original"); // Same bytes, different file.
                break;
            case "missing": File.Move(f.Target, f.Files.Output("removed.txt")); break;
            case "retained": File.WriteAllText(f.Original, "somebody else's retention"); break;
            case "ready": File.WriteAllText(f.Ready, "somebody else's staged file"); break;
        }
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RejectReplaceCommandAsync(() => f.Submit(client, epoch, ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(f.Operation, ct)).State);
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalReplaceNeverOverwritesAnOccupantArrivingDuringTheSwap(bool parked)
    {
        using var f = new ReplaceFixture();
        var cut = parked ? "hold-after-replace-park" : "hold-before-promotion";
        var marker = Path.Combine(f.Profile, parked ? "replace.ready" : "promotion.ready");
        var claimed = parked ? f.Target : f.Ready;
        string? occupant = null;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Submit(client, epoch, ct);
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            if (pending.IsCompleted) await pending;
            Assert.False(pending.IsCompleted);
            // Win the vacant name using create-only access. The worker
            // must neither replace this file nor remove it to roll back.
            using (var file = File.Open(claimed, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write("late occupant"u8);
            occupant = FileRevision.Read(claimed);
            File.Delete(marker);
            var receipt = await pending;
            Assert.Equal("needsReview", receipt.Status);
            Assert.False(receipt.UndoEligible);
        }, promotions: parked ? 1 : 0, cut: cut);

        Assert.Equal("late occupant", File.ReadAllText(claimed));
        Assert.Equal(occupant, FileRevision.Read(claimed));
        Assert.Equal(f.Incoming, FileRevision.Read(f.Source));
        var original = parked ? f.Original : f.Target;
        Assert.Equal(f.Existing.Split('.').Take(2), FileRevision.Read(original).Split('.').Take(2));
        Assert.Equal("original", File.ReadAllText(original));
        if (parked) Assert.Equal("incoming", File.ReadAllText(f.Ready));
        else Assert.False(File.Exists(f.Original));
        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var receipt = await f.Submit(client, epoch, ct);
            Assert.Equal("needsReview", receipt.Status);
            Assert.False(receipt.UndoEligible);
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(false, "retained")]
    [InlineData(false, "target")]
    [InlineData(false, "occupied")]
    [InlineData(true, "retained")]
    [InlineData(true, "target")]
    [InlineData(true, "occupied")]
    public async Task LocalReplaceHistoryValidatesBothFilesAndTheVacantName(bool redo, string fault)
    {
        using var f = new ReplaceFixture();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var receipt = await f.Submit(client, epoch, ct);
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            var prior = await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct);
            var path = fault switch
            {
                "retained" => redo ? f.Undo : f.Original,
                "occupied" => redo ? f.Original : f.Undo,
                _ => f.Target,
            };
            File.WriteAllText(path, "foreign data");
            var before = f.Snapshot();
            await RejectReplaceCommandAsync(() => ApplyHistory(client, epoch, receipt,
                HistoryCommand(), prior.Version, redo ? "redo" : "undo", ct));
            Assert.Equal(before, f.Snapshot());
            Assert.Equal(prior, await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct));
        }, promotions: 1);
    }

    [LocalCopyServiceTheory]
    [InlineData("before-replace-park")]
    [InlineData("after-exchange-park-rename")]
    [InlineData("after-replace-park")]
    [InlineData("before-exchange-publish")]
    [InlineData("after-replace-rename")]
    [InlineData("after-receipt")]
    public async Task LocalReplaceNeverRepeatsAnInterruptedSwap(string cut)
    {
        using var f = new ReplaceFixture();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, promotions: 1, cut: cut);
        var committed = cut == "after-receipt";
        f.CheckFiles(cut == "before-replace-park" ? f.Target : f.Original,
            cut == "after-replace-rename" || committed ? f.Target : f.Ready);
        if (!File.Exists(f.Target)) File.WriteAllText(f.Target, "new occupant");
        var before = f.Snapshot();
        for (int restart = 0; restart < 2; restart++)
        {
            await f.RunAsync(async (client, epoch, ct) =>
            {
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct);
                Assert.Equal(committed ? "completed" : "needsReview", receipt.Status);
                Assert.Equal(committed ? "published" : "interrupted", receipt.Reason);
                Assert.Equal(committed, receipt.UndoEligible);
                Assert.Equal(receipt, await f.Submit(client, epoch, ct));
            });
            Assert.Equal(before, f.Snapshot());
        }
        f.Files.CheckHistory(1, committed ? 1 : 0);
    }

    [LocalCopyServiceTheory]
    [InlineData("DELETE FROM replacement_steps WHERE phase='parked'")]
    [InlineData("UPDATE replacement_steps SET original=replacement WHERE phase='published'")]
    [InlineData("UPDATE replacement_steps SET checksum='missing' WHERE phase='prepared'")]
    public async Task LocalReplaceRequiresAnIntactJournalBeforeUndo(string damage)
    {
        using var f = new ReplaceFixture();
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) => receipt = await f.Submit(client, epoch, ct), promotions: 1);
        using (var db = new LocalDatabase(new TransferQueueStore(f.Profile).TicketPrefix(f.Id) + ".queue"))
            db.Execute(damage);

        var before = f.Snapshot();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RejectReplaceCommandAsync(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
            Assert.Equal(0, (await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct)).Version);
        });
        Assert.Equal(before, f.Snapshot());
    }

    [LocalCopyServiceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalReplaceAbandonedUndoProtectsBothObjectsEvenUnderNewNames(bool original)
    {
        using var f = new ReplaceFixture();
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) => receipt = await f.Submit(client, epoch, ct), promotions: 1);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var error = await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
            Assert.Equal(IpcErrorKind.Transport, error.Kind);
        }, cut: "after-history-park");

        var renamed = f.Files.Input("outside.txt");
        File.Move(original ? f.Original : f.Undo, renamed);
        var target = f.Files.Output("outside.txt");
        var stamp = FileRevision.Read(renamed);
        var move = LocalCopyPilot.ReserveMove(f.Profile, renamed, target, stamp);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await RejectReplaceCommandAsync(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, move, epoch, ct));
            Assert.Equal("proposed", (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, move, ct)).State);
            Assert.Equal(stamp, FileRevision.Read(renamed));
            Assert.False(File.Exists(target));
        });
    }

    // A verified move and a replacement use the same two renames. The
    // expected original and copy positions do not depend on journal replay.
    public static TheoryData<bool, string, bool, bool> InterruptedExchangeStates => new()
    {
        // Redo, interruption, original visible, new copy parked
        { false, "before-history-park", false, false },
        { false, "after-exchange-park-rename", false, true },
        { false, "after-history-park", false, true },
        { false, "before-exchange-publish", false, true },
        { false, "after-history-rename", true, true },
        { true, "before-history-park", true, true },
        { true, "after-exchange-park-rename", false, true },
        { true, "after-history-park", false, true },
        { true, "before-exchange-publish", false, true },
        { true, "after-history-rename", false, false },
    };

    [LocalCopyServiceTheory]
    [MemberData(nameof(InterruptedExchangeStates))]
    public async Task LocalReplaceInterruptedHistoryProtectsEachFileAndBlocksReexecution(
        bool redo, string cut, bool originalVisible, bool copyParked)
    {
        using var f = new ReplaceFixture();
        LocalCopyReceipt? saved = null;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            saved = await f.Submit(client, epoch, ct);
            if (redo) await ApplyHistory(client, epoch, saved, HistoryCommand(), 0, "undo", ct);
        }, promotions: 1);
        var receipt = Assert.IsType<LocalCopyReceipt>(saved);
        var command = HistoryCommand();
        Task Execute(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            ApplyHistory(client, epoch, receipt, command, redo ? 1 : 0, redo ? "redo" : "undo", ct);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => Execute(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, cut: cut);
        f.CheckFiles(originalVisible ? f.Target : f.Original, copyParked ? f.Undo : f.Target, receipt.Revision);
        if (!originalVisible && copyParked) File.WriteAllText(f.Target, "new occupant");
        var before = f.Snapshot();
        for (int restart = 0; restart < 2; restart++)
        {
            await f.RunAsync(async (client, epoch, ct) =>
            {
                Assert.Equal("needsReview", (await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct)).State);
                await RejectReplaceCommandAsync(() => Execute(client, epoch, ct));
                Assert.Equal(receipt, await f.Submit(client, epoch, ct));
            });
            Assert.Equal(before, f.Snapshot());
        }
    }
}
