using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-pair-").FullName;
    private readonly SyncPair _pair;
    private readonly CopyTransport _copies = new();
    private static readonly SyncApproval Approved = new(true, true);

    public SyncPlanTests()
    {
        _pair = new()
        {
            Name = "Photo archive",
            Left = Directory.CreateDirectory(Path.Combine(_root, "left")).FullName,
            Right = Directory.CreateDirectory(Path.Combine(_root, "right")).FullName,
        };
    }

    private sealed class CopyTransport : ISyncTransport
    {
        public int Copies;
        public Action? After;
        public Action<SyncCheckpoint>? OnCheckpoint;
        public void Checkpoint(SyncCheckpoint step) => OnCheckpoint?.Invoke(step);
        public Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root,
            SyncControl control, IProgress<ProgressUpdate>? progress, CancellationToken token)
        {
            List<TransferResult> result = [];
            foreach (var item in files)
            {
                Assert.Equal("create-only", item.Action);
                Assert.True(SyncPaths.Under(item.Destination, root));
                token.ThrowIfCancellationRequested();
                File.Copy(item.Source, item.Destination, overwrite: false);
                result.Add(new() { Source = item.Source, Destination = item.Destination, Revision = FileRevision.Read(item.Destination) });
                Copies++;
            }
            After?.Invoke();
            return Task.FromResult<IReadOnlyList<TransferResult>>(result);
        }
        public Task<string?> RecycleAsync(string path) => throw new NotSupportedException();
    }

    private string Left(string relative) => Path.Combine(_pair.Left, relative);
    private string Right(string relative) => Path.Combine(_pair.Right, relative);
    private static void Write(string path, string value = "picture")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }
    private Task<SyncPlan> Preview(SyncPair? pair = null) => SyncPlan.PreviewAsync(pair ?? _pair, profile: _root);
    private async Task<SyncReport> Run(SyncPair? pair = null)
    {
        using var plan = await Preview(pair);
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.True(report.Failed == 0, string.Join(", ", report.Problems.Select(x => x.Error)));
        return report;
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task FirstTwoWayNeverDeletesAndUnchangedPairDoesNoWork()
    {
        Write(Left(@"holiday\one.jpg"));
        Write(Right("two.jpg"));
        Write(Left("three.jpg"));
        Write(Right("three.jpg"), "1234567");
        File.SetLastWriteTimeUtc(Right("three.jpg"), DateTime.UtcNow.AddDays(-1));
        using (var plan = await Preview())
        {
            Assert.Equal(0, plan.Summary.Deletes);
            Assert.Equal(1, plan.Summary.SameSize);
            Assert.Equal(0, plan.Summary.Conflicts);
            Assert.Equal(2, plan.Summary.ToRight);
            Assert.Equal(1, plan.Summary.ToLeft);
            Assert.Equal("three.jpg", Assert.Single(await plan.PageAsync(SyncGroup.OtherTime)).Path);
            Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        }
        Assert.Equal("1234567", File.ReadAllText(Right("three.jpg")));
        Assert.Equal("picture", File.ReadAllText(Right(@"holiday\one.jpg")));
        Assert.Equal("picture", File.ReadAllText(Left("two.jpg")));
        Assert.Equal(2, _copies.Copies);
        using var again = await Preview();
        Assert.True(again.HasHistory);
        Assert.Equal(0, again.Summary.Changes);
    }

    [Fact]
    public async Task MirrorReplacesAndDeletesUsingRestorableVersions()
    {
        Write(Left("one.txt"), "new");
        Write(Right("one.txt"), "the former version");
        Write(Right("gone.txt"), "old");
        var pair = _pair with { Mode = SyncMode.MirrorToRight };
        using (var plan = await Preview(pair))
        {
            Assert.True(plan.Summary.DeletionWarning);
            Assert.Equal(1, plan.Summary.Replacements);
            await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, new(), new()));
            var report = await plan.ExecuteAsync(_copies, Approved, new());
            Assert.Equal(2, report.Versioned);
            Assert.Empty(report.Problems);
        }
        Assert.Equal("new", File.ReadAllText(Right("one.txt")));
        Assert.False(File.Exists(Right("gone.txt")));
        var versions = await SyncPlan.VersionsAsync(pair, profile: _root);
        Assert.Equal(2, versions.Count);
        var restored = await SyncPlan.RestoreAsync(pair, versions.Single(v => v.Relative == "one.txt").Id, _root);
        Assert.Equal("the former version", File.ReadAllText(restored));
        Assert.NotEqual(Right("one.txt"), restored);
        Assert.Equal("new", File.ReadAllText(Right("one.txt")));
        Assert.Single(await SyncPlan.VersionsAsync(pair, profile: _root));
    }

    [Fact]
    public async Task ChangedSincePreviewIsNotReplacedAndDeletesStopAfterCopyFailure()
    {
        Write(Left("album.txt"), "new");
        Write(Right("album.txt"), "old stuff");
        Write(Right("only.txt"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        Write(Right("album.txt"), "edited in another app");
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(2, report.Failed);
        Assert.Equal("edited in another app", File.ReadAllText(Right("album.txt")));
        Assert.True(File.Exists(Right("only.txt")));
    }

    [Fact]
    public async Task ChangesWhileStagingLeaveTheDestinationAlone()
    {
        Write(Left("album.txt"), "new");
        Write(Right("album.txt"), "old stuff");
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        _copies.After = () => Write(Left("album.txt"), "updated after staging");
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Failed);
        Assert.Equal("old stuff", File.ReadAllText(Right("album.txt")));
        Assert.Single(Directory.GetFiles(_pair.Right));
    }

    [Fact]
    public async Task ANewDecisionInvalidatesTheWholeDisplayedBatchEvenWhenTheClickedRowIsUnchanged()
    {
        foreach (var file in new[] { "one.txt", "two.txt" })
        {
            Write(Left(file), "left");
            Write(Right(file), "other version");
        }
        using var plan = await Preview();
        var page = await plan.PageAsync(SyncGroup.Conflicts);
        var summary = plan.Summary;
        await plan.DecideReviewedAsync(page[0], summary, SyncAction.Skip);
        await Assert.ThrowsAsync<SyncReviewChangedException>(() =>
            plan.DecideReviewedAsync(page[1], summary, SyncAction.CopyLeft, forRemaining: true));
        await Assert.ThrowsAsync<SyncReviewChangedException>(() =>
            plan.DecideReviewedAsync(page[0], plan.Summary, SyncAction.CopyRight));
        Assert.Equal(1, plan.Summary.Conflicts);
        Assert.Equal(1, plan.Summary.Skipped);
        Assert.Equal(0, plan.Summary.Actions);
    }

    [Fact]
    public async Task AFileChangedBeforeADecisionRequiresAFreshComparison()
    {
        Write(Left("item.txt"), "left");
        Write(Right("item.txt"), "other version");
        using (var plan = await Preview())
        {
            var row = Assert.Single(await plan.PageAsync(SyncGroup.Conflicts));
            Write(Right("item.txt"), "edited since preview");
            await Assert.ThrowsAsync<SyncReviewChangedException>(() =>
                plan.DecideReviewedAsync(row, plan.Summary, SyncAction.CopyRight));
            Assert.Equal(1, plan.Summary.Conflicts);
            Assert.Equal("edited since preview", File.ReadAllText(Right("item.txt")));
        }
        using var fresh = await Preview();
        await fresh.DecideReviewedAsync(Assert.Single(await fresh.PageAsync()), fresh.Summary, SyncAction.KeepBoth);
        Assert.Equal(0, fresh.Summary.Conflicts);
    }

    [Fact]
    public async Task SkipIsRememberedAsUnresolvedAndDefaultsCanBeChangedForAll()
    {
        for (int i = 0; i < 8; i++)
        {
            Write(Left($"conflict{i}.dat"), "left");
            Write(Right($"conflict{i}.dat"), "other version");
        }
        using (var plan = await Preview())
        {
            var page = await plan.PageAsync(SyncGroup.Conflicts, "CONFLICT", 4, 3);
            Assert.Equal(3, page.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, Approved, new()));
            await plan.DecideAsync(page[0].Id, SyncAction.Skip);
            await plan.DecideAsync(page[1].Id, SyncAction.CopyRight, true);
            Assert.Equal(0, plan.Summary.Conflicts);
            Assert.Equal(7, plan.Summary.ToRight);
            Assert.Equal(1, plan.Summary.Skipped);
            Assert.Equal(7, (await plan.ExecuteAsync(_copies, Approved, new())).Completed);
        }
        using var again = await Preview();
        Assert.Equal(1, again.Summary.Conflicts);
        Assert.Equal(1, again.Summary.Changes);
    }

    [Fact]
    public async Task KeepBothCopiesBothNamesToBothSidesAndRecordsThem()
    {
        Write(Left("a.jpg"), "left");
        Write(Right("a.jpg"), "right");
        using (var plan = await Preview())
        {
            var row = Assert.Single(await plan.PageAsync());
            await plan.DecideAsync(row.Id, SyncAction.KeepBoth);
            var result = await plan.ExecuteAsync(_copies, Approved, new());
            Assert.Equal(0, result.Failed);
        }
        Assert.Equal(["left", "right"], Directory.GetFiles(_pair.Left).Select(File.ReadAllText).Order());
        Assert.Equal(["left", "right"], Directory.GetFiles(_pair.Right).Select(File.ReadAllText).Order());
        using var again = await Preview();
        Assert.Equal(0, again.Summary.Changes);
    }

    [Fact]
    public async Task AnEmptyOrUnavailableRootCannotSilentlyEraseAPair()
    {
        Write(Right("only.txt"));
        using (var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight }))
        {
            Assert.True(plan.Summary.EmptyWarning);
            await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, new(false, true), new()));
            Assert.True(File.Exists(Right("only.txt")));
        }
        Directory.Delete(_pair.Left);
        await Assert.ThrowsAnyAsync<IOException>(() => Preview());
        Assert.True(File.Exists(Right("only.txt")));
    }

    [Fact]
    public async Task RemovedFolderWithAnEditedDescendantRecreatesItsParents()
    {
        Write(Left(@"trip\sub\image.png"));
        await Run();
        Directory.Delete(Left("trip"), recursive: true);
        Write(Right(@"trip\sub\image.png"), "modified picture");
        await Run();
        Assert.Equal("modified picture", File.ReadAllText(Left(@"trip\sub\image.png")));
    }

    [Fact]
    public async Task EmptySubfolderOnFirstMirrorNeedsApprovalEvenIfTheRootLooksPopulated()
    {
        Directory.CreateDirectory(Left("remote"));
        Write(Left("other"));
        Write(Right(@"remote\important"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        Assert.True(plan.Summary.EmptyWarning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, new(false,true), new()));
        Assert.True(File.Exists(Right(@"remote\important")));
    }

    [Fact]
    public async Task ProtectedEmptySubtreeCannotCreateDeletions()
    {
        Write(Left(@"trip\image.png"));
        var pair = _pair with { Mode = SyncMode.MirrorToRight };
        await Run(pair);
        File.Delete(Left(@"trip\image.png"));
        using var plan = await Preview(pair);
        Assert.Equal(1, plan.Summary.Blocked);
        Assert.Equal(0, plan.Summary.Deletes);
        await plan.ExecuteAsync(_copies, Approved, new());
        Assert.True(File.Exists(Right(@"trip\image.png")));
    }

    [Fact]
    public async Task SelectionMirrorNeverTouchesOtherSiblings()
    {
        Write(Left(@"trip\image.png"));
        Write(Left(@"work\file.txt"));
        Write(Right(@"trip\extra.png"));
        Write(Right("untouched.txt"));
        await Run(_pair with { Mode = SyncMode.MirrorToRight, Selection = ["trip"] });
        Assert.True(File.Exists(Right("untouched.txt")));
        Assert.True(File.Exists(Right(@"trip\image.png")));
        Assert.False(File.Exists(Right(@"trip\extra.png")));
        Assert.False(Directory.Exists(Right("work")));
    }

    [Fact]
    public async Task ExclusionsLinksAndWorkingFilesAreNeverFollowedOrRemoved()
    {
        Write(Left("a.tmp"));
        Write(Left(@".sumafile-versions\old.dat"));
        Write(Left(".a.dat.cc55.sumafile-partial"));
        Write(Left("original.dat"));
        Write(Right(@"node_modules\one.dat"));
        var outside = Path.Combine(_root, "outside");
        Write(Path.Combine(outside, "untouched.dat"));
        try { Directory.CreateSymbolicLink(Left("loop"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        await Run(_pair with { Mode = SyncMode.MirrorToRight, IncludeHidden = true, Exclude = @"*.tmp;node_modules\" });
        Assert.Single(Directory.GetFiles(_pair.Right));
        Assert.True(File.Exists(Right(@"node_modules\one.dat")));
        Assert.False(Directory.Exists(Right("loop")));
        Assert.True(File.Exists(Path.Combine(outside, "untouched.dat")));
    }

    [Fact]
    public async Task PauseAndCancelCanBeFollowedByAFreshPlan()
    {
        Write(Left("a.txt"));
        var gate = new SyncControl();
        await gate.SetPausedAsync(true);
        using (var plan = await Preview())
        {
            using var cancellation = new CancellationTokenSource();
            var task = plan.ExecuteAsync(_copies, Approved, gate, token: cancellation.Token);
            Assert.False(task.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(File.Exists(Right("a.txt")));
        }
        await Run();
        Assert.True(File.Exists(Right("a.txt")));
    }

    [Fact]
    public async Task EditedFileWinsOverDeletionAndModeChangeResetsHistory()
    {
        Write(Left("a.txt"));
        await Run();
        File.Delete(Left("a.txt"));
        Write(Right("a.txt"), "other version");
        await Run();
        Assert.Equal("other version", File.ReadAllText(Left("a.txt")));
        using var changed = await Preview(_pair with { Mode = SyncMode.MirrorToLeft });
        Assert.False(changed.HasHistory);
    }

    [Fact]
    public async Task PermanentOptionRequiresAnIndependentConfirmation()
    {
        Write(Right("remove.txt"));
        using var plan = await Preview(_pair with { Permanent = true, Mode = SyncMode.MirrorToRight });
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.True(File.Exists(Right("remove.txt")));
    }

    [Fact]
    public void RejectsOverlappingAndEscapingPaths()
    {
        Assert.Throws<InvalidDataException>(() => (_pair with { Right = Left("sub") }).Normalize());
        foreach (var unsafeName in new[] { "", "..", @"..\outside", @"c:\outside", "bad:stream", "a.", "COM1.txt" })
            Assert.Throws<InvalidDataException>(() => SyncPaths.Resolve(_pair.Left, unsafeName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileReplacingFolderRetiresOnlyReviewedChildren(bool twoWay)
    {
        Write(Right(@"album\2012\one.jpg"));
        var pair = twoWay ? _pair : _pair with { Mode = SyncMode.MirrorToRight };
        if (twoWay)
        {
            await Run();
            Directory.Delete(Left("album"), true);
        }
        Write(Left("album"), "now a file");
        using (var plan = await Preview(pair))
        {
            Assert.Equal(2, plan.Summary.DeleteRight);
            var owner = (await plan.PageAsync()).Single(r => r.Path == "album");
            var child = (await plan.PageAsync()).Single(r => r.Path.EndsWith("one.jpg", StringComparison.Ordinal));
            Assert.Equal(owner.Id, child.ParentDecision);
            Assert.False(child.CanReview);
            await plan.DecideAsync(owner.Id, SyncAction.Skip);
            Assert.Equal(0, plan.Summary.Actions);
            await plan.DecideAsync(owner.Id, owner.Original);
            Assert.Equal(3, plan.Summary.Actions);
            var done = await plan.ExecuteAsync(_copies, Approved, new());
            Assert.True(done.Failed == 0, string.Join(", ", done.Problems.Select(p => p.Error)));
            Assert.Equal(3, done.Versioned);
        }
        Assert.Equal("now a file", File.ReadAllText(Right("album")));
        Assert.Equal(0, (await Run(pair)).Completed);
    }

    [Fact]
    public async Task TwoWayTypeChangeAndEditedDescendantRequireAChoice()
    {
        Write(Right(@"album\one.jpg"));
        await Run();
        Directory.Delete(Left("album"), true);
        Write(Left("album"), "now a file");
        Write(Right(@"album\one.jpg"), "edited while the other side changed");
        using var plan = await Preview();
        var owner = Assert.Single(await plan.PageAsync(SyncGroup.Conflicts));
        Assert.Equal(0, plan.Summary.Actions);
        await plan.DecideAsync(owner.Id, SyncAction.CopyLeft, true);
        Assert.Equal(2, plan.Summary.ToLeft);
        Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        Assert.Equal("edited while the other side changed", File.ReadAllText(Left(@"album\one.jpg")));
    }

    [Fact]
    public async Task SkippedFolderKeepsEarlierChoicesAndSkippedChildPreservesParent()
    {
        Write(Left("anchor"));
        Write(Right(@"album\one.jpg"));
        Write(Right(@"album\two.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        var rows = await plan.PageAsync();
        var parent = rows.Single(r => r.Path == "album");
        var child = rows.Single(r => r.Path.EndsWith("one.jpg", StringComparison.Ordinal));
        await plan.DecideAsync(parent.Id, SyncAction.Skip);
        Assert.Equal(3, plan.Summary.Skipped);
        await plan.DecideAsync(parent.Id, parent.Original);
        await plan.DecideAsync(child.Id, SyncAction.Skip);
        Assert.Equal(2, plan.Summary.Skipped);
        Assert.Equal(1, plan.Summary.Deletes);
        Assert.False((await plan.PageAsync()).Single(r => r.Path == "album").CanReview);
        Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        Assert.True(File.Exists(Right(@"album\one.jpg")));
        Assert.False(File.Exists(Right(@"album\two.jpg")));
    }

    [Fact]
    public async Task ExcludedContentsPreventChangingTheirParentIntoAFile()
    {
        Write(Left("album"), "new");
        Write(Right(@"album\keep.tmp"));
        Write(Right(@"album\one.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, Exclude = "*.tmp" });
        Assert.Equal(0, plan.Summary.Actions);
        Assert.Equal(1, plan.Summary.Blocked);
        await plan.ExecuteAsync(_copies, Approved, new());
        Assert.True(File.Exists(Right(@"album\one.jpg")));
        Assert.True(File.Exists(Right(@"album\keep.tmp")));
    }

    [Fact]
    public async Task RemainingTimeDifferencesDoNotChangeReviewedDecisions()
    {
        foreach (var name in new[] { "one", "two", "three" })
        {
            Write(Left(name));
            Write(Right(name));
            File.SetLastWriteTimeUtc(Right(name), DateTime.UtcNow.AddDays(-3));
        }
        using var plan = await Preview();
        var rows = await plan.PageAsync(SyncGroup.OtherTime);
        await plan.DecideAsync(rows[0].Id, SyncAction.Skip);
        await plan.DecideAsync(rows[1].Id, SyncAction.CopyRight);
        await plan.DecideAsync(rows[2].Id, SyncAction.CopyLeft, true);
        Assert.Equal(1, plan.Summary.Skipped);
        Assert.Equal(1, plan.Summary.ToRight);
        Assert.Equal(1, plan.Summary.ToLeft);
    }

    [Fact]
    public async Task AbandonedPreviewWithOtherSettingsKeepsExistingTwoWayDecisions()
    {
        Write(Left("keep.txt"));
        Write(Left("removed.txt"));
        await Run();
        File.Delete(Left("removed.txt"));
        using (var changed = await Preview(_pair with { Exclude = "*.txt" })) Assert.False(changed.HasHistory);
        using (var changed = await Preview(_pair with { Mode = SyncMode.MirrorToLeft })) Assert.False(changed.HasHistory);
        using var original = await Preview();
        Assert.True(original.HasHistory);
        Assert.Equal(1, original.Summary.DeleteRight);
        Assert.Equal(0, original.Summary.ToLeft);
    }

    [Fact]
    public async Task BulkTreatAsMatchNeverAcknowledgesDifferentFilesOrTypeConflicts()
    {
        Write(Left("time.jpg"));
        Write(Right("time.jpg"));
        File.SetLastWriteTimeUtc(Left("time.jpg"), DateTime.UtcNow.AddDays(-5));
        Write(Left("both.txt"), "hello");
        Write(Right("both.txt"), "world!");
        Write(Left("folder"), "file");
        Write(Right(@"folder\child.txt"));
        using var plan = await Preview();
        var time = Assert.Single(await plan.PageAsync(SyncGroup.OtherTime));
        await plan.DecideAsync(time.Id, SyncAction.Conflict);
        Assert.Equal(3, plan.Summary.Conflicts);
        await plan.DecideAsync(time.Id, SyncAction.SameSize, forRemaining: true);
        Assert.Equal(2, plan.Summary.Conflicts);
        Assert.Equal(1, plan.Summary.SameSize);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.Equal("world!", File.ReadAllText(Right("both.txt")));
    }

    [Fact]
    public async Task ReplacingTheRootAtTheSamePathInvalidatesAReviewedMirror()
    {
        Write(Left("present.txt"));
        Write(Right("only.txt"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        Directory.Move(_pair.Left, Path.Combine(_root, "old-location"));
        Write(Left("replacement.txt"));
        await Assert.ThrowsAsync<IOException>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.True(File.Exists(Right("only.txt")));
        Assert.Equal(0, _copies.Copies);
    }

    [Fact]
    public async Task SuddenlyEmptySourceCannotAuthorizeDeletesEvenWhenOldItemsWereMatched()
    {
        Write(Left("anchor.txt"));
        Write(Right("anchor.txt"));
        Write(Right("only.txt"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        File.Delete(Left("anchor.txt"));
        Directory.CreateDirectory(Left(".sumafile-versions"));
        await Assert.ThrowsAsync<IOException>(() => plan.ExecuteAsync(_copies, Approved, new()));
        Assert.True(File.Exists(Right("only.txt")));
    }

    [Theory]
    [InlineData(SyncMode.MirrorToRight, true, false)]
    [InlineData(SyncMode.MirrorToLeft, false, false)]
    [InlineData(SyncMode.MirrorToRight, false, true)]
    [InlineData(SyncMode.MirrorToLeft, true, true)]
    public async Task APreviewedAlbumThatDisappearsOrEmptiesCannotAuthorizeDeletes(SyncMode mode, bool missing, bool nested)
    {
        var source = mode == SyncMode.MirrorToRight ? _pair.Left : _pair.Right;
        var backup = mode == SyncMode.MirrorToRight ? _pair.Right : _pair.Left;
        foreach (var side in new[] { source, backup })
        {
            Write(Path.Combine(side, "unrelated.txt"));
            Write(Path.Combine(side, "album", "image.jpg"));
        }
        var extra = Path.Combine(backup, "album", nested ? @"old\extra.jpg" : "extra.jpg");
        Write(extra, "save me");
        using var plan = await Preview(_pair with { Mode = mode, SizeOnly = true });
        Assert.Equal(nested ? 2 : 1, plan.Summary.Deletes);
        Assert.False(plan.Summary.EmptyWarning);
        if (missing) Directory.Move(Path.Combine(source, "album"), Path.Combine(_root, "offline"));
        else File.Delete(Path.Combine(source, "album", "image.jpg"));

        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(plan.Summary.Deletes, report.Failed);
        Assert.Equal("save me", File.ReadAllText(extra));
        Assert.Equal(0, report.Versioned);
    }

    [Fact]
    public async Task EmptyMountAfterTheLastCopyStopsTheFirstDeletion()
    {
        Write(Left("fresh.jpg"));
        Write(Right("saved.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        _copies.OnCheckpoint = step =>
        {
            if (step == SyncCheckpoint.Recorded) File.Delete(Left("fresh.jpg"));
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Completed);
        Assert.Equal(1, report.Failed);
        Assert.True(File.Exists(Right("saved.jpg")));
        Assert.True(File.Exists(Right("fresh.jpg")));
    }

    [Fact]
    public async Task LossOfAReviewedParentStopsEvenTheNextFileInTheSameBatch()
    {
        Write(Left(@"album\anchor.jpg"));
        Write(Right(@"album\anchor.jpg"));
        Write(Right(@"album\a.jpg"));
        Write(Right(@"album\b.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, SizeOnly = true });
        _copies.OnCheckpoint = step =>
        {
            if (step == SyncCheckpoint.MovedToVersions && Directory.Exists(Left("album")))
                Directory.Move(Left("album"), Path.Combine(_root, "offline"));
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Completed);
        Assert.Equal(1, report.Failed);
        Assert.True(File.Exists(Right(@"album\b.jpg")));
    }

    [Fact]
    public async Task ASourceThatEmptiesBetweenTwoDeletesCannotAuthorizeTheSecond()
    {
        Write(Left(@"album\anchor.jpg"));
        Write(Right(@"album\anchor.jpg"));
        Write(Right(@"album\a.jpg"));
        Write(Right(@"album\b.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, SizeOnly = true });
        _copies.OnCheckpoint = step =>
        {
            if (step == SyncCheckpoint.MovedToVersions) File.Delete(Left(@"album\anchor.jpg"));
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Completed);
        Assert.Equal(1, report.Failed);
        Assert.True(File.Exists(Right(@"album\b.jpg")));
    }

    [Fact]
    public async Task TwoWayCanDeleteTheLastFileOnBothSidesAsReviewed()
    {
        Write(Left(@"album\first.jpg"));
        Write(Left(@"album\last.jpg"));
        await Run();
        File.Delete(Left(@"album\last.jpg"));
        File.Delete(Right(@"album\first.jpg"));
        using var plan = await Preview();
        Assert.Equal(1, plan.Summary.DeleteLeft);
        Assert.Equal(1, plan.Summary.DeleteRight);
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(2, report.Completed);
        Assert.Equal(0, report.Failed);
        Assert.Empty(Directory.GetFiles(Left("album")));
        Assert.Empty(Directory.GetFiles(Right("album")));
    }

    [Fact]
    public async Task ExplicitApprovalOfAPreviouslyEmptyAlbumIsStillHonored()
    {
        Directory.CreateDirectory(Left("album"));
        Write(Right(@"album\extra.jpg"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        Assert.True(plan.Summary.EmptyWarning);
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(0, report.Failed);
        Assert.Equal(1, report.Completed);
        Assert.Empty(Directory.GetFiles(Right("album")));
    }

    [Fact]
    public async Task AWholeTreeAlreadyAbsentAtPreviewCanStillBeRemovedWithApproval()
    {
        Write(Left("anchor.jpg"));
        Write(Right("anchor.jpg"));
        Write(Right(@"old\sub\extra.jpg"));
        var report = await Run(_pair with { Mode = SyncMode.MirrorToRight, SizeOnly = true });
        Assert.Equal(3, report.Completed);
        Assert.False(Directory.Exists(Right("old")));
        Assert.Equal(3, report.Versioned);
    }

    [Fact]
    public async Task HistoryCanRecoverOnlyTheSelectedRunAfterAOneOffMirror()
    {
        var pair = _pair with { Mode = SyncMode.MirrorToRight };
        var journal = new OperationJournal(Path.Combine(_root, "journal.jsonl"));
        Write(Left("file.txt"), "original");
        Write(Right("file.txt"), "older");
        using (var plan = await Preview(pair)) await plan.ExecuteAsync(_copies, Approved, new(), journal: journal);
        Write(Left("file.txt"), "newest version");
        using (var plan = await Preview(pair)) await plan.ExecuteAsync(_copies, Approved, new(), journal: journal);
        var entries = OperationHistory.Load(journal, []);
        Assert.Equal(2, OperationHistory.Filter(entries, "sumafile-versions", "completed").Count);
        var undo = entries.Last();
        Assert.False(undo.Retryable);
        Assert.Equal(1, undo.Detail!.Sync!.Versioned);
        Assert.Equal(0, undo.Detail.Sync.Permanent);
        Assert.Equal(pair.Id, undo.VersionsPair!.Id);
        var oldest = Assert.Single(await SyncPlan.VersionsAsync(undo.VersionsPair, profile: _root, run: undo.Detail.Sync.Run));
        Assert.Equal(2, (await SyncPlan.VersionsAsync(pair, profile: _root)).Count);
        await Assert.ThrowsAsync<IOException>(() => SyncPlan.RestoreAsync(pair, oldest.Id, _root, "different"));
        var restored = await SyncPlan.RestoreAsync(pair, oldest.Id, _root, oldest.Stored);
        Assert.Equal("older", File.ReadAllText(restored));
        Assert.Equal("newest version", File.ReadAllText(Right("file.txt")));
        Assert.Empty(await SyncPlan.VersionsAsync(undo.VersionsPair, profile: _root, run: undo.Detail.Sync.Run));
        Assert.Single(await SyncPlan.VersionsAsync(pair, profile: _root));
    }

    [Fact]
    public async Task CompletingAnOldSyncCannotRecreateAnEditedOrRemovedPair()
    {
        var settings = new FakeSettings();
        await SyncPair.MarkRanAsync(settings, _pair, default);
        Assert.Empty(settings.Written);
        settings.Values[SyncPair.SettingKey] = System.Text.Json.JsonSerializer.Serialize(new[] { _pair with { Exclude = "*.jpg" } });
        await SyncPair.MarkRanAsync(settings, _pair, default);
        Assert.Empty(settings.Written);
        settings.Values[SyncPair.SettingKey] = System.Text.Json.JsonSerializer.Serialize(new[] { _pair with { Name = "Renamed" } });
        await SyncPair.MarkRanAsync(settings, _pair, default);
        settings.Values[SyncPair.SettingKey] = settings.Written[SyncPair.SettingKey];
        var current = Assert.Single(await SyncPair.ReadAsync(settings));
        Assert.NotNull(current.LastRun);
        Assert.Equal("Renamed", current.Name);
    }

    [Fact]
    public async Task KeepBothDetectsSameLengthEditToConflictCopyAndPreservesTheTwoOriginals()
    {
        Write(Left("one.txt"), "left");
        Write(Right("one.txt"), "right");
        using var plan = await Preview();
        await plan.DecideAsync(Assert.Single(await plan.PageAsync()).Id, SyncAction.KeepBoth);
        _copies.After = () =>
        {
            if (_copies.Copies == 2)
            {
                var conflict = Directory.GetFiles(_pair.Left, ".sumafile-sync-*.tmp").Single();
                Write(conflict, "other");
                File.SetLastWriteTimeUtc(conflict, DateTime.UtcNow.AddDays(-3));
            }
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Failed);
        Assert.Equal(0, report.Completed);
        Assert.Equal("left", File.ReadAllText(Left("one.txt")));
        Assert.Equal("right", File.ReadAllText(Right("one.txt")));
        Assert.Empty(Directory.GetFiles(_pair.Left, "*conflict*"));
        Assert.Equal("other", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Left, ".sumafile-sync-*.tmp"))));
        Assert.Single(Directory.GetFiles(_pair.Right));
    }

    [Fact]
    public async Task KeepBothCancellationBeforePublishDoesNotRenameEitherOriginal()
    {
        Write(Left("one.txt"), "left");
        Write(Right("one.txt"), "right");
        using var plan = await Preview();
        await plan.DecideAsync(Assert.Single(await plan.PageAsync()).Id, SyncAction.KeepBoth);
        using var stop = new CancellationTokenSource();
        _copies.After = () => { if (_copies.Copies == 2) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.ExecuteAsync(_copies, Approved, new(), token: stop.Token));
        Assert.Equal("left", File.ReadAllText(Left("one.txt")));
        Assert.Equal("right", File.ReadAllText(Right("one.txt")));
        Assert.Single(Directory.GetFiles(_pair.Right));
    }

    [Fact]
    public async Task SavingAnUnsavedComparisonKeepsDecisionsAndReusesTheInventoryUnderANewId()
    {
        var settings = new FakeSettings();
        var original = _pair with { LastRun = DateTimeOffset.UtcNow.AddDays(-1) };
        settings.Values[SyncPair.SettingKey] = System.Text.Json.JsonSerializer.Serialize(new[] { original });
        Write(Left("left-only.jpg"));
        Write(Right("right-only.jpg"));
        Write(Left("ignore.jpg"));
        Write(Left("time.jpg"));
        Write(Right("time.jpg"), "1234567");
        File.SetLastWriteTimeUtc(Right("time.jpg"), DateTime.UtcNow.AddDays(-3));
        var preview = await SyncPlan.PreviewAsync(original, profile: _root, oneOff: true);
        var other = preview.Pair;
        using (preview)
        {
            Assert.True(preview.CanSavePair);
            Assert.Null(other.LastRun);
            Assert.NotEqual(original.Id, other.Id);
            Assert.True(preview.Summary.NeedsReview);
            Assert.False(preview.Summary.CanStartImmediately);
            Assert.Equal(SyncGroup.Proposed, preview.Summary.InitialGroup);
            var planned = await preview.PageAsync(SyncGroup.Proposed);
            Assert.Equal(3, planned.Count);
            Assert.DoesNotContain(planned, row => row.Path == "time.jpg");
            await preview.DecideAsync(planned.Single(r => r.Path == "ignore.jpg").Id, SyncAction.Skip);
            Assert.Equal(2, preview.Count(SyncGroup.Proposed));
            Assert.Single(await preview.PageAsync(SyncGroup.Proposed, offset: 1));
            // The scan is complete. Saving cannot introduce new actions.
            Write(Left("appeared-after-preview.jpg"));
            await preview.SavePairAsync(settings);
            Assert.False(preview.CanSavePair);
            Assert.Equal(2, (await preview.PageAsync(SyncGroup.Proposed)).Count);
            Assert.Equal("ignore.jpg", Assert.Single(await preview.PageAsync(SyncGroup.Skipped)).Path);
            Assert.Equal(0, (await preview.ExecuteAsync(_copies, Approved, new())).Failed);
        }
        settings.Values[SyncPair.SettingKey] = settings.Written[SyncPair.SettingKey];
        Assert.Equal([original, other], await SyncPair.ReadAsync(settings));
        Assert.False(File.Exists(Right("appeared-after-preview.jpg")));
        Assert.False(File.Exists(Right("ignore.jpg")));
        Assert.Equal("1234567", File.ReadAllText(Right("time.jpg")));
        using var next = await Preview(other);
        Assert.True(next.HasHistory);
        Assert.True(next.Summary.CanStartImmediately);
        Assert.Equal(2, next.Summary.Actions);
        Assert.Equal(0, next.Summary.SameSize);
    }

    [Fact]
    public async Task AFailedSaveIsRetryableAndTheOneOffCanStillBeDiscarded()
    {
        var settings = new FakeSettings();
        settings.Values[SyncPair.SettingKey] = "[invalid";
        Write(Left("new.jpg"));
        using var preview = await SyncPlan.PreviewAsync(_pair, profile: _root, oneOff: true);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => preview.SavePairAsync(settings));
        Assert.True(preview.CanSavePair);
        Assert.Equal("new.jpg", Assert.Single(await preview.PageAsync()).Path);
        settings.Values.Clear();
        await preview.SavePairAsync(settings);
        Assert.False(preview.CanSavePair);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preview.SavePairAsync(settings));
    }

    [Fact]
    public async Task ASelectionNeverBecomesAWholeFolderPair()
    {
        Write(Left("one.jpg"));
        using var preview = await SyncPlan.PreviewAsync(_pair with { Selection = ["one.jpg"], Mode = SyncMode.MirrorToRight },
            profile: _root, oneOff: true);
        Assert.False(preview.CanSavePair);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preview.SavePairAsync(new FakeSettings()));
    }

    [Fact]
    public async Task CancellingAnUnsavedPreviewDoesNotAccumulateInventories()
    {
        Write(Left("x"));
        var preview = await SyncPlan.PreviewAsync(_pair, profile: _root, oneOff: true);
        var path = Path.Combine(_root, "sync", preview.Pair.Id.ToString("N"));
        Assert.NotEqual(_pair.Id, preview.Pair.Id);
        Assert.True(File.Exists(Path.Combine(path, "preview.db")));
        preview.Dispose();
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task OneOffReleasesInventoryWithoutLosingVersionReceiptsOrTheSavedBaseline()
    {
        Write(Left("original.txt"));
        await Run();
        File.Delete(Left("original.txt"));
        Write(Right("new.txt"));
        var oneOff = await SyncPlan.PreviewAsync(_pair with { Mode = SyncMode.MirrorToRight, Selection = ["new.txt"] },
            profile: _root, oneOff: true);
        var recovery = oneOff.Pair;
        var report = await oneOff.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Versioned);
        oneOff.Dispose();
        Assert.False(File.Exists(Path.Combine(_root, "sync", recovery.Id.ToString("N"), "preview.db")));
        var item = Assert.Single(await SyncPlan.VersionsAsync(recovery, profile: _root));
        Assert.Equal(Right("new.txt"), await SyncPlan.RestoreAsync(recovery, item.Id, _root, item.Stored));
        using var saved = await Preview();
        Assert.True(saved.HasHistory);
        Assert.Equal(1, saved.Summary.DeleteRight);
        Assert.Equal(1, saved.Summary.ToLeft);
    }

    [Theory]
    [InlineData(SyncAction.CopyLeft)]
    [InlineData(SyncAction.CopyRight)]
    [InlineData(SyncAction.KeepBoth)]
    [InlineData(SyncAction.Skip)]
    public async Task SimultaneousEditsHaveTheirOwnReviewAndAnExplicitChoiceForTheRemainingConflicts(SyncAction action)
    {
        foreach (var name in new[] { "one.txt", "two.txt" }) Write(Left(name), "first");
        using var plan = await Preview();
        foreach (var name in new[] { "one.txt", "two.txt" })
        {
            Write(Left(name), "left after preview");
            Write(Right(name), "right arrived later");
        }
        int prompts = 0;
        var control = new SyncControl
        {
            ReviewConflict = (row, token) =>
            {
                prompts++;
                Assert.Equal(SyncAction.Conflict, row.Action);
                Assert.Equal("left after preview".Length, row.Left.Size);
                Assert.Equal("right arrived later".Length, row.Right.Size);
                return Task.FromResult(new SyncConflictDecision(action, ApplyToRemaining: true));
            },
        };
        var result = await plan.ExecuteAsync(_copies, Approved, control);
        Assert.Equal(0, result.Failed);
        Assert.Equal(1, prompts);
        Assert.Equal(action == SyncAction.Skip ? 2 : 0, result.Skipped);
        Assert.Equal(2, result.Skipped + result.Completed);
        Assert.NotNull(plan.Results);
        Assert.Equal(2, plan.Results.Items.Count);
        Assert.Equal(0, plan.Results.Totals.Unconfirmed);
        Assert.All(plan.Results.Items, row => Assert.Equal(action, row.Action));
        foreach (var name in new[] { "one.txt", "two.txt" })
        {
            Assert.Equal(action == SyncAction.CopyLeft ? "right arrived later" : "left after preview", File.ReadAllText(Left(name)));
            Assert.Equal(action is SyncAction.CopyLeft or SyncAction.Skip ? "right arrived later" : "left after preview",
                File.ReadAllText(Right(name)));
        }
        Assert.Equal(action == SyncAction.KeepBoth ? 2 : 0, Directory.GetFiles(_pair.Left, "*conflict*").Length);
        plan.Dispose();
        using var next = await Preview();
        Assert.Equal(action == SyncAction.Skip ? 2 : 0, next.Summary.Conflicts);
    }

    [Fact]
    public async Task AChangeWhileReviewingALateConflictCannotBeReplaced()
    {
        Write(Left("notes.txt"), "first");
        using var plan = await Preview();
        Write(Left("notes.txt"), "left after preview");
        Write(Right("notes.txt"), "new");
        var control = new SyncControl
        {
            ReviewConflict = (_, _) =>
            {
                Write(Right("notes.txt"), "last minute edit");
                return Task.FromResult(new SyncConflictDecision(SyncAction.CopyRight));
            },
        };
        var result = await plan.ExecuteAsync(_copies, Approved, control);
        Assert.Equal(1, result.Failed);
        Assert.Equal("last minute edit", File.ReadAllText(Right("notes.txt")));
        Assert.Equal(0, result.Versioned);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AOneSidedChangeOrPermanentModeCannotUseALateDecision(bool permanent)
    {
        Write(Left("test"), "first");
        using var plan = await Preview(_pair with { Permanent = permanent });
        if (permanent) Write(Left("test"), "new source");
        Write(Right("test"), "another");
        var result = await plan.ExecuteAsync(_copies, Approved, new()
        {
            ReviewConflict = (_, _) => throw new InvalidOperationException("Unsafe conflict override."),
        });
        Assert.Equal(1, result.Failed);
        Assert.Equal("another", File.ReadAllText(Right("test")));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task AParentHiddenAfterReviewProtectsTheSubtree(bool deleting, bool hideLeft, bool includeHidden)
    {
        const string relative = @"photos\trip\a.txt";
        Write(Left(@"photos\trip\keep.txt"), "anchor");
        Write(Right(@"photos\trip\keep.txt"), "anchor");
        if (!deleting) Write(Left(relative), "replacement text");
        Write(Right(relative), "original");
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, IncludeHidden = includeHidden });
        var ancestor = hideLeft ? Left("photos") : Right("photos");
        File.SetAttributes(ancestor, File.GetAttributes(ancestor) | FileAttributes.Hidden);
        var result = await plan.ExecuteAsync(_copies, Approved, new());
        if (includeHidden)
        {
            Assert.Equal(1, result.Completed);
            Assert.False(File.Exists(Right(relative)));
            return;
        }
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Completed);
        Assert.Equal("original", File.ReadAllText(Right(relative)));
        Assert.Equal(0, result.Versioned);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task EditingBytesAndRestoringTheDisplayedTimeInvalidatesAReviewedLocalFile(
        bool deleting, bool editSource, bool duringCopy)
    {
        Write(Left("keep.txt"));
        Write(Right("keep.txt"));
        if (!deleting) Write(Left("photo.jpg"), "longer");
        Write(Right("photo.jpg"), "first");
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, SizeOnly = true, Permanent = true });
        var path = editSource ? Left("photo.jpg") : Right("photo.jpg");
        var original = FileRevision.Read(path);
        var writeTime = File.GetLastWriteTimeUtc(path);
        await Task.Delay(35);
        void Change()
        {
            Write(path, editSource ? "newest" : "later");
            File.SetLastWriteTimeUtc(path, writeTime);
            Assert.NotEqual(original, FileRevision.Read(path));
        }
        if (duringCopy) _copies.After = Change;
        else Change();
        var result = await plan.ExecuteAsync(_copies, Approved with { AllowPermanent = true }, new());
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Completed);
        Assert.Equal(editSource ? "first" : "later", File.ReadAllText(Right("photo.jpg")));
        Assert.Empty(Directory.EnumerateFiles(_pair.Right, ".sumafile-sync-*"));
    }

    [Fact]
    public async Task EditWithRestoredWriteTimeJustBeforeRetirementKeepsTheOriginalInPlace()
    {
        Write(Left("keep.txt"));
        Write(Right("keep.txt"));
        var path = Right("extra.txt");
        Write(path, "first");
        var writeTime = File.GetLastWriteTimeUtc(path);
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        await Task.Delay(35);
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.BeforeRetire) return;
            Write(path, "later");
            File.SetLastWriteTimeUtc(path, writeTime);
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Failed);
        Assert.Equal("later", File.ReadAllText(path));
        Assert.Equal(0, report.Versioned);
    }

    [Fact]
    public async Task ASecondEditDuringALateReviewIsDetectedEvenWithTheSameLengthAndWriteTime()
    {
        Write(Left("late.txt"), "first");
        using var plan = await Preview();
        Write(Left("late.txt"), "left after review");
        Write(Right("late.txt"), "right");
        var prompts = 0;
        var report = await plan.ExecuteAsync(_copies, Approved, new()
        {
            ReviewConflict = async (_, token) =>
            {
                prompts++;
                var path = Right("late.txt");
                var writeTime = File.GetLastWriteTimeUtc(path);
                await Task.Delay(35, token);
                Write(path, "newer");
                File.SetLastWriteTimeUtc(path, writeTime);
                return new(SyncAction.CopyRight);
            },
        });
        Assert.Equal(1, prompts);
        Assert.Equal(1, report.Failed);
        Assert.Equal(0, report.Versioned);
        Assert.Equal("newer", File.ReadAllText(Right("late.txt")));
    }

    [Fact]
    public async Task AnItemHiddenAfterReviewIsProtected()
    {
        Write(Right("newly-hidden.txt"));
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        File.SetAttributes(Right("newly-hidden.txt"), FileAttributes.Hidden);
        var result = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, result.Failed);
        Assert.True(File.Exists(Right("newly-hidden.txt")));
    }

    [Fact]
    public async Task PauseDuringCopyStartupWaitsForRegistrationAndSerializesAQuickResume()
    {
        var control = new SyncControl();
        var commands = new List<(string, bool)>();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var copy = control.Track((id, pause, token) =>
        {
            commands.Add((id, pause));
            return pause ? release.Task : Task.FromResult(true);
        }, null);
        await control.SetPausedAsync(true);
        Assert.Empty(commands);
        Assert.True(control.IsPaused);
        copy.Report(new() { OperationId = "pass-1" });
        copy.Report(new() { OperationId = "pass-1" });
        var resuming = control.SetPausedAsync(false);
        Assert.False(resuming.IsCompleted);
        Assert.Equal(("pass-1", true), Assert.Single(commands));
        release.SetResult(true);
        await resuming.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal([("pass-1", true), ("pass-1", false)], commands);
        Assert.False(control.IsPaused);
        await control.ReadyAsync(default);
    }

    [Fact]
    public async Task AFinishedCopyCannotReceiveDelayedPauseAndARejectedRequestUnlocksTheGate()
    {
        var control = new SyncControl();
        var calls = 0;
        var old = control.Track((_, _, _) => { calls++; return Task.FromResult(true); }, null);
        old.Dispose();
        await control.SetPausedAsync(true);
        old.Report(new() { OperationId = "old" });
        await control.SetPausedAsync(false);
        Assert.Equal(0, calls);
        using var live = control.Track((_, _, _) => throw new IOException("Service stopped"), null);
        live.Report(new() { OperationId = "new" });
        await Assert.ThrowsAsync<IOException>(() => control.SetPausedAsync(true));
        Assert.False(control.IsPaused);
        Assert.True(control.ReadyAsync(default).IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseAfterStagingHoldsEveryReplacementUntilResumedOrCancelled(bool cancel)
    {
        foreach (var path in new[] { "a.txt", "b.txt" })
        {
            Write(Left(path), "source");
            Write(Right(path), "previous");
        }
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        using var cancelRun = new CancellationTokenSource();
        var control = new SyncControl();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _copies.After = () =>
        {
            Assert.True(control.SetPausedAsync(true).IsCompletedSuccessfully);
            staged.SetResult();
        };
        var run = plan.ExecuteAsync(_copies, Approved, control, token: cancelRun.Token);
        await staged.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.False(run.IsCompleted);
        Assert.Equal("previous", File.ReadAllText(Right("a.txt")));
        Assert.Equal(2, Directory.GetFiles(_pair.Right, ".sumafile-sync-*").Length);
        if (cancel)
        {
            cancelRun.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else
        {
            await control.SetPausedAsync(false);
            Assert.Equal(2, (await run).Completed);
        }
        Assert.Empty(Directory.GetFiles(_pair.Right, ".sumafile-sync-*"));
        foreach (var path in new[] { "a.txt", "b.txt" })
            Assert.Equal(cancel ? "previous" : "source", File.ReadAllText(Right(path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryHasTheExactVersionAfterInterruptionBetweenRetiringAndPublishing(bool tampered)
    {
        Write(Left("clip"), "incoming");
        Write(Right("clip"), "previous contents");
        var journal = new OperationJournal(Path.Combine(_root, "operation.jsonl"));
        using (var plan = await Preview())
        {
            var row = Assert.Single(await plan.PageAsync());
            await plan.DecideAsync(row.Id, SyncAction.CopyRight);
            // Fail the first database write after the previous file has moved.
            // The pending record and the replacement marker must already be durable.
            using (var db = new LocalDatabase(Path.Combine(_root, "sync", _pair.Id.ToString("N"), "plan.db")))
            {
                SyncVersions.Prepare(db);
                db.Execute("""
                    CREATE TRIGGER stop_after_retire BEFORE UPDATE OF stamp ON versions
                    BEGIN SELECT RAISE(ABORT, 'crash at publication'); END;
                    """);
            }
            await Assert.ThrowsAsync<LocalDatabaseException>(() =>
                plan.ExecuteAsync(_copies, Approved, new(), journal: journal));
            Assert.Equal("incoming", File.ReadAllText(Left("clip")));
            Assert.False(File.Exists(Right("clip")));
        }
        var failed = Assert.Single(OperationHistory.Load(journal, []));
        Assert.Equal("failed", failed.Record.Status);
        Assert.NotNull(failed.VersionsPair);
        // Remove the test's end line to reproduce an abrupt process exit.
        File.WriteAllLines(journal.Path, [File.ReadAllLines(journal.Path)[0]]);
        var interrupted = Assert.Single(OperationHistory.Load(journal, []));
        Assert.Equal("started", interrupted.Record.Status);
        Assert.Equal(_pair.Id, interrupted.VersionsPair!.Id);
        var run = interrupted.Detail!.Sync!.Run;
        var saved = Assert.Single(await SyncPlan.VersionsAsync(_pair, profile: _root, run: run));
        Assert.True(saved.Unconfirmed);
        var previous = Right(Path.Combine(SyncPaths.Versions, saved.Stored));
        Assert.Equal(Path.GetDirectoryName(previous), await SyncPlan.VersionFolderAsync(_pair, saved, _root));
        await Assert.ThrowsAsync<IOException>(() => SyncPlan.VersionFolderAsync(_pair, saved with { Stored = ".." }, _root));
        Assert.Equal("previous contents", File.ReadAllText(previous));
        using (var fresh = await Preview())
        {
            var row = Assert.Single(await fresh.PageAsync());
            Assert.Equal(SyncAction.CopyRight, row.Action);
            Assert.Contains("Interrupted", row.Note);
            Assert.Equal(1, fresh.Summary.Interrupted);
            Assert.True(fresh.Summary.NeedsReview);
            Assert.Equal(0, fresh.Summary.Deletes);
        }
        if (tampered)
        {
            Write(previous, "other file");
            await Assert.ThrowsAsync<IOException>(() => SyncPlan.RestoreAsync(_pair, saved.Id, _root, saved.Stored));
            Assert.Equal("other file", File.ReadAllText(previous));
            Assert.False(File.Exists(Right("clip")));
        }
        else
        {
            var restored = await SyncPlan.RestoreAsync(_pair, saved.Id, _root, saved.Stored);
            Assert.Equal("previous contents", File.ReadAllText(restored));
            using var fresh = await Preview();
            Assert.Equal(SyncAction.Conflict, Assert.Single(await fresh.PageAsync()).Action);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnInvalidStageOnResumeNeverDisplacesTheOriginal(bool permanent, bool missing)
    {
        Write(Left("photo.jpg"), "incoming");
        Write(Right("photo.jpg"), "previous version");
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight, Permanent = permanent });
        var control = new SyncControl();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _copies.After = () => Assert.True(control.SetPausedAsync(true).IsCompletedSuccessfully);
        _copies.OnCheckpoint = step => { if (step == SyncCheckpoint.Staged) staged.SetResult(); };
        var run = plan.ExecuteAsync(_copies, Approved with { AllowPermanent = permanent }, control);
        await staged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string stage;
        try
        {
            // Hold the gate while the transfer hands the staged file back to sync.
            await Task.Delay(150);
            Assert.False(run.IsCompleted);
            stage = Assert.Single(Directory.GetFiles(_pair.Right, ".sumafile-sync-*"));
            if (missing) File.Delete(stage);
            else Write(stage, "modified");
        }
        finally { await control.SetPausedAsync(false); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Completed);
        Assert.Equal("previous version", File.ReadAllText(Right("photo.jpg")));
        Assert.Equal("incoming", File.ReadAllText(Left("photo.jpg")));
        Assert.Equal(0, result.Versioned + result.Recycled);
        if (!missing) Assert.Equal("modified", File.ReadAllText(stage));
    }

    [Fact]
    public async Task AStageRemovedDuringVersionPreparationLeavesTheOriginalInPlace()
    {
        Write(Left("picture"), "incoming");
        Write(Right("picture"), "previous version");
        using var plan = await Preview(_pair with { Mode = SyncMode.MirrorToRight });
        _copies.OnCheckpoint = step =>
        {
            if (step == SyncCheckpoint.BeforeRetire)
                File.Delete(Assert.Single(Directory.GetFiles(_pair.Right, ".sumafile-sync-*")));
        };
        var result = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, result.Failed);
        Assert.Equal("previous version", File.ReadAllText(Right("picture")));
        Assert.Equal(0, result.Versioned + result.Recycled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStageLockedAgainstRenameDoesNotDisplaceTheOriginal(bool permanent)
    {
        if (!OperatingSystem.IsWindows()) return;
        Write(Left("photo.jpg"), "incoming");
        Write(Right("photo.jpg"), "previous version");
        var pair = _pair with { Mode = SyncMode.MirrorToRight, Permanent = permanent };
        var approved = Approved with { AllowPermanent = permanent };
        using (var plan = await Preview(pair))
        {
            FileStream? reader = null;
            _copies.After = () => reader = File.OpenRead(Assert.Single(Directory.GetFiles(pair.Right, ".sumafile-sync-*")));
            try
            {
                var result = await plan.ExecuteAsync(_copies, approved, new());
                Assert.Equal(1, result.Failed);
                Assert.Equal("previous version", File.ReadAllText(Right("photo.jpg")));
                Assert.Equal(0, result.Versioned + result.Recycled);
            }
            finally { reader?.Dispose(); }
        }

        _copies.After = null;
        using var retry = await Preview(pair);
        Assert.Equal(0, retry.Summary.Interrupted);
        var done = await retry.ExecuteAsync(_copies, approved, new());
        Assert.Equal(1, done.Completed);
        Assert.Equal(0, done.Failed);
        Assert.Equal("incoming", File.ReadAllText(Right("photo.jpg")));
        Assert.Empty(Directory.GetFiles(pair.Right, ".sumafile-sync-*"));
    }

    [Fact]
    public async Task AConfirmedReplacementClearsTheRecoveryMarker()
    {
        Write(Left("clip"), "first");
        Write(Right("clip"), "two");
        using (var plan = await Preview())
        {
            await plan.DecideAsync(Assert.Single(await plan.PageAsync()).Id, SyncAction.CopyRight);
            Assert.Equal(1, (await plan.ExecuteAsync(_copies, Approved, new())).Completed);
        }
        using (var fresh = await Preview())
        {
            Assert.Equal(0, fresh.Summary.Changes);
            await Assert.ThrowsAsync<IOException>(() => SyncPlan.VersionsAsync(_pair, profile: _root));
        }
        Assert.False(Assert.Single(await SyncPlan.VersionsAsync(_pair, profile: _root)).Unconfirmed);
    }
}
