using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class FolderCreation : IDisposable
    {
        internal ProfileFixture Files { get; } = new();
        internal string Profile => Files.Profile;
        internal readonly string Source, Target, Revision;
        internal readonly Guid Id;
        internal string Operation => Id.ToString("N");

        internal FolderCreation(bool nested = false)
        {
            var name = nested ? @"Shelf\写真" : "Books";
            Source = Directory.CreateDirectory(Files.Input(name)).FullName;
            Target = Files.Output(name);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            if (nested) File.WriteAllText(Path.Combine(Source, "child.txt"), "separate work");
            Revision = FileRevision.Read(Source);
            Id = LocalCopyPilot.ReserveFolder(Profile, Source, Target, Revision);
        }

        internal Task<LocalCopyReceipt> Submit(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitFolderAsync(client, Profile, Id, epoch, ct);

        internal async Task RunAsync(Func<NamedPipeJsonClient, string, CancellationToken, Task> action,
            string? cut = null, bool compact = false)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            Assert.Equal(0, await WithServiceAsync(Profile, Id, cut, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                await action(client, epoch, ct);
            }, ct, shared: true, compact: compact)); // Creating a directory never promotes a staged file.
        }

        public void Dispose() => Directory.Delete(Files.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFolderCreateBindsOneDirectoryWithoutCopyingOrRemovingItsChildren(bool nested)
    {
        using var f = new FolderCreation(nested);
        var queue = new TransferQueueStore(f.Profile);
        using (var db = new LocalDatabase(queue.TicketPrefix(f.Id) + ".queue", readOnly: true))
            Assert.Equal(11, db.Scalar("PRAGMA user_version"));
        Assert.Throws<InvalidDataException>(() => queue.Claim(f.Id));
        LocalCopyReceipt receipt = null!;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, f.Id, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(f.Operation, f.Source, f.Target, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalMoveAsync(epoch, f.Operation,
                f.Source, f.Target, f.Revision, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalFolderAsync("stale", f.Operation,
                f.Source, f.Target, f.Revision, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalFolderAsync(epoch, f.Operation,
                f.Source, f.Target, "stale", ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalFolderAsync(epoch, f.Operation,
                f.Source, f.Target + "x", f.Revision, ct));
            Assert.Equal(0, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
            receipt = await f.Submit(client, epoch, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("folderCreated", receipt.Reason);
            Assert.False(receipt.UndoEligible);
            Assert.Equal(f.Revision, receipt.SourceRevision);
            Assert.Equal(f.Revision, FileRevision.Read(f.Source));
            Assert.Equal(FileRevision.Read(f.Target), receipt.Revision);
            Assert.NotEqual(f.Revision, receipt.Revision);
            Assert.Empty(Directory.EnumerateFileSystemEntries(f.Target));
            if (nested) Assert.Equal("separate work", File.ReadAllText(Path.Combine(f.Source, "child.txt")));
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, f.Id, receipt, ct));
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct));
        });

        // Children legitimately change the directory revision after publication.
        var child = Path.Combine(f.Target, "later.txt");
        File.WriteAllText(child, "keep");
        await f.RunAsync(async (client, epoch, ct) =>
        {
            if (nested) TerminalBody(f.Files, f.Id, 3, 1, true);
            Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct));
            Assert.Equal(receipt, await f.Submit(client, epoch, ct));
            Assert.Equal(3, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
        }, compact: nested);
        Assert.Equal("keep", File.ReadAllText(child));
        f.Files.CheckHistory(1, 0);
    }

    [LocalCopyServiceTheory]
    [InlineData("before-acceptance", false, 0)]
    [InlineData("after-acceptance", false, 1)]
    [InlineData("before-folder-create", false, 1)]
    [InlineData("after-folder-create", true, 1)]
    [InlineData("after-receipt", true, 2)]
    [InlineData("after-ack", true, 3)]
    public async Task LocalFolderCreateNeverRetriesAnInterruptedCreation(string cut, bool created, int watermark)
    {
        using var f = new FolderCreation(nested: true);
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var lost = await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, epoch, ct));
            Assert.Equal(IpcErrorKind.Transport, lost.Kind);
        }, cut);
        Assert.Equal(created, Directory.Exists(f.Target));
        var revision = created ? FileRevision.Read(f.Target) : null;
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, f.Id, ct);
            Assert.Equal(watermark, snapshot.HighWater);
            if (watermark == 0)
            {
                await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyReceiptAsync(f.Operation, ct));
                return;
            }
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, f.Id, ct);
            Assert.Equal(watermark == 1 ? "needsReview" : "completed", receipt.Status);
            Assert.Equal(watermark == 1 ? "interrupted" : "folderCreated", receipt.Reason);
            Assert.Equal(watermark == 1 ? null : revision, receipt.Revision);
            Assert.False(receipt.UndoEligible);
            Assert.Equal(receipt, await f.Submit(client, epoch, ct));
        });
        Assert.Equal(f.Revision, FileRevision.Read(f.Source));
        Assert.Equal(created, Directory.Exists(f.Target));
        if (created) Assert.Equal(revision, FileRevision.Read(f.Target));
        if (watermark > 0) f.Files.CheckHistory(1, 0);
    }

    [LocalCopyServiceTheory]
    [InlineData("source")]
    [InlineData("parent")]
    [InlineData("alias")]
    [InlineData("membership")]
    public async Task LocalFolderCreateRejectsAChangedSelectionBeforeAcceptance(string fault)
    {
        using var f = new FolderCreation(nested: fault != "alias");
        await f.RunAsync(async (client, epoch, ct) =>
        {
            if (fault == "membership")
                File.WriteAllText(Path.Combine(f.Profile, "pilot-member.bin"), "unrecognized");
            else if (fault == "alias")
            {
                Directory.Move(f.Source, f.Source + ".previous");
                Directory.Move(f.Source + ".previous", f.Files.Input("books"));
            }
            else
            {
                var path = fault == "source" ? f.Source : Path.GetDirectoryName(f.Target)!;
                Directory.Move(path, path + ".previous");
                Directory.CreateDirectory(path);
            }
            var error = await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalFolderAsync(
                epoch, f.Operation, f.Source, f.Target, f.Revision, ct));
            Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
            Assert.Equal(0, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
        });
        Assert.False(Directory.Exists(f.Target));
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFolderCreateLeavesALateOccupantUntouched(bool directory)
    {
        using var f = new FolderCreation();
        await f.RunAsync(async (client, epoch, ct) =>
        {
            var pending = f.Submit(client, epoch, ct);
            var marker = Path.Combine(f.Profile, "folder.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            var sentinel = directory ? Path.Combine(Directory.CreateDirectory(f.Target).FullName, "mine.txt") : f.Target;
            File.WriteAllText(sentinel, "foreign contents");
            var occupant = FileRevision.Read(f.Target);
            File.Delete(marker);
            var receipt = await pending;
            Assert.Equal("failed", receipt.Status);
            Assert.Equal("destinationExists", receipt.Reason);
            Assert.False(receipt.UndoEligible);
            Assert.Null(receipt.Revision);
            Assert.Equal(receipt, await f.Submit(client, epoch, ct));
            Assert.Equal(occupant, FileRevision.Read(f.Target));
            Assert.Equal("foreign contents", File.ReadAllText(sentinel));
        }, "hold-before-folder-create");
        f.Files.CheckHistory(1, 0);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("case")]
    [InlineData("file")]
    [InlineData("missing-parent")]
    [InlineData("occupied")]
    [InlineData("membership")]
    public void LocalFolderCreateRejectsInvalidProposalsWithoutCreatingAnyTicket(string fault)
    {
        var f = new ProfileFixture();
        try
        {
            var source = f.Input("Books");
            if (fault == "file") File.WriteAllText(source, "not a directory");
            else Directory.CreateDirectory(source);
            if (fault == "case") source = f.Input("books");
            var target = f.Output(fault switch
            {
                "name" => "Other",
                "missing-parent" => @"missing\Books",
                _ => Path.GetFileName(source),
            });
            if (fault == "occupied") Directory.CreateDirectory(target);
            if (fault == "membership") File.WriteAllText(Path.Combine(f.Profile, "pilot-member.bin"), "unrecognized");
            var error = Record.Exception(() => LocalCopyPilot.ReserveFolder(f.Profile, source, target, FileRevision.Read(source)));
            Assert.True(error is IOException or InvalidDataException, error?.ToString());
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(f.Profile, "transfer-queue")));
            Assert.False(Directory.Exists(f.Output("missing")));
            Assert.Equal(fault == "occupied", Directory.Exists(target));
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }
}
