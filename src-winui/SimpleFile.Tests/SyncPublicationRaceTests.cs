using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    [Fact]
    public async Task AReplacementInTheVersionStoreCannotBecomeTheReceiptForTheOriginal()
    {
        Write(Left("notes.txt"), "incoming");
        Write(Right("notes.txt"), "prior");
        Write(Right("extra.txt"), "retain");
        var pair = StrongPair with { Mode = SyncMode.MirrorToRight };
        var preview = await Preview(pair);
        string? stored = null;
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.MovedToVersions || stored is not null) return;
            stored = Assert.Single(Directory.GetFiles(Right(SyncPaths.Versions), "notes.txt", SearchOption.AllDirectories));
            File.Move(stored, stored + ".kept");
            Write(stored, "other");
        };
        SyncReport report;
        using (preview) report = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.NotNull(stored);
        Assert.Equal(0, report.Completed);
        Assert.Equal(0, report.Versioned);
        Assert.Equal(2, report.Failed);
        Assert.False(File.Exists(Right("notes.txt")));
        Assert.Equal("retain", File.ReadAllText(Right("extra.txt")));
        var version = Assert.Single(await SyncPlan.VersionsAsync(pair, profile: _root));
        Assert.True(version.Unconfirmed);
        await Assert.ThrowsAsync<IOException>(() => SyncPlan.RestoreAsync(pair, version.Id, _root, version.Stored));
        Assert.Equal("prior", File.ReadAllText(stored + ".kept"));
        Assert.Equal("other", File.ReadAllText(stored));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewOccupantAtPublicationCannotBecomeTheBaselineOrPermitDeletions(bool replace)
    {
        Write(Left("notes.txt"), "left");
        if (replace) Write(Right("notes.txt"), "right");
        Write(Right("extra.txt"), "keep until success");
        using var preview = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.Published) return;
            File.Move(Right("notes.txt"), Right("imported.txt"));
            Write(Right("notes.txt"), "edit");
        };
        var result = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(0, result.Completed);
        Assert.Equal(2, result.Failed);
        Assert.Equal("edit", File.ReadAllText(Right("notes.txt")));
        Assert.Equal("left", File.ReadAllText(Right("imported.txt")));
        Assert.Equal("keep until success", File.ReadAllText(Right("extra.txt")));
    }

    [Fact]
    public async Task ReplacingTheFirstPublishedConflictCopyDoesNotAuthorizeChangingTheOriginal()
    {
        using var preview = await TwoEditsAsync();
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.ConflictCopyPublished) return;
            var copy = Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"));
            File.Move(copy, Left("saved.txt"));
            Write(copy, "other");
        };
        var result = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(0, result.Completed);
        Assert.Equal(1, result.Failed);
        Assert.Equal("other", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"))));
        Assert.Equal("right", File.ReadAllText(Left("saved.txt")));
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Equal("right", File.ReadAllText(Right("notes.txt")));
        Assert.Single(Directory.GetFiles(_pair.Right));
    }

    [Fact]
    public async Task AChangedConflictNameOnTheRightLeavesTheVerifiedCopyOnTheLeft()
    {
        using var preview = await TwoEditsAsync();
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.ConflictRenamed) return;
            var copy = Assert.Single(Directory.GetFiles(_pair.Right, "*conflict*"));
            File.Move(copy, Right("saved.txt"));
            Write(copy, "other");
        };
        var result = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(0, result.Completed);
        Assert.Equal(1, result.Failed);
        Assert.Equal("right", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"))));
        Assert.Equal("other", File.ReadAllText(Assert.Single(Directory.GetFiles(_pair.Right, "*conflict*"))));
        Assert.Equal("right", File.ReadAllText(Right("saved.txt")));
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Empty(Directory.GetFiles(_pair.Right, ".sumafile-sync-*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepBothRollsBackItsOwnNamesWhenPublicationFails(bool afterRename)
    {
        using var preview = await TwoEditsAsync();
        _copies.OnCheckpoint = step =>
        {
            if (step == (afterRename ? SyncCheckpoint.ConflictRenamed : SyncCheckpoint.ConflictCopyPublished))
                throw new IOException("No more room on this test drive.");
        };
        var result = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, result.Failed);
        AssertOnlyOriginals();
    }

    [Fact]
    public async Task KeepBothStopsAfterTheFirstPublishedNameWithoutLeavingAnExtraConflict()
    {
        using var preview = await TwoEditsAsync();
        using var cancel = new CancellationTokenSource();
        _copies.OnCheckpoint = step => { if (step == SyncCheckpoint.ConflictCopyPublished) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preview.ExecuteAsync(_copies, Approved, new(), token: cancel.Token));
        AssertOnlyOriginals();
    }

    [Fact]
    public async Task ANameClaimedDuringKeepBothIsNeverReplaced()
    {
        using var preview = await TwoEditsAsync();
        string? occupied = null;
        _copies.OnCheckpoint = step =>
        {
            if (step != SyncCheckpoint.ConflictCopyPublished) return;
            occupied = Right(Path.GetFileName(Assert.Single(Directory.GetFiles(_pair.Left, "*conflict*"))));
            Write(occupied, "new file");
        };
        var result = await preview.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, result.Failed);
        Assert.NotNull(occupied);
        Assert.Equal("new file", File.ReadAllText(occupied));
        Assert.Equal("left", File.ReadAllText(Left("notes.txt")));
        Assert.Equal("right", File.ReadAllText(Right("notes.txt")));
        Assert.Single(Directory.GetFiles(_pair.Left));
        Assert.Equal(2, Directory.GetFiles(_pair.Right).Length);
    }

    [Fact]
    public async Task ALongVersionRestoresAlongsideAnExistingFileWithoutSplittingUnicodeNames()
    {
        string name = string.Concat(Enumerable.Repeat("🍃", 124)) + ".log";
        Write(Left(name), "latest");
        Write(Right(name), "first");
        var pair = StrongPair with { Mode = SyncMode.MirrorToRight };
        Assert.Equal(1, (await Run(pair)).Versioned);
        var version = Assert.Single(await SyncPlan.VersionsAsync(pair, profile: _root));
        var restored = await SyncPlan.RestoreAsync(pair, version.Id, _root, version.Stored);
        Assert.Equal("first", File.ReadAllText(restored));
        Assert.Equal("latest", File.ReadAllText(Right(name)));
        Assert.EndsWith(".log", restored);
        Assert.Contains(" (restored ", restored);
        Assert.True(Path.GetFileName(restored).Length <= 255);
        Assert.DoesNotContain('\uFFFD', restored);
    }
}
