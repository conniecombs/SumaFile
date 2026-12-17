using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class ArchiveRemovalTests
{
    [Fact]
    public void ContainersAndMembersHaveDifferentRemovalRoutesInEitherOrder()
    {
        var parent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var zip = Path.Combine(parent, "work.zip");
        var ordinary = Path.Combine(parent, "note.txt");
        var entry = Path.Combine(zip, "notes", "report.txt");
        var top = Path.Combine(zip, "README.md");

        Assert.Equal(ArchiveSelection.Ordinary, ArchivePaths.ClassifySelection([zip, ordinary]));
        Assert.Equal(ArchiveSelection.Members, ArchivePaths.ClassifySelection([top, entry]));
        Assert.Equal(ArchiveSelection.Members, ArchivePaths.ClassifySelection([entry, top]));
        Assert.Equal(ArchiveSelection.Mixed, ArchivePaths.ClassifySelection([ordinary, top]));
        Assert.Equal(ArchiveSelection.Mixed, ArchivePaths.ClassifySelection([entry, ordinary]));
        Assert.Equal(ArchiveSelection.Mixed, ArchivePaths.ClassifySelection([zip, top]));
    }

    [Fact]
    public void ARealDirectoryNamedLikeAnArchiveContainsOrdinaryFiles()
    {
        var root = Directory.CreateTempSubdirectory("sf-archive-name-");
        try
        {
            var folder = root.CreateSubdirectory("work.zip");
            Assert.Equal(ArchiveSelection.Ordinary,
                ArchivePaths.ClassifySelection([Path.Combine(folder.FullName, "report.txt")]));
        }
        finally
        {
            root.GetDirectories().Single().Delete();
            root.Delete();
        }
    }

    private sealed class RecordingIpc : NullIpc
    {
        public List<string[]> Commands { get; } = [];

        public override Task DeleteArchiveMembersAsync(string[] paths, CancellationToken ct = default)
        {
            Assert.False(ct.CanBeCanceled);
            Commands.Add(paths);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ConfirmedMembersUseOneExplicitCommandWithNoTrashUndo()
    {
        var ipc = new RecordingIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        string[] entries = [@"C:\work.zip\a.txt", @"C:\work.zip\b.txt"];
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.DeleteArchiveMembersAsync(entries, stop.Token));
        Assert.Empty(ipc.Commands);
        await workspace.DeleteArchiveMembersAsync(entries, default);
        Assert.Equal(entries, Assert.Single(ipc.Commands));
        Assert.False(workspace.Undo.CanUndo);
    }
}
