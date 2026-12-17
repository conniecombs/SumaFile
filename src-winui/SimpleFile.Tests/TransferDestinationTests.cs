using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferDestinationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sf-targets-");
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData(@"C:\", @"C:\")]
    [InlineData("d:/Open folder/", @"D:\Open folder")]
    [InlineData(@"\\server\share", @"\\server\share")]
    [InlineData("\"C:\\Somewhere else\"", @"C:\Somewhere else")]
    public void AcceptsDriveAndShareRootsAndOrdinaryFolders(string input, string expected) =>
        Assert.Equal(expected, TransferDestinations.Folder(input));

    [Theory]
    [InlineData(@"d:")]
    [InlineData(@"..\folder")]
    [InlineData(@"\\.\pipe\hello")]
    [InlineData(@"C:\folder\NUL")]
    [InlineData(@"D:\folder:extra")]
    [InlineData(@"\\machine\IPC$\folder")]
    [InlineData(@"C:\folder\..\file")]
    public void DoesNotAcceptDeviceNamesStreamsAndNavigation(string path) =>
        Assert.Throws<InvalidDataException>(() => TransferDestinations.Folder(path));

    [Fact]
    public async Task ValidatesEveryTargetBeforeReturningIndependentCopyDestinations()
    {
        var source = _root.CreateSubdirectory("source").FullName;
        var a = _root.CreateSubdirectory("a").FullName;
        var b = _root.CreateSubdirectory("b").FullName;
        var targets = new TransferDestinations([source]);
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.AddAsync(_root.FullName, false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.AddAsync(Path.Combine(source, "child"), false, default));
        var first = await targets.AddAsync(a, false, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.AddAsync(a.ToLowerInvariant(), false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.AddAsync(Path.Combine(a, "nested"), false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.AddAsync(b, true, default));
        await targets.AddAsync(b, false, default);
        Assert.Equal([a,b], await targets.ConfirmAsync(false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => targets.ConfirmAsync(true, default));
        targets.Remove(first);
        Assert.Equal([b], await targets.ConfirmAsync(true, default));
    }

    [Fact]
    public async Task AReplacedFolderOrDisconnectedTargetStopsTheEntireBatch()
    {
        var source = _root.CreateSubdirectory("input").FullName;
        var target = _root.CreateSubdirectory("output").FullName;
        var targets = new TransferDestinations([source]);
        await targets.AddAsync(target, false, default);
        File.WriteAllText(Path.Combine(target, "unrelated.txt"), "new file in same folder");
        Assert.Equal([target], await targets.ConfirmAsync(false, default));
        Directory.Move(target, target + " retained");
        await Assert.ThrowsAsync<IOException>(() => targets.ConfirmAsync(false, default));
        Directory.CreateDirectory(target);
        if (OperatingSystem.IsWindows()) await Assert.ThrowsAsync<IOException>(() => targets.ConfirmAsync(false, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public void CombiningSpaceUsesOneFreeBalancePerVolumeAndNeverWraps()
    {
        var a = new TransferTarget(@"D:\first", @"D:\first", "dec.1.0.1");
        var b = new TransferTarget(@"X:\second", @"D:\second", "dec.2.0.2");
        Assert.Equal(a.Volume, b.Volume);
        Assert.NotEqual(a.Volume, (a with { Resolved = @"\\shared\folder" }).Volume);
        Assert.NotEqual(a.Volume, (a with { Identity = "abc.1.0.1" }).Volume);
        var first = new TransferSpace(7, 8, 15, 4, true);
        var second = new TransferSpace(2, 8, 18, 4, false);
        Assert.False(first.Tight);
        Assert.False(second.Tight);
        var both = TransferSpace.Together([first, second]);
        Assert.True(both.Tight);
        Assert.False(both.Complete);
        Assert.Equal(16UL, both.Space);
        Assert.Equal(15UL, both.Free);
        Assert.Equal(ulong.MaxValue, TransferSpace.Together([first, second with { Space = ulong.MaxValue }]).Space);
    }

    [Fact]
    public async Task NoFileGetsCreatedByChoosingOrCancelling()
    {
        var source = _root.CreateSubdirectory("src");
        var target = _root.CreateSubdirectory("output");
        var selection = new TransferDestinations([source.FullName]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            selection.AddAsync(target.FullName, false, new CancellationToken(true)));
        Assert.Empty(selection.Targets);
        Assert.Empty(target.EnumerateFileSystemInfos());
    }
}
