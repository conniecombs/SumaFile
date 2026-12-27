using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public void FolderReviewDetectsChildChangesEvenWhenTheDirectoryRevisionRepeats()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("folder-review-");
        try
        {
            var source = root.CreateSubdirectory("input").FullName;
            var target = Path.Combine(root.FullName, "output");
            EngineFolderReview Capture() => EngineFolderReview.Capture(source, target, CancellationToken.None);
            var empty = Capture();
            var child = Path.Combine(source, "写真.txt");
            File.WriteAllText(child, "unchanged");
            // Simulate a single timestamp tick without depending on the storage device's clock.
            var added = Capture() with { Revision = empty.Revision };
            Assert.NotEqual(empty, added);
            Assert.Equal(added, Capture() with { Revision = empty.Revision });
            File.Move(child, Path.Combine(source, "renamed.txt"));
            Assert.NotEqual(added, Capture() with { Revision = empty.Revision });
            Assert.Throws<OperationCanceledException>(() =>
                EngineFolderReview.Capture(source, target, new CancellationToken(canceled: true)));
            Assert.False(Directory.Exists(target));
        }
        finally { root.Delete(recursive: true); }
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerFolderCreateConfirmsOneLeafAndProjectsANonReversibleReceipt(bool nested) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input(nested ? @"shelf\写真" : "Books")).FullName;
            var parent = nested ? Directory.CreateDirectory(f.Output("archive")).FullName : route.Output;
            var target = Path.Combine(parent, Path.GetFileName(source));
            var child = Path.Combine(source, "page.txt");
            if (nested) File.WriteAllText(child, "keep in input");
            var original = FileRevision.Read(source);
            var reviews = 0;
            var receipt = Assert.IsType<LocalCopyReceipt>(await route.CreateFolderAsync(source, parent, async review =>
            {
                reviews++;
                Assert.Equal(source, review.Source);
                Assert.Equal(target, review.Destination);
                Assert.False(Directory.Exists(target));
                await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
                return true;
            }, () => true));

            Assert.Equal(1, reviews);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("folderCreated", receipt.Reason);
            Assert.Equal(source, receipt.Source);
            Assert.Equal(target, receipt.Destination);
            Assert.Equal(original, receipt.SourceRevision);
            Assert.Equal(original, FileRevision.Read(source));
            Assert.Equal(FileRevision.Read(target), receipt.Revision);
            Assert.False(receipt.UndoEligible);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            if (nested) Assert.Equal("keep in input", File.ReadAllText(child));
            var id = Guid.ParseExact(receipt.OperationId, "N");
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
            Assert.True(snapshot.Acknowledged);
            Assert.Equal(receipt, snapshot.Receipt);
            f.CheckHistory(1, 0);

            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            await using var desktop = new PilotDesktopController(root, f.Profile, false);
            var entry = Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
            Assert.Equal(id, entry.Id);
            Assert.Equal("Folder created", entry.Status);
            Assert.False(entry.UndoEligible || entry.RedoEligible || entry.CanControl);
            await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.ChangeHistoryAsync(entry, ct));
            Assert.True(Directory.Exists(target));
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerFolderCreateRequiresCurrentConsentBeforeWritingAnyTicket(bool stale) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input("Books")).FullName;
            var current = true;
            var reviews = 0;
            Task<LocalCopyReceipt?> Attempt() => route.CreateFolderAsync(source, route.Output, _ =>
            {
                reviews++;
                current = !stale;
                return Task.FromResult(stale); // Either cancel or confirm a selection that just changed.
            }, () => current);

            if (stale) await Assert.ThrowsAsync<InvalidOperationException>(Attempt);
            else Assert.Null(await Attempt());
            Assert.Equal(1, reviews);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.False(Directory.Exists(f.Output("Books")));
            Assert.True(Directory.Exists(source));
        });

    [LocalEngineTheory]
    [InlineData("source")]
    [InlineData("contents")]
    [InlineData("parent")]
    [InlineData("file")]
    [InlineData("folder")]
    public Task ExplorerFolderCreateRejectsChangedPathsAfterReviewWithoutRetargeting(string drift) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input("books")).FullName;
            var parent = Directory.CreateDirectory(f.Output("archive")).FullName;
            var target = Path.Combine(parent, "books");
            var reviews = 0;
            string? occupant = null;
            await Assert.ThrowsAnyAsync<IOException>(() => route.CreateFolderAsync(source, parent, review =>
            {
                reviews++;
                Assert.Equal(target, review.Destination);
                // The review must release all pins before the UI asks for consent.
                switch (drift)
                {
                    case "source":
                    case "parent":
                        var path = drift == "source" ? source : parent;
                        Directory.Move(path, path + ".original");
                        Directory.CreateDirectory(path);
                        break;
                    case "contents":
                        File.WriteAllText(Path.Combine(source, "new.txt"), "new child");
                        break;
                    case "file":
                        File.WriteAllText(target, "arrived during review");
                        occupant = FileRevision.Read(target);
                        break;
                    case "folder":
                        Directory.CreateDirectory(target);
                        occupant = FileRevision.Read(target);
                        break;
                }
                return Task.FromResult(true);
            }, () => true));
            Assert.Equal(1, reviews);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal(drift == "folder", Directory.Exists(target));
            Assert.Equal(drift == "file", File.Exists(target));
            if (occupant is not null) Assert.Equal(occupant, FileRevision.Read(target));
            if (drift == "contents") Assert.Equal("new child", File.ReadAllText(Path.Combine(source, "new.txt")));
            if (drift == "parent") Assert.Empty(Directory.EnumerateFileSystemEntries(parent + ".original"));
        });
}
