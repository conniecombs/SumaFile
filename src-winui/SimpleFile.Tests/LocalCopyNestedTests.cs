using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(@"..\profile")]
    [InlineData(@"safe\\child")]
    [InlineData(@"child\.")]
    [InlineData("child ")]
    [InlineData(@"child\LPT².txt")]
    [InlineData(@"child\CONOUT$")]
    [InlineData("child:stream")]
    [InlineData(".sumafile-versions")]
    [InlineData(".sumafile-sync-keep")]
    [InlineData("dir/sub")]
    public void NestedCopyRejectsUnqualifiedComponentsBeforeIO(string invalid)
    {
        const string from = @"R:\test\input", to = @"R:\test\output";
        Assert.False(LocalCopyScope.Accepts(from, to, $@"{from}\{invalid}\file", to));
        Assert.False(LocalCopyScope.Accepts(from, to, $@"{from}\file", $@"{to}\{invalid}"));
        Assert.False(LocalCopyScope.Accepts(from, to, $@"{from}2\file", to));
        Assert.False(LocalCopyScope.Accepts(from, to, $@"{from}\file", @"\\server\share"));
    }

    [Fact]
    public void GuardedProposalBindsEverySelectedFieldByNameAndRejectsDrift()
    {
        var folder = Directory.CreateTempSubdirectory("sumafile-proposal-");
        try
        {
            var id = Guid.NewGuid();
            var path = Path.Combine(folder.FullName, "guarded.queue");
            var profile = Path.Combine(folder.FullName, "profile");
            var source = Path.Combine(folder.FullName, "input", "photos", "one.jpg");
            var target = Path.Combine(folder.FullName, "output", "one.jpg");
            LocalCopyPilot.CreateBackgroundProposal(path, id, source, target, "selected", new("from", "to"), false);
            using var db = new LocalDatabase(path);
            var saved = LocalCopyPilot.ReadStoredIntent(db, profile, id);
            Assert.Equal(5, saved.Layout);
            Assert.Equal("selected", saved.Revision);
            Assert.Equal("from", saved.SourceParent);
            Assert.Equal("to", saved.DestinationParent);
            db.Execute("""
                ALTER TABLE proposal RENAME TO original;
                CREATE TABLE proposal AS SELECT selected_revision,destination_parent,source_parent,
                    checksum,accepted,destination,source,id FROM original;
                """);
            Assert.Equal(saved, LocalCopyPilot.ReadStoredIntent(db, profile, id));
            db.Execute("UPDATE proposal SET destination_parent='changed'");
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReadStoredIntent(db, profile, id));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static (ProfileFixture Fixture, string Source, string Target, Guid Id) NestedTicket()
    {
        var f = new ProfileFixture();
        var source = f.Input(@"one\café\leaf.bin");
        var target = f.Output(@"other\📁\leaf.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(source, "nested content");
        File.WriteAllText(f.Output("leaf.bin"), "root sentinel");
        var id = LocalCopyPilot.ReserveShared(f.Profile, source, target);
        return (f, source, target, id);
    }

    [LocalCopyServiceTheory]
    [InlineData(0, 1)]
    [InlineData(4097, 32)]
    [InlineData(1024 * 1024 + 1, 4)]
    public async Task NestedCopyPreservesDataAndTimesAtTheDepthLimit(int length, int depth)
    {
        var f = new ProfileFixture();
        var path = string.Join("\\", Enumerable.Repeat("sub-folder", depth));
        var name = "report-é-🌿.bin";
        var source = f.Input(Path.Combine(path, name));
        var target = f.Output(Path.Combine(path, name));
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(folder);
        var bytes = new byte[length];
        new Random(1208).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        File.SetLastWriteTimeUtc(source, new DateTime(2024, 8, 9, 21, 31, 2, DateTimeKind.Utc));
        var stamp = File.GetLastWriteTimeUtc(source);
        var original = Hash(source);
        if (depth == 32)
        {
            Assert.True(target.Length > 260);
            Assert.Throws<InvalidDataException>(() =>
                LocalCopyPilot.ReserveShared(f.Profile, source, Path.Combine(folder, "extra", name)));
        }
        var id = LocalCopyPilot.ReserveShared(f.Profile, source, target);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal(target, receipt.Destination);
            Assert.True(receipt.UndoEligible);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(target));
            Assert.Equal(original, Hash(target));
        }, ct, shared: true));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(source));
        Assert.Equal(original, Hash(source));
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("source")]
    [InlineData("parent")]
    [InlineData("revision")]
    [InlineData("stream")]
    public async Task NestedCopyRefusesChangedSelectionBeforeAdmission(string change)
    {
        var (f, source, target, id) = NestedTicket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var count = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            if (change is "source" or "parent")
            {
                var folder = Path.GetDirectoryName(change == "source" ? source : target)!;
                Directory.Move(folder, folder + ".saved");
                Directory.CreateDirectory(folder);
                if (change == "source") File.WriteAllText(source, "nested content");
            }
            else if (change == "revision") File.AppendAllText(source, "changed");
            else File.WriteAllText(source + ":additional", "must survive");
            await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.Equal("proposed", (await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct)).State);
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        }, ct, shared: true);
        Assert.Equal(0, count);
        Assert.False(File.Exists(target));
        Assert.Equal("root sentinel", File.ReadAllText(f.Output("leaf.bin")));
        if (change == "stream") Assert.Equal("must survive", File.ReadAllText(source + ":additional"));
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("PRAGMA user_version=4")]
    [InlineData("UPDATE proposal SET source_parent=destination_parent")]
    [InlineData("UPDATE proposal SET selected_revision='edited'")]
    public async Task NestedCopyRejectsTamperedTicketOnBothSides(string sql)
    {
        var (f, source, target, id) = NestedTicket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var path = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
            using (var db = new LocalDatabase(path, ct)) db.Execute(sql);
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReadProposal(f.Profile, id, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(id.ToString("N"), source, target, ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        }, ct, shared: true));
        Assert.False(File.Exists(target));
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData("before-promotion")]
    [InlineData("after-promotion")]
    [InlineData("after-receipt")]
    public async Task NestedCopyCrashReplaysWithoutTouchingOtherEntries(string cut)
    {
        var (f, source, target, id) = NestedTicket();
        var original = Hash(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var published = await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, ct, shared: true);
        Assert.Equal(cut == "before-promotion" ? 0 : 1, published);
        var folder = Path.GetDirectoryName(target)!;
        var existing = Directory.GetFiles(folder).ToDictionary(path => path, Hash);
        if (cut == "before-promotion") Assert.NotEmpty(existing);
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            Assert.Equal(cut == "after-receipt" ? "completed" : "needsReview", receipt.Status);
            Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.Equal(cut == "after-receipt", receipt.UndoEligible);
            var next = f.Input("sibling.txt");
            File.WriteAllText(next, "independent");
            var sibling = LocalCopyPilot.ReserveShared(f.Profile, next, Path.Combine(folder, "sibling.txt"));
            Assert.Equal("completed", (await LocalCopyPilot.SubmitAsync(client, f.Profile, sibling, ct)).Status);
            if (!receipt.UndoEligible)
            {
                Directory.Move(folder, folder + ".renamed");
                var newName = Path.Combine(folder + ".renamed", "leaf.bin");
                var rival = LocalCopyPilot.ReserveShared(f.Profile, source, newName);
                await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, rival, ct));
                Directory.Move(folder + ".renamed", folder);
            }
        }, ct, shared: true));
        foreach (var pair in existing) Assert.Equal(pair.Value, Hash(pair.Key));
        Assert.Equal(original, Hash(source));
        Assert.Equal("root sentinel", File.ReadAllText(f.Output("leaf.bin")));
        if (published == 1) Assert.Equal(original, Hash(target));
        else Assert.False(File.Exists(target));
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedCopyHistoryBindsTheOriginalParentsAcrossRestart(bool replaceFolder)
    {
        var (f, source, target, id) = NestedTicket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var folder = Path.GetDirectoryName(target)!;
        var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        var original = Hash(source);
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            File.WriteAllText(Path.Combine(folder, "sibling"), "untouched");
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal(original, Hash(target));
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
        }, ct, shared: true));
        if (replaceFolder)
        {
            Directory.Move(folder, folder + ".saved");
            Directory.CreateDirectory(folder);
        }
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Task<LocalCopyHistory> Redo() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct);
            if (replaceFolder)
            {
                await Assert.ThrowsAsync<IpcException>(Redo);
                Assert.Equal(original, Hash(kept));
                Assert.False(File.Exists(target));
                Directory.Delete(folder);
                Directory.Move(folder + ".saved", folder);
            }
            Assert.Equal("restored", (await Redo()).State);
            Assert.Equal(original, Hash(target));
        }, ct, shared: true));
        f.CheckHistory(1, 1);
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(folder, "sibling")));
        Assert.Equal("root sentinel", File.ReadAllText(f.Output("leaf.bin")));
        Directory.Delete(f.Root, true);
    }
}
