using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The preview pane shows a file as it was when it was selected. When the file is written again, the pane
/// loads it again, but only for a file that is in fact another one by size or time: a change the watcher
/// reports for a file that is as it was must not start a load, or loading could feed itself.
/// </summary>
public sealed class PreviewReloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-preview-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void AFileWrittenAgainIsLoadedAgain_AndOneThatIsAsItWasIsNot()
    {
        var path = Path.Combine(_root, "notes.txt");
        File.WriteAllText(path, "one");
        var loaded = FileStampOnDisk.Of(path);
        Assert.NotNull(loaded);

        Assert.False(PreviewReload.Needed(loaded, FileStampOnDisk.Of(path)));

        File.WriteAllText(path, "one and more");
        Assert.True(PreviewReload.Needed(loaded, FileStampOnDisk.Of(path)));

        // The same length, written later.
        var sameLength = FileStampOnDisk.Of(path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
        Assert.True(PreviewReload.Needed(sameLength, FileStampOnDisk.Of(path)));
    }

    [Fact]
    public void AFileThatIsGoneIsNotLoadedAgain_AndOneNeverStampedIs()
    {
        var path = Path.Combine(_root, "gone.txt");
        File.WriteAllText(path, "one");
        var loaded = FileStampOnDisk.Of(path);
        File.Delete(path);

        Assert.Null(FileStampOnDisk.Of(path));
        Assert.False(PreviewReload.Needed(loaded, FileStampOnDisk.Of(path)));

        File.WriteAllText(path, "back");
        Assert.True(PreviewReload.Needed(null, FileStampOnDisk.Of(path)));
    }

    [Fact]
    public void AFolderHasNoStamp() => Assert.Null(FileStampOnDisk.Of(_root));
}
