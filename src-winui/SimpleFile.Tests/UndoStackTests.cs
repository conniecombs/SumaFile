using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class UndoStackTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoNeverRemovesAnEmptyReplacementFolder(bool replacementBeforeReply)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(root.FullName, "into")).FullName;
            var owned = Directory.CreateDirectory(Path.Combine(parent, "new")).FullName;
            var stamp = FileRevision.Read(owned);
            void Replace()
            {
                Directory.Move(owned, Path.Combine(parent, "original"));
                Directory.CreateDirectory(owned);
            }
            if (replacementBeforeReply) Replace();
            var stack = new UndoStack();
            stack.PushCopy([new TransferResult
            {
                Source = Path.Combine(root.FullName, "from"), Destination = parent,
                Changes = new() { CreatedDirectories = ["new"], DirectoryRevisions = [stamp] },
            }], new FileOperationService(new ConfigurableIpc()));
            if (!replacementBeforeReply) Replace();
            await stack.UndoAsync();
            Assert.True(Directory.Exists(owned));
            Assert.True(Directory.Exists(Path.Combine(parent, "original")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task MergeUndoAndRedoPreserveTheExistingTreeAndLaterAdditions()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var destination = Directory.CreateDirectory(Path.Combine(root.FullName, "Photos")).FullName;
            var sub = Directory.CreateDirectory(Path.Combine(destination, "new")).FullName;
            var added = Path.Combine(sub, "added.jpg");
            var later = Path.Combine(sub, "later.jpg");
            var old = Path.Combine(destination, "original.jpg");
            var recycle = Path.Combine(root.FullName, "recycled");
            File.WriteAllText(added, "incoming");
            File.WriteAllText(later, "later");
            File.WriteAllText(old, "existing");
            var ipc = new ConfigurableIpc
            {
                MoveToTrashHandler = (paths, _) =>
                {
                    Assert.Equal([added], paths);
                    File.Move(added, recycle);
                    return Task.FromResult(new[] { recycle });
                },
                RestoreRecycleBinHandler = (paths, _) =>
                {
                    Assert.Equal([recycle], paths);
                    File.Move(recycle, added);
                    return Task.FromResult(new[] { added });
                },
            };
            var stack = new UndoStack();
            stack.PushCopy([new TransferResult
            {
                Source = Path.Combine(root.FullName, "source"), Destination = destination,
                Changes = new TransferChanges { Files = [Path.Combine("new", "added.jpg")], CreatedDirectories = ["new"] },
            }], new FileOperationService(ipc));

            await stack.UndoAsync();
            Assert.False(File.Exists(added));
            Assert.Equal("existing", File.ReadAllText(old));
            Assert.Equal("later", File.ReadAllText(later));
            await stack.RedoAsync();
            Assert.Equal("incoming", File.ReadAllText(added));
            await stack.UndoAsync();
            Assert.Equal("later", File.ReadAllText(later));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task MergedMoveRestoresRemovedSourceDirectoriesAndHonorsExactFileNames()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(root.FullName, "source", "Photos");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            var target = Directory.CreateDirectory(Path.Combine(root.FullName, "target", "Photos")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(target, "new")).FullName;
            var relative = Path.Combine("new", "moved.jpg");
            File.WriteAllText(Path.Combine(target, relative), "photo");
            File.WriteAllText(Path.Combine(target, "original"), "keep");
            var ipc = new ConfigurableIpc
            {
                CreateDirectoryHandler = (parent, name, _) =>
                    Task.FromResult(Directory.CreateDirectory(Path.Combine(parent, name)).FullName),
                MoveItemsWithProgressHandler = (items, _, _, _) =>
                {
                    var item = Assert.Single(items);
                    Assert.Equal("create-only", item.Action);
                    File.Move(item.Source, item.Destination);
                    return Task.FromResult(new[] { new TransferResult { Source = item.Source, Destination = item.Destination } });
                },
            };
            var stack = new UndoStack();
            stack.PushMove([new TransferResult
            {
                Source = source, Destination = target,
                Changes = new() { Files = [relative], CreatedDirectories = ["new"], RemovedSourceDirectories = ["new", ""] },
            }], new FileOperationService(ipc));

            await stack.UndoAsync();
            Assert.Equal("photo", File.ReadAllText(Path.Combine(source, relative)));
            Assert.False(Directory.Exists(nested));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "original")));
            await stack.RedoAsync();
            Assert.False(Directory.Exists(source));
            Assert.Equal("photo", File.ReadAllText(Path.Combine(target, relative)));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void EmptyMergeReceiptDoesNotRegisterUndoForTheDestination()
    {
        var stack = new UndoStack();
        stack.PushCopy([new TransferResult { Changes = new TransferChanges() }], new FileOperationService(new ConfigurableIpc()));
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task UndoStack_UndoThenRedo_InvokesInOrder()
    {
        var log = new List<string>();
        var stack = new UndoStack();
        stack.Push(new UndoEntry
        {
            Description = "Copy 1 item",
            Undo = _ => { log.Add("undo"); return Task.CompletedTask; },
            Redo = _ => { log.Add("redo"); return Task.CompletedTask; },
        });

        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        await stack.UndoAsync();
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);
        await stack.RedoAsync();
        Assert.Equal(["undo", "redo"], log);
        Assert.Equal("Copy 1 item", stack.History.Single());
    }
    [Fact]
    public async Task UndoStack_UndoCancellationKeepsEntry()
    {
        var stack = new UndoStack();
        stack.Push(new UndoEntry
        {
            Description = "Copy 1 item",
            Undo = _ => throw new OperationCanceledException(),
            Redo = _ => Task.CompletedTask,
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => stack.UndoAsync());

        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Equal("Copy 1 item", stack.NextUndoDescription);
    }
    [Fact]
    public async Task UndoStack_RedoFailureKeepsEntry()
    {
        var stack = new UndoStack();
        stack.Push(new UndoEntry
        {
            Description = "Move 1 item",
            Undo = _ => Task.CompletedTask,
            Redo = _ => throw new InvalidOperationException("redo failed"),
        });

        await stack.UndoAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.RedoAsync());

        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);
        Assert.Equal("Move 1 item", stack.NextRedoDescription);
    }

    [Fact]
    public async Task PushCreate_UndoTrashesCreatedItemAndRedoRestoresIt()
    {
        var log = new List<string>();
        var ipc = new ConfigurableIpc
        {
            MoveToTrashHandler = (paths, ct) =>
            {
                log.Add($"trash:{string.Join("|", paths)}");
                return Task.FromResult(new[] { @"C:\$Recycle.Bin\S-1-5-21-1\$R123" });
            },
            RestoreRecycleBinHandler = (paths, ct) =>
            {
                log.Add($"restore:{string.Join("|", paths)}");
                return Task.FromResult(new[] { @"C:\Users\test\New Folder" });
            },
        };
        var stack = new UndoStack();

        stack.PushCreate(
            @"C:\Users\test",
            "New Folder",
            @"C:\Users\test\New Folder",
            isDirectory: true,
            new FileOperationService(ipc));

        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            [
                @"trash:C:\Users\test\New Folder",
                @"restore:C:\$Recycle.Bin\S-1-5-21-1\$R123",
            ],
            log);
        Assert.Equal("Create folder", stack.History.Single());
    }

    [Fact]
    public async Task PushCreate_RedoFallsBackToCreateWhenRecyclePathIsUnavailable()
    {
        var log = new List<string>();
        var ipc = new ConfigurableIpc
        {
            MoveToTrashHandler = (paths, ct) =>
            {
                log.Add($"trash:{paths[0]}");
                return Task.FromResult(Array.Empty<string>());
            },
            CreateFileHandler = (path, name, ct) =>
            {
                log.Add($"create-file:{path}|{name}");
                return Task.FromResult($@"{path}\{name}");
            },
        };
        var stack = new UndoStack();

        stack.PushCreate(
            @"C:\Users\test",
            "notes.txt",
            @"C:\Users\test\notes.txt",
            isDirectory: false,
            new FileOperationService(ipc));

        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            [
                @"trash:C:\Users\test\notes.txt",
                @"create-file:C:\Users\test|notes.txt",
            ],
            log);
        Assert.Equal("Create file", stack.History.Single());
    }

    [Fact]
    public async Task PushRename_UndoAndRedoRenameCurrentPath()
    {
        var log = new List<string>();
        var ipc = new ConfigurableIpc
        {
            RenameEntryHandler = (path, newName, ct) =>
            {
                log.Add($"rename:{path}|{newName}");
                return Task.FromResult($@"C:\Users\test\{newName}");
            },
        };
        var stack = new UndoStack();

        stack.PushRename(
            @"C:\Users\test\old.txt",
            @"C:\Users\test\new.txt",
            new FileOperationService(ipc));

        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            [
                @"rename:C:\Users\test\new.txt|old.txt",
                @"rename:C:\Users\test\old.txt|new.txt",
            ],
            log);
        Assert.Equal("Rename 1 item", stack.History.Single());
    }

    [Fact]
    public async Task PushRename_BatchUndoAndRedoUseBatchRename()
    {
        var batches = new List<string>();
        var ipc = new ConfigurableIpc
        {
            BatchRenameHandler = (entries, ct) =>
            {
                batches.Add(string.Join(",", entries.Select(entry => $"{entry.Path}->{entry.NewName}")));
                return Task.FromResult(entries.Select(entry =>
                {
                    var parent = PathRules.GetParentPath(entry.Path) ?? "";
                    return PathRules.JoinPath(parent, entry.NewName);
                }).ToArray());
            },
        };
        var stack = new UndoStack();

        stack.PushRename(
            [@"C:\Users\test\a.txt", @"C:\Users\test\b.txt"],
            [@"C:\Users\test\b.txt", @"C:\Users\test\a.txt"],
            new FileOperationService(ipc));

        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            [
                @"C:\Users\test\b.txt->a.txt,C:\Users\test\a.txt->b.txt",
                @"C:\Users\test\a.txt->b.txt,C:\Users\test\b.txt->a.txt",
            ],
            batches);
    }

    [Fact]
    public async Task PushTrash_UndoRestoresRecycleItemsAndRedoTrashesRestoredPaths()
    {
        var log = new List<string>();
        var ipc = new ConfigurableIpc
        {
            RestoreRecycleBinHandler = (paths, ct) =>
            {
                log.Add($"restore:{string.Join("|", paths)}");
                return Task.FromResult(new[] { @"C:\Users\test\notes.txt" });
            },
            MoveToTrashHandler = (paths, ct) =>
            {
                log.Add($"trash:{string.Join("|", paths)}");
                return Task.FromResult(new[] { @"C:\$Recycle.Bin\S-1-5-21-1\$R456" });
            },
        };
        var stack = new UndoStack();

        stack.PushTrash(
            [@"C:\Users\test\notes.txt"],
            [@"C:\$Recycle.Bin\S-1-5-21-1\$R123"],
            new FileOperationService(ipc));

        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            [
                @"restore:C:\$Recycle.Bin\S-1-5-21-1\$R123",
                @"trash:C:\Users\test\notes.txt",
            ],
            log);
        Assert.Equal("Move to Recycle Bin 1 item", stack.History.Single());
    }

    [Fact]
    public void PushMoveAndCopy_DescriptionsUseRealPlurals()
    {
        var stack = new UndoStack();
        var ops = new FileOperationService(new ConfigurableIpc());
        var three = Enumerable.Range(0, 3).Select(i => new TransferResult { Source = $@"C:\s\{i}", Destination = $@"D:\d\{i}" }).ToArray();

        stack.PushMove(three, ops);
        Assert.Equal("Move 3 items", stack.NextUndoDescription);
        stack.PushCopy(three.Take(2).ToArray(), ops);
        Assert.Equal("Copy 2 items", stack.NextUndoDescription);
        stack.PushCopy(three.Take(1).ToArray(), ops);
        Assert.Equal("Copy 1 item", stack.NextUndoDescription);
    }
}
