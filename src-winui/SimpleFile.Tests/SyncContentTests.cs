using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    private SyncPair StrongPair => _pair with { CompareContents = true };
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void OldPairSignatureStillSelectsOldHistory()
    {
        var p = _pair;
        var legacy = JsonSerializer.Serialize(new { p.Left, p.Right, p.Mode, p.Exclude, p.IncludeHidden, p.SizeOnly, p.KeepLinks, p.Selection });
        Assert.Equal(Digest(legacy), p.Signature);
        Assert.NotEqual(p.Signature, StrongPair.Signature);
        Assert.Equal(StrongPair, JsonSerializer.Deserialize<SyncPair>(JsonSerializer.Serialize(StrongPair)));
        Assert.Throws<InvalidDataException>(() => (StrongPair with { SizeOnly = true }).Normalize());
    }

    [Fact]
    public async Task HashComparisonSeparatesEqualTimeEditsFromClockDrift()
    {
        var when = DateTime.UtcNow.AddHours(-3);
        Write(Left("edited"), "left");
        Write(Right("edited"), "same");
        File.SetLastWriteTimeUtc(Left("edited"), when);
        File.SetLastWriteTimeUtc(Right("edited"), when);
        Write(Left("drift"), "data");
        Write(Right("drift"), "data");
        File.SetLastWriteTimeUtc(Right("drift"), when);
        using var preview = await Preview(StrongPair);
        Assert.Equal(4, preview.Summary.HashedFiles);
        Assert.Equal(16, preview.Summary.HashedBytes);
        Assert.Equal(1, preview.Summary.Unchanged);
        var conflict = Assert.Single(await preview.PageAsync());
        Assert.Equal("edited", conflict.Path);
        Assert.Equal(SyncAction.Conflict, conflict.Action);
        Assert.Equal(Digest("left"), conflict.LeftHash);
        Assert.Equal(Digest("same"), conflict.RightHash);
        Assert.Null(conflict.Left.Target);
        Assert.Contains("Different contents", conflict.Details);
    }

    [Theory]
    [InlineData(SyncMode.MirrorToLeft)]
    [InlineData(SyncMode.MirrorToRight)]
    public async Task VerifiedMirrorCopiesDifferentBytesEvenWhenMetadataMatches(SyncMode mode)
    {
        var pair = StrongPair with { Mode = mode };
        Write(Left("sample"), "abc");
        Write(Right("sample"), "def");
        File.SetLastWriteTimeUtc(Right("sample"), File.GetLastWriteTimeUtc(Left("sample")));
        var first = await Run(pair);
        Assert.Equal(1, first.Versioned);
        Assert.Equal(mode == SyncMode.MirrorToRight ? "abc" : "def", File.ReadAllText(Left("sample")));
        Assert.Equal(File.ReadAllText(Left("sample")), File.ReadAllText(Right("sample")));
        Assert.Equal(0, (await Run(pair)).Completed);
    }

    [Fact]
    public async Task VerifiedHistoryProtectsAChangedSurvivorAndPropagatesEqualLengthEdits()
    {
        Write(Left("A"), "one");
        Write(Left("B"), "two");
        Write(Left("C"), "");
        Assert.Equal(3, (await Run(StrongPair)).Completed);
        var when = File.GetLastWriteTimeUtc(Left("A"));
        Write(Left("A"), "new");
        File.SetLastWriteTimeUtc(Left("A"), when);
        File.Delete(Right("B"));
        when = File.GetLastWriteTimeUtc(Left("B"));
        Write(Left("B"), "new");
        File.SetLastWriteTimeUtc(Left("B"), when);
        File.Delete(Left("C"));
        using (var plan = await Preview(StrongPair))
        {
            Assert.Equal(2, plan.Summary.ToRight);
            Assert.Equal(1, plan.Summary.DeleteRight);
            Assert.Equal(0, plan.Summary.DeleteLeft);
            Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        }
        Assert.Equal("new", File.ReadAllText(Right("A")));
        Assert.Equal("new", File.ReadAllText(Right("B")));
        Assert.False(File.Exists(Right("C")));
        Assert.Equal(0, (await Run(StrongPair)).Completed);
    }

    [Fact]
    public async Task SwitchingToHashComparisonNeverTrustsMetadataDeletion()
    {
        Write(Left("A"), "test");
        await Run();
        File.Delete(Left("A"));
        using var plan = await Preview(StrongPair);
        Assert.False(plan.HasHistory);
        Assert.Equal(0, plan.Summary.Deletes);
        Assert.Equal(1, plan.Summary.ToLeft);
    }

    [Fact]
    public async Task InaccessibleFileProtectsItsCounterpartAndParent()
    {
        Write(Left("keep"));
        Write(Right(@"album\bad"));
        using var held = File.Open(Right(@"album\bad"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        Assert.Equal(2, plan.Summary.Blocked);
        Assert.Equal(0, plan.Summary.Deletes);
        Assert.Contains(await plan.PageAsync(SyncGroup.Protected), row => row.Details.Contains("Could not verify"));
        Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        Assert.True(File.Exists(Right(@"album\bad")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptStageIsNeverPublishedInVerifiedMode(bool replace)
    {
        Write(Left("A"), "true data");
        if (replace) Write(Right("A"), "original");
        using var plan = await Preview(StrongPair with { Mode = SyncMode.MirrorToRight });
        _copies.After = () =>
        {
            var path = Assert.Single(Directory.GetFiles(_pair.Right, ".sumafile-sync-*"));
            var time = File.GetLastWriteTimeUtc(path);
            Write(path, "fake data");
            File.SetLastWriteTimeUtc(path, time);
        };
        var report = await plan.ExecuteAsync(_copies, Approved, new());
        Assert.Equal(1, report.Failed);
        Assert.Contains("contents differ", Assert.Single(report.Problems).Error);
        if (replace) Assert.Equal("original", File.ReadAllText(Right("A")));
        else Assert.False(File.Exists(Right("A")));
    }

    [Fact]
    public async Task KeepBothRegistersBothVerifiedDigestsAndAChangeOnEachSideConflicts()
    {
        Write(Left("A"), "red");
        Write(Right("A"), "tan");
        using (var plan = await Preview(StrongPair))
        {
            var row = Assert.Single(await plan.PageAsync(SyncGroup.Conflicts));
            await plan.DecideAsync(row.Id, SyncAction.KeepBoth);
            Assert.Equal(0, (await plan.ExecuteAsync(_copies, Approved, new())).Failed);
        }
        Assert.Equal(0, (await Run(StrongPair)).Completed);
        Assert.Equal(2, Directory.GetFiles(_pair.Left).Length);
        Write(Left("A"), "new");
        Write(Right("A"), "alt");
        using var after = await Preview(StrongPair);
        Assert.Equal(1, after.Summary.Conflicts);
        Assert.Equal(1, after.Summary.Unchanged);
    }

    [Fact]
    public async Task HashScanIsPagedAndExclusionsApplyToBothSides()
    {
        for (int i = 0; i < 270; i++) Write(Left($"f{i}"), "");
        Write(Left("hidden"));
        Write(Right("hidden"));
        File.SetAttributes(Right("hidden"), FileAttributes.Hidden);
        using var plan = await Preview(StrongPair);
        Assert.Equal(270, plan.Summary.HashedFiles);
        Assert.Equal(270, plan.Summary.ToRight);
        Assert.All(await plan.PageAsync(limit: 300), row => Assert.Equal(Digest(""), row.LeftHash));
    }

    [Fact]
    public void HashReaderHonorsCancellationInsideOneFile()
    {
        File.WriteAllBytes(Left("A"), new byte[1024 * 1024]);
        using var stop = new CancellationTokenSource();
        using var stream = FileRevision.OpenOrdinaryFile(Left("A"));
        Assert.Throws<OperationCanceledException>(() => FileDigest.Read(stream, stop.Token, n => stop.Cancel()));
        Assert.True(stream.Position < stream.Length);
    }
}
