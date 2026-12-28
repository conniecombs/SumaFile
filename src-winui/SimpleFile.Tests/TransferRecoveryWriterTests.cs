using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferRecoveryWriterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sf-retained-").FullName;
    private const string Name = ".SumaFile-1234567890abcdef1234567890ABCDEF";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(".undo")]
    [InlineData(".ORIGINAL")]
    [InlineData(".Ready")]
    public void MetadataReviewLeavesRecoveryFilesAlone(string suffix)
    {
        var path = Path.Combine(_root, Name + suffix);
        File.WriteAllText(path, "retained");
        Assert.Throws<IOException>(() => MetadataSource.ReadSelection([path], default));
    }

    [Fact]
    public void SavedMetadataEditsCannotInvalidateRecoveryEvenWithACurrentRevision()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, Name + ".original");
        File.WriteAllText(path, "original");
        var revision = FileRevision.Read(path);
        var before = new MetadataValues(File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path),
            File.GetAttributes(path) & MetadataValues.Editable);
        var after = before with { ModifiedUtc = before.ModifiedUtc.AddHours(-1) };
        Assert.Throws<IOException>(() => FileRevision.ChangeMetadata(path, revision, before, after));
        Assert.Equal(revision, FileRevision.Read(path));
    }

    [Fact]
    public void AReservedReportNameIsRefusedBeforeOpeningAWriter()
    {
        var target = Path.Combine(_root, Name + ".ready");
        Assert.Throws<IOException>(() => NewReport.PublishDocument(target, _ => Assert.Fail("Unexpected write"), default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void APartsDestinationChecksTheReviewedNameAgainAtPublication()
    {
        var name = Name + ".undo";
        var saved = FilePartsDestination.Prepare(_root, "ordinary.txt");
        var changed = saved with { Output = Path.Combine(_root, name) };
        Assert.Throws<IOException>(changed.Check);
        Assert.Throws<IOException>(() => FilePartsDestination.Prepare(_root, name));
    }

    [Fact]
    public void FolderCleanupCannotEraseAReservedName()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, Name + ".undo")).FullName;
        Assert.False(EmptyFolder.Remove(folder + Path.DirectorySeparatorChar));
        Assert.True(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(".undo:other")]
    [InlineData(".original. ")]
    [InlineData(".ready::$DATA")]
    public void LiveSelectionsRejectWindowsAliasesWhileKeepingSavedNamesReadable(string suffix)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, Name + suffix);
        Assert.Throws<InvalidDataException>(() => LocalCopyScope.RequireSelectable(path, "ordinary.txt"));
        Assert.Throws<InvalidDataException>(() => LocalCopyScope.RequireSelectable("ordinary.txt", path));
        Assert.True(LocalCopyScope.ValidPart(Name + ".ready"));
    }

    [Fact]
    public void NamesReservedForRecoveryAreRejectedByTheClipboardAndRenamePreview()
    {
        var name = Name + ".original";
        Assert.False(AdvancedRename.IsValidFileName(name));
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.Text("text").FileName(name));
        var source = new AdvancedRenameTarget
        {
            Entry = new() { Path = Path.Combine(_root, name), Name = name },
            Index = 0, ParentPath = _root
        };
        var plan = new AdvancedRenamePlan { TemplateEnabled = true, TemplatePattern = "renamed" };
        var preview = AdvancedRename.BuildPreview([source], plan);
        Assert.Contains("recovery", Assert.Single(preview.AllRows).Error);
    }

    [Theory]
    [InlineData("photo.ready")]
    [InlineData(Name + "g.original")]
    [InlineData(Name + ".undo.txt")]
    public void SimilarNamesAreStillOrdinary(string name)
    {
        var path = Path.Combine(_root, name);
        Assert.True(AdvancedRename.IsValidFileName(name));
        FilePartsDestination.Prepare(_root, name).Check();
        LocalCopyScope.RequireSelectable(path, "ordinary.txt");
        NewReport.PublishDocument(path, output => output.Write("ordinary"u8), default);
        Assert.Equal("ordinary", File.ReadAllText(path));
        if (OperatingSystem.IsWindows()) Assert.Single(MetadataSource.ReadSelection([path], default));
    }
}
