using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FolderNamesTests
{
    [Fact]
    public async Task OnlyDirectSubfoldersAndTheRequestedVisibilityAreListed()
    {
        var root = Directory.CreateTempSubdirectory("sf-folders-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Day 10", "Nested"));
            Directory.CreateDirectory(Path.Combine(root, "Day 2"));
            Directory.CreateDirectory(Path.Combine(root, "Studio"));
            var hidden = Directory.CreateDirectory(Path.Combine(root, "Hidden"));
            if (OperatingSystem.IsWindows()) hidden.Attributes |= FileAttributes.Hidden;
            else Directory.Move(hidden.FullName, Path.Combine(root, ".Hidden"));
            File.WriteAllText(Path.Combine(root, "Day 3"), "file");
            var names = await FolderNames.ReadAsync(root, "", false, true, default);
            Assert.False(names.Partial);
            Assert.Equal(["Day 2", "Day 10", "Studio"], names.Names);
            Assert.Equal(["Day 2", "Day 10"], names.Filter("dAY").Shown);
            var filtered = await FolderNames.ReadAsync(root, "day", false, false, default);
            Assert.Equal(["Day 10", "Day 2"], filtered.Names);
            var all = await FolderNames.ReadAsync(root, "", true, true, default);
            Assert.Single(all.Filter("Hidden").Shown);
            Assert.Empty(all.Filter("Nested").Shown);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CapsTheSnapshotAndTheNumberOfMenuItemsIndependently()
    {
        var names = FolderNames.Collect(Enumerable.Range(1, 50_000).Select(i => $"Folder {i}"), true, default);
        Assert.True(names.Partial);
        var (shown, count) = names.Filter("");
        Assert.Equal(FolderNames.DisplayLimit, shown.Length);
        Assert.True(count < 50_000 && count > shown.Length);
        Assert.Equal("Folder 1", shown[0]);
        Assert.Equal("Folder 250", shown[^1]);
        Assert.Contains("Folder 500", names.Filter("500").Shown);
    }

    [Fact]
    public async Task MissingFolderAndCancellationAreNotEmptyResults()
    {
        var gone = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAnyAsync<IOException>(() => FolderNames.ReadAsync(gone, "", false, true, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FolderNames.ReadAsync(gone, "", false, true, new CancellationToken(true)));
    }
}
