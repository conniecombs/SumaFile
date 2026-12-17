using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ReportPublicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sf-report-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ANewOccupantOfTheStagingNameIsNeverPublishedOrDeleted(bool cancel, bool fail)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource();
        string target = Path.Combine(_root, "final.json"), moved = Path.Combine(_root, "moved");
        string? unexpected = null;
        var error = Record.Exception(() => NewReport.PublishDocument(target, stream =>
        {
            stream.Write("expected"u8);
            var stage = Assert.Single(Directory.GetFiles(_root, ".sumafile-report-*"));
            try { File.Move(stage, moved); }
            catch (IOException) { } // A writer denying rename is safe.
            if (File.Exists(moved))
            {
                File.WriteAllText(stage, "unrelated");
                unexpected = stage;
            }
            if (cancel) stop.Cancel();
            if (fail) throw new InvalidDataException("write failed");
        }, stop.Token));
        if (unexpected is not null)
        {
            Assert.True(File.Exists(unexpected));
            Assert.Equal("unrelated", File.ReadAllText(unexpected));
        }
        else Assert.Empty(Directory.GetFiles(_root, ".sumafile-report-*"));

        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else if (fail) Assert.IsType<InvalidDataException>(error);
        else if (error is null)
        {
            Assert.Equal("expected", File.ReadAllText(target));
            return;
        }
        else Assert.IsType<IOException>(error);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void CleanupRejectsAReusedNameEvenWhenSizeAndWriteTimeMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "temporary.tmp");
        File.WriteAllText(path, "first");
        var modified = File.GetLastWriteTimeUtc(path);
        var receipt = FileRevision.Read(path);
        using (var held = FileRevision.HoldForRename(path))
        {
            File.Move(path, Path.Combine(_root, "moved"));
            File.WriteAllText(path, "later");
            File.SetLastWriteTimeUtc(path, modified);
            Assert.Throws<IOException>(() => FileRevision.RequireHeldName(held, path, receipt));
        }
        Assert.Throws<IOException>(() => FileRevision.DeleteConfirmed(path, receipt));
        Assert.Equal("later", File.ReadAllText(path));
        FileRevision.DeleteConfirmed(path, FileRevision.Read(path));
        Assert.False(File.Exists(path));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_root, "moved")));
    }

    [Fact]
    public void LongUnicodeNamesRetainAnUndoStampAndNeverReplaceAnExistingFile()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, new string('x', 210))).FullName;
        var path = Path.Combine(folder, "旅行 📷.txt");
        var saved = NewReport.PublishDocument(path, stream => stream.Write("notes"u8), default);
        Assert.Equal(path, saved.Path);
        Assert.Equal("notes", File.ReadAllText(path));
        FileRevision.Require(path, saved.Revision);
        Assert.Throws<IOException>(() => NewReport.WriteAt(path, stream => stream.Write("other"u8), default));
        Assert.Equal("notes", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));
    }
}
