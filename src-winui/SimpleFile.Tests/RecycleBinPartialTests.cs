using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// F29 and F32 of the audit of 2026-12-09. A selection goes to the Recycle Bin, or comes back from it, and one
/// item of it cannot. The others were done all the same, but the answer was only an error: no Undo for what went,
/// no word of what came back, and the panes still showed the selection as it had been.
/// </summary>
public class RecycleBinPartialTests
{
    private static async Task<(ExplorerWorkspace Workspace, ConfigurableIpc Ipc)> WorkspaceAsync()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        return (workspace, ipc);
    }

    [Fact]
    public async Task WhatWentToTheRecycleBinCanBeUndoneThoughAnotherItemCouldNot()
    {
        var (workspace, ipc) = await WorkspaceAsync();
        ipc.MoveToTrashEachHandler = (paths, _) => Task.FromResult(paths.Select(path => path.EndsWith("locked.txt", StringComparison.Ordinal)
            ? new PathOutcome { Path = path, Error = $"{path}: it is open in another program" }
            : new PathOutcome { Path = path, Result = @"C:\$Recycle.Bin\S-1\$R" + PathRules.Basename(path) }).ToArray());
        string[]? restored = null;
        ipc.RestoreRecycleBinHandler = (paths, _) =>
        {
            restored = paths;
            return Task.FromResult(paths.Select(path => @"C:\Users\test\" + PathRules.Basename(path)[2..]).ToArray());
        };

        var error = await Assert.ThrowsAsync<IpcException>(() => workspace.TrashSelectedAsync(
            [@"C:\Users\test\a.txt", @"C:\Users\test\locked.txt", @"C:\Users\test\b.txt"]));

        Assert.Contains("2 of 3", error.Message);
        Assert.Contains("locked.txt: it is open in another program", error.Message);
        Assert.False(FileOperationService.IsTrashUnavailable(error), "two items went: the Recycle Bin is there");
        Assert.True(workspace.Undo.CanUndo, "what went can be brought back");
        await workspace.Undo.UndoAsync();
        Assert.Equal([@"C:\$Recycle.Bin\S-1\$Ra.txt", @"C:\$Recycle.Bin\S-1\$Rb.txt"], restored!);
    }

    [Fact]
    public async Task WhenNothingWentTheAnswerIsTheOneItAlwaysWas()
    {
        var (workspace, ipc) = await WorkspaceAsync();
        ipc.MoveToTrashEachHandler = (paths, _) => Task.FromResult(paths
            .Select(path => new PathOutcome { Path = path, Error = Protocol.PrefixTrashUnavailable + " " + path + ": no Recycle Bin on this drive" })
            .ToArray());

        var error = await Assert.ThrowsAsync<IpcException>(() => workspace.TrashSelectedAsync([@"Z:\a.txt", @"Z:\b.txt"]));

        // The caller offers to delete permanently instead, for the whole selection: none of it is gone.
        Assert.True(FileOperationService.IsTrashUnavailable(error));
        Assert.False(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task WhenNothingWentButAnItemWasInUseNoPermanentDeleteIsOffered()
    {
        var (workspace, ipc) = await WorkspaceAsync();
        ipc.MoveToTrashEachHandler = (paths, _) => Task.FromResult(paths.Select(path => path.EndsWith("Project", StringComparison.Ordinal)
            ? new PathOutcome { Path = path, Error = $"{path}: it or a file in it is open in another program" }
            : new PathOutcome { Path = path, Error = Protocol.PrefixTrashUnavailable + " " + path + ": the item is too large for the Recycle Bin" }).ToArray());

        var error = await Assert.ThrowsAsync<IpcException>(() => workspace.TrashSelectedAsync([@"C:\Users\test\Videos", @"C:\Users\test\Project"]));

        // The offer would delete the whole selection permanently, the project folder with it, all but the file that
        // is open. It is made only when no Recycle Bin is what stopped every item.
        Assert.False(FileOperationService.IsTrashUnavailable(error));
        Assert.Contains("Project: it or a file in it is open in another program", error.Message);
        Assert.Contains("Videos: the item is too large for the Recycle Bin", error.Message);
        Assert.False(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task ASelectionThatAllWentIsAsBefore()
    {
        var (workspace, ipc) = await WorkspaceAsync();
        ipc.MoveToTrashEachHandler = (paths, _) => Task.FromResult(paths
            .Select(path => new PathOutcome { Path = path, Result = @"C:\$Recycle.Bin\S-1\$R" + PathRules.Basename(path) })
            .ToArray());

        await workspace.TrashSelectedAsync([@"C:\Users\test\a.txt"]);

        Assert.True(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task WhatCameBackFromTheRecycleBinIsReportedThoughAnotherItemCouldNot()
    {
        var (workspace, ipc) = await WorkspaceAsync();
        ipc.RestoreRecycleBinEachHandler = (paths, _) => Task.FromResult(paths.Select(path => path.EndsWith("$Rgone.txt", StringComparison.Ordinal)
            ? new PathOutcome { Path = path, Error = "its folder no longer exists" }
            : new PathOutcome { Path = path, Result = @"C:\Users\test\" + PathRules.Basename(path)[2..] }).ToArray());

        var outcome = await workspace.RestoreRecycleBinEachAsync(
            [@"C:\$Recycle.Bin\S-1\$Ra.txt", @"C:\$Recycle.Bin\S-1\$Rgone.txt", @"C:\$Recycle.Bin\S-1\$Rb.txt"]);

        Assert.Equal([@"C:\Users\test\a.txt", @"C:\Users\test\b.txt"], outcome.Restored);
        var failed = Assert.Single(outcome.Failed);
        Assert.Equal(@"C:\$Recycle.Bin\S-1\$Rgone.txt", failed.Path);
        Assert.Equal("Restored 2 of 3 items. Not restored: $Rgone.txt: its folder no longer exists", outcome.Summary());
        Assert.Equal("Restored to C:\\Users\\test\\a.txt", new RecycleBinRestoreOutcome([@"C:\Users\test\a.txt"], []).Summary());
        Assert.Equal("Restored 2 item(s)", new RecycleBinRestoreOutcome(["a", "b"], []).Summary());
        Assert.Equal(
            "Nothing was restored: $Rgone.txt: its folder no longer exists",
            new RecycleBinRestoreOutcome([], [failed]).Summary());
    }
}

/// <summary>
/// F20 of the audit of 2026-12-09. Undo of "New file" recycled whatever had the created file's name by then:
/// a file another program had saved there in the meantime went to the Recycle Bin in its place.
/// </summary>
public class UndoCreateTests
{
    private sealed class Files
    {
        public Dictionary<string, string> Identity { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Trashed { get; } = [];
        public ConfigurableIpc Ipc { get; } = new();

        public Files()
        {
            var next = 0;
            Ipc.CreateFileHandler = (parent, name, _) =>
            {
                var path = parent.TrimEnd('\\') + "\\" + name;
                Identity[path] = $"id-{++next}";
                return Task.FromResult(path);
            };
            Ipc.CreateDirectoryHandler = Ipc.CreateFileHandler;
            Ipc.FileIdentityHandler = (path, _) => Task.FromResult(Identity.TryGetValue(path, out var id) ? id : null);
            Ipc.MoveToTrashHandler = (paths, _) =>
            {
                Trashed.AddRange(paths);
                foreach (var path in paths) Identity.Remove(path);
                return Task.FromResult(paths.Select(path => @"C:\$Recycle.Bin\S-1\$R" + PathRules.Basename(path)).ToArray());
            };
        }
    }

    private static async Task<ExplorerWorkspace> WorkspaceAsync(Files files)
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(files.Ipc));
        await workspace.InitializeAsync();
        return workspace;
    }

    [Fact]
    public async Task UndoRemovesTheFileThatWasCreated()
    {
        var files = new Files();
        var workspace = await WorkspaceAsync(files);
        var created = await workspace.CreateFileInCurrentPaneAsync("notes.txt");

        await workspace.Undo.UndoAsync();

        Assert.Equal([created], files.Trashed);
    }

    [Fact]
    public async Task UndoLeavesAnotherFileThatHasTheNameNow()
    {
        var files = new Files();
        var workspace = await WorkspaceAsync(files);
        var created = await workspace.CreateFileInCurrentPaneAsync("notes.txt");
        // Deleted and saved again by another program: the same name, another file.
        files.Identity[created] = "id-of-another-file";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.Undo.UndoAsync());

        Assert.Contains("notes.txt", error.Message);
        Assert.Contains("is not the file that was created", error.Message);
        Assert.Empty(files.Trashed);
    }

    [Fact]
    public async Task UndoOfAFolderGoesByTheSameRule()
    {
        var files = new Files();
        var workspace = await WorkspaceAsync(files);
        var created = await workspace.CreateFolderInCurrentPaneAsync("Album");
        files.Identity[created] = "id-of-another-folder";

        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.Undo.UndoAsync());

        Assert.Empty(files.Trashed);
    }

    [Fact]
    public async Task WhereAFileCannotBeToldApartUndoWorksAsItDid()
    {
        var files = new Files();
        files.Ipc.FileIdentityHandler = (_, _) => Task.FromResult<string?>(null);
        var workspace = await WorkspaceAsync(files);
        var created = await workspace.CreateFileInCurrentPaneAsync("notes.txt");

        await workspace.Undo.UndoAsync();

        Assert.Equal([created], files.Trashed);
    }
}
