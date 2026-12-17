using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class ClipboardFilesTests
{
    [Fact]
    public void CopyAsPath_RoundTripsQuotesLongNamesAndCaseTwins()
    {
        var list = "  \"c:\\Reports\\A 1.txt\" \r\n\nC:/Reports/a 1.txt\n\\\\?\\C:\\Reports\\A 1.txt\r\\\\server\\share\\Folder\\";
        Assert.Equal([@"C:\Reports\A 1.txt", @"C:\Reports\a 1.txt", @"\\server\share\Folder"], ClipboardFiles.ParseText(list));
        Assert.Empty(ClipboardFiles.ParseText(null));
        Assert.Empty(ClipboardFiles.ParseText("   \r\n"));
    }

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData(@"C:\..\report")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\server\pipe\demo")]
    [InlineData(@"C:\report:alternate")]
    [InlineData(@"C:\nul.txt")]
    [InlineData(@"C:\")]
    [InlineData("the next file follows")]
    [InlineData("\"C:\\misquoted")]
    [InlineData("\"\"")]
    public void RejectsEntireMixedTextList(string invalid)
    {
        Assert.Throws<InvalidDataException>(() => ClipboardFiles.ParseText($"C:\\first\r\n{invalid}\r\nC:\\last"));
    }

    [Fact]
    public void RejectsVirtualItemAmongRealStorageItems()
    {
        Assert.Throws<InvalidDataException>(() => ClipboardFiles.Parse([@"C:\paper", "", @"C:\notes"]));
    }

    [Fact]
    public async Task MissingOrUnavailableSourcesAbortTheWholeTransfer()
    {
        var paths = new[] { @"C:\first", @"\\server\share\second" };
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ClipboardFiles.VerifyAsync(paths, default, p => p == paths[1] ? PathExistence.Missing : PathExistence.Exists));
        Assert.Equal(paths[1], error.FileName);
        await Assert.ThrowsAsync<IOException>(() => ClipboardFiles.VerifyAsync(paths, default, _ => PathExistence.Unknown));
        Assert.Same(paths, await ClipboardFiles.VerifyAsync(paths, default, _ => PathExistence.Exists));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClipboardFiles.VerifyAsync(paths, new CancellationToken(true), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void FailedExportAndHistoryOnlyShadowTheCurrentClipboard()
    {
        var clipboard = new ClipboardState();
        clipboard.SetCut([@"C:\file"]);
        var stamp = clipboard.Stamp;
        clipboard.MarkLocalOnly(17);
        clipboard.ReconcileWith(null, 17);
        Assert.True(clipboard.HasItems);
        clipboard.ReconcileWith(null, 18);
        Assert.False(clipboard.HasItems);
        Assert.NotEqual(stamp, clipboard.Stamp);

        clipboard.SetCopy([@"C:\new"]);
        clipboard.ReconcileWith(clipboard.Stamp, 20);
        Assert.True(clipboard.HasItems);
        clipboard.Clear();
        Assert.Empty(clipboard.Stamp);
    }
}
