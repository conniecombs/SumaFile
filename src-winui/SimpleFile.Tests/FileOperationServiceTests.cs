using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class FileOperationServiceTests
{
    [Fact]
    public async Task CreateFolderAsync_ReturnsPathFromIpc()
    {
        var stub = new ConfigurableIpc
        {
            CreateDirectoryHandler = (path, name, ct) => Task.FromResult($@"{path}\{name}")
        };
        var service = new FileOperationService(stub);

        var result = await service.CreateFolderAsync(@"C:\test", "newfolder");

        Assert.Equal(@"C:\test\newfolder", result);
    }

    [Fact]
    public async Task CreateFileAsync_ReturnsPathFromIpc()
    {
        var stub = new ConfigurableIpc
        {
            CreateFileHandler = (path, name, ct) => Task.FromResult($@"{path}\{name}")
        };
        var service = new FileOperationService(stub);

        var result = await service.CreateFileAsync(@"C:\test", "newfile.txt");

        Assert.Equal(@"C:\test\newfile.txt", result);
    }

    [Fact]
    public async Task CreateShortcutAsync_ForwardsShortcutDetailsToIpc()
    {
        string? receivedPath = null;
        string? receivedName = null;
        string? receivedTarget = null;
        string? receivedArguments = null;
        string? receivedWorkingDirectory = null;
        string? receivedIconPath = null;
        var stub = new ConfigurableIpc
        {
            CreateShortcutHandler = (path, name, targetPath, arguments, workingDirectory, iconPath, ct) =>
            {
                receivedPath = path;
                receivedName = name;
                receivedTarget = targetPath;
                receivedArguments = arguments;
                receivedWorkingDirectory = workingDirectory;
                receivedIconPath = iconPath;
                return Task.FromResult($@"{path}\{name}.lnk");
            },
        };
        var service = new FileOperationService(stub);

        var result = await service.CreateShortcutAsync(
            @"C:\test",
            "Notes",
            @"C:\target\notes.txt",
            "--safe",
            @"C:\target",
            @"C:\target\notes.ico");

        Assert.Equal(@"C:\test\Notes.lnk", result);
        Assert.Equal(@"C:\test", receivedPath);
        Assert.Equal("Notes", receivedName);
        Assert.Equal(@"C:\target\notes.txt", receivedTarget);
        Assert.Equal("--safe", receivedArguments);
        Assert.Equal(@"C:\target", receivedWorkingDirectory);
        Assert.Equal(@"C:\target\notes.ico", receivedIconPath);
    }

    [Fact]
    public async Task ReplaceIpc_UsesNewClientForFutureCalls()
    {
        var first = new ConfigurableIpc
        {
            CreateDirectoryHandler = (path, name, ct) => Task.FromResult($@"{path}\old-{name}"),
        };
        var second = new ConfigurableIpc
        {
            CreateDirectoryHandler = (path, name, ct) => Task.FromResult($@"{path}\new-{name}"),
        };
        var service = new FileOperationService(first);

        var before = await service.CreateFolderAsync(@"C:\test", "folder");
        service.ReplaceIpc(second);
        var after = await service.CreateFolderAsync(@"C:\test", "folder");

        Assert.Equal(@"C:\test\old-folder", before);
        Assert.Equal(@"C:\test\new-folder", after);
    }

    [Fact]
    public async Task RenameAsync_ReturnsNewPathFromIpc()
    {
        var stub = new ConfigurableIpc
        {
            RenameEntryHandler = (path, newName, ct) => Task.FromResult($@"C:\test\{newName}")
        };
        var service = new FileOperationService(stub);

        var result = await service.RenameAsync(@"C:\test\old.txt", "new.txt");

        Assert.Equal(@"C:\test\new.txt", result);
    }

    [Fact]
    public async Task TrashAsync_CallsIpcWithCorrectPaths()
    {
        string[]? receivedPaths = null;
        var stub = new ConfigurableIpc
        {
            MoveToTrashHandler = (paths, ct) =>
            {
                receivedPaths = paths;
                return Task.FromResult(new[] { @"C:\$Recycle.Bin\S-1-5-21-1\$R123.txt" });
            }
        };
        var service = new FileOperationService(stub);
        var inputPaths = new[] { @"C:\test\file1.txt", @"C:\test\file2.txt" };

        var result = await service.TrashAsync(inputPaths);

        Assert.Equal(inputPaths, receivedPaths);
        Assert.Equal([@"C:\$Recycle.Bin\S-1-5-21-1\$R123.txt"], result);
    }

    [Fact]
    public void IsConflict_CorrectlyDetectsConflictPrefix()
    {
        var conflictEx = new IpcException(Protocol.ErrApplication, "CONFLICT: file exists");
        var otherEx = new IpcException(Protocol.ErrApplication, "some other error");

        Assert.True(FileOperationService.IsConflict(conflictEx));
        Assert.False(FileOperationService.IsConflict(otherEx));
    }

    [Fact]
    public void FileOperationService_IsNeedsElevation()
    {
        Assert.True(FileOperationService.IsNeedsElevation(new IpcException(Protocol.ErrApplication, "NEEDS_ELEVATION: turn on Developer Mode")));
        Assert.False(FileOperationService.IsNeedsElevation(new IpcException(Protocol.ErrApplication, "Access is denied. (os error 5)")));
    }

    [Fact]
    public void IsTrashUnavailable_CorrectlyDetectsTrashUnavailablePrefix()
    {
        var trashEx = new IpcException(Protocol.ErrApplication, "TRASH_UNAVAILABLE: no trash on this drive");
        var otherEx = new IpcException(Protocol.ErrApplication, "some other error");

        Assert.True(FileOperationService.IsTrashUnavailable(trashEx));
        Assert.False(FileOperationService.IsTrashUnavailable(otherEx));
    }

    [Fact]
    public void TrashUnavailableMessage_HidesRawBackendDetails()
    {
        var error = new IpcException(
            Protocol.ErrApplication,
            "TRASH_UNAVAILABLE: Error during a 'trash' operation: Os { code: -2147024894, description: \"windows error: The system cannot find the file specified. (0x80070002)\" }");

        var message = FileOperationService.TrashUnavailableMessage(error);

        Assert.Contains("Recycle Bin", message);
        Assert.Contains("may no longer be available", message);
        Assert.Contains("location may not support", message);
        Assert.Contains("Delete Permanently", message);
        Assert.DoesNotContain("TRASH_UNAVAILABLE", message);
        Assert.DoesNotContain("-2147024894", message);
        Assert.DoesNotContain("0x80070002", message);
    }

    [Fact]
    public async Task GenerateOperationId_FormatCheck()
    {
        string? capturedOpId = null;
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, dest, opId, conflictAction, ct) =>
            {
                capturedOpId = opId;
                return Task.FromResult(Array.Empty<TransferResult>());
            }
        };
        var service = new FileOperationService(stub);

        await service.CopyAsync(new[] { "a" }, "b", "error");

        Assert.NotNull(capturedOpId);
        Assert.Matches(@"^op_\d+_\d+$", capturedOpId);
    }

    /// <summary>
    /// A very large selection's receipts arrive in pieces ahead of the reply, which then holds none. They are put
    /// together in order, so Undo has every item; pieces of another operation are not this one's.
    /// </summary>
    [Fact]
    public async Task CopyAsync_PutsTogetherReceiptsThatArrivedInPieces()
    {
        var ipc = new ConfigurableIpc();
        ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            void Piece(string operation, params string[] sources) =>
                ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk
                {
                    OperationId = operation,
                    Results = [.. sources.Select(source => new TransferResult
                    {
                        Source = source, Destination = "dst/" + source,
                        Changes = source == "b" ? new() { StreamedPaths = 1 } : null,
                    })],
                });
            Piece("another-copy", "unrelated");
            Piece(id!, "a", "b");
            Piece(id!, "c");
            // The merge receipt of the second item names it by its place among all the receipts.
            ipc.Emit(Protocol.TransferChangesEvent, new TransferChangeChunk
            {
                OperationId = id!, ResultIndex = 1, Field = "files", Paths = ["inner"],
            });
            return Task.FromResult(Array.Empty<TransferResult>());
        };

        var copied = await new FileOperationService(ipc).CopyAsync(["a", "b", "c"], "dst", "error");

        Assert.Equal(["a", "b", "c"], copied.Select(result => result.Source));
        Assert.Equal(["inner"], copied[1].Changes!.Files);
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.TransferResultsEvent));
    }

    /// <summary>The same for a transfer that failed part-way: what it committed arrived in pieces.</summary>
    [Fact]
    public async Task CopyAsync_AFailedTransferKeepsTheCommittedReceiptsThatArrivedInPieces()
    {
        var ipc = new ConfigurableIpc();
        ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk
            {
                OperationId = id!,
                Results = [new TransferResult { Source = "a", Destination = "dst/a" }],
            });
            var outcome = new TransferBatchOutcome
            {
                OperationId = id!, Status = "failed", Committed = [], Skipped = [], Pending = [],
                Failed = [new TransferFailure { Source = "b", Error = "Access is denied" }],
            };
            throw new IpcException(Protocol.ErrApplication, "1 item could not be copied",
                System.Text.Json.JsonSerializer.SerializeToElement(outcome));
        };

        var error = await Assert.ThrowsAsync<TransferOperationException>(
            () => new FileOperationService(ipc).CopyAsync(["a", "b"], "dst", "error"));

        Assert.Equal(["a"], error.Outcome.Committed.Select(result => result.Source));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task CopyAsync_ReassemblesEveryPartialOutcomeField(string status)
    {
        var ipc = new ConfigurableIpc();
        ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            void Send(string field, int offset, object rows)
            {
                var data = new Dictionary<string, object>
                {
                    ["operation_id"] = id!, ["field"] = field, ["offset"] = offset,
                    [field == "committed" ? "results" : field] = rows,
                };
                ipc.Emit(Protocol.TransferResultsEvent,
                    JsonSerializer.SerializeToElement(data).Deserialize<TransferResultChunk>()!);
            }

            ipc.Emit(Protocol.TransferChangesEvent, new TransferChangeChunk
            {
                OperationId = id!, ResultIndex = 0, Field = "files", Offset = 0, Paths = ["owned"],
            });
            Send("committed", 0, new[] { new { source = "a", destination = "dst/a", changes = new { streamed_paths = 1 } } });
            Send("skipped", 0, new[] { new { source = "b", destination = "dst/b" } });
            Send("failed", 0, new[] { new { source = "c", destination = "dst/c", kind = "conflict", error = "exists" } });
            Send("failed", 1, new[] { new { source = "d", destination = "dst/d", kind = "error", error = "failed" } });
            Send("pending", 0, new[] { "e" });
            Send("kept_files", 0, new[] { new { source = "d", destination = "dst/d", bytes = 777, recordId = "lease", generation = 4 } });
            throw new IpcException(Protocol.ErrApplication, status, JsonSerializer.SerializeToElement(new
            {
                operation_id = id, status,
                stream_counts = new { committed = 1, skipped = 1, failed = 2, pending = 1, kept_files = 1 },
            }));
        };

        var task = new FileOperationService(ipc).CopyAsync(["a", "b", "c", "d", "e"], "dst", "error");
        var outcome = status == "failed"
            ? (await Assert.ThrowsAsync<TransferOperationException>(() => task)).Outcome
            : (await Assert.ThrowsAsync<TransferCanceledException>(() => task)).Outcome;
        Assert.Equal(["owned"], Assert.Single(outcome.Committed).Changes!.Files);
        Assert.Equal("b", Assert.Single(outcome.Skipped).Source);
        Assert.Equal(["dst/c", "dst/d"], outcome.Failed.Select(item => item.Destination));
        Assert.True(outcome.Failed[0].IsConflict);
        Assert.Equal(["e"], outcome.Pending);
        var kept = Assert.Single(outcome.KeptFiles);
        Assert.Equal(777UL, kept.Bytes);
        Assert.Equal("lease", kept.RecordId);
        Assert.Equal(4UL, kept.Generation);
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.TransferResultsEvent));
    }

    [Theory]
    [InlineData(0, 2)] // overlap
    [InlineData(2, 2)] // gap
    [InlineData(1, 3)] // missing tail
    public async Task CopyAsync_RejectsAnIncompletePartialOutcome(int secondOffset, int count)
    {
        var ipc = new ConfigurableIpc();
        ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            foreach (var offset in new[] { 0, secondOffset })
                ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk
                {
                    OperationId = id!, Field = "pending", Offset = offset, Pending = ["pending"],
                });
            throw new IpcException(Protocol.ErrApplication, "partial", JsonSerializer.SerializeToElement(new
            {
                operation_id = id, status = "failed",
                stream_counts = new { committed = 0, skipped = 0, failed = 0, pending = count, kept_files = 0 },
            }));
        };
        await Assert.ThrowsAsync<IOException>(() => new FileOperationService(ipc).CopyAsync(["a"], "dst", "error"));
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.TransferResultsEvent));
    }

    [Fact]
    public async Task CopyAsync_ReassemblesLargeMergeReceiptsByOperationAndRoot()
    {
        var ipc = new ConfigurableIpc();
        ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            void Chunk(string operation, int index, string field, string value) =>
                ipc.Emit(Protocol.TransferChangesEvent, new TransferChangeChunk
                {
                    OperationId = operation, ResultIndex = index, Field = field, Paths = [value],
                });
            Chunk("another-copy", 0, "files", "unrelated");
            Chunk(id!, 0, "files", "a");
            Chunk(id!, 1, "created_dirs", "empty");
            Chunk(id!, 1, "directory_revisions", "verified");
            Chunk(id!, 0, "files", "b");
            return Task.FromResult(new TransferResult[] {
                new() { Source = "first", Destination = "dst/first", Changes = new() { StreamedPaths = 2 } },
                new() { Source = "second", Destination = "dst/second", Changes = new() { StreamedPaths = 2 } },
            });
        };
        var copied = await new FileOperationService(ipc).CopyAsync(["first", "second"], "dst", "error");
        Assert.Equal(["a", "b"], copied[0].Changes!.Files);
        Assert.Equal(["empty"], copied[1].Changes!.CreatedDirectories);
        Assert.Equal(["verified"], copied[1].Changes!.DirectoryRevisions);
        Assert.Equal(0, ipc.SubscriptionCount(Protocol.TransferChangesEvent));
    }

    [Fact]
    public async Task CopyAsync_ReportsProgressAndDisposesSubscription()
    {
        var seen = new List<ProgressUpdate>();
        var stub = new ConfigurableIpc();
        stub.CopyWithProgressHandler = (sources, dest, opId, conflictAction, ct) =>
        {
            stub.Emit(
                Protocol.OperationProgressEvent,
                new ProgressUpdate
                {
                    OperationId = opId!,
                    OperationType = "copy",
                    Current = 1,
                    Total = 2,
                    Status = "running",
                });
            return Task.FromResult(Array.Empty<TransferResult>());
        };
        var service = new FileOperationService(stub);

        await service.CopyAsync(
            new[] { "a" },
            "b",
            "error",
            new InlineProgress<ProgressUpdate>(seen.Add));

        Assert.Single(seen);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));

        stub.Emit(
            Protocol.OperationProgressEvent,
            new ProgressUpdate { OperationId = seen[0].OperationId, Status = "running" });
        Assert.Single(seen);
    }

    [Fact]
    public async Task CopyAsync_KeepsOriginalClientWhenIpcIsReplaced()
    {
        var first = new ConfigurableIpc();
        var second = new ConfigurableIpc();
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<TransferResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.CopyWithProgressHandler = (sources, dest, opId, conflictAction, ct) =>
        {
            started.SetResult(opId!);
            return finish.Task;
        };
        second.CopyWithProgressHandler = (sources, dest, opId, conflictAction, ct) =>
            throw new InvalidOperationException("In-flight copy switched IPC clients.");
        var service = new FileOperationService(first);

        var copy = service.CopyAsync(
            ["a"],
            "b",
            "error",
            new InlineProgress<ProgressUpdate>(_ => { }));
        var operationId = await started.Task;
        Assert.Equal(1, first.SubscriptionCount(Protocol.OperationProgressEvent));

        service.ReplaceIpc(second);
        finish.SetResult([]);
        await copy;

        Assert.Matches(@"^op_\d+_\d+$", operationId);
        Assert.Equal(0, first.SubscriptionCount(Protocol.OperationProgressEvent));
        Assert.Equal(0, second.SubscriptionCount(Protocol.OperationProgressEvent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyAsync_CancellationDisposesProgressSubscription(bool lostReply)
    {
        var seen = new List<ProgressUpdate>();
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc();
        stub.CopyWithProgressHandler = (sources, dest, opId, conflictAction, ct) =>
        {
            stub.Emit(
                Protocol.OperationProgressEvent,
                new ProgressUpdate
                {
                    OperationId = opId!,
                    OperationType = "copy",
                    Current = 1,
                    Total = 3,
                    Status = "running",
                });
            cts.Cancel();
            return lostReply ? Task.FromCanceled<TransferResult[]>(cts.Token) : Task.FromResult(Array.Empty<TransferResult>());
        };
        var service = new FileOperationService(stub);

        var copy = service.CopyAsync(["a"], "b", "error", new InlineProgress<ProgressUpdate>(seen.Add), ct: cts.Token);
        if (lostReply)
            Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => copy)).Kind);
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);

        Assert.Single(seen);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));
        stub.Emit(
            Protocol.OperationProgressEvent,
            new ProgressUpdate { OperationId = seen[0].OperationId, OperationType = "copy" });
        Assert.Single(seen);
    }

    [Fact]
    public async Task CancelOperationAsync_CallsNamedIpcCancel()
    {
        string? cancelled = null;
        var stub = new ConfigurableIpc
        {
            CancelOperationHandler = (operationId, ct) =>
            {
                cancelled = operationId;
                return Task.CompletedTask;
            }
        };
        var service = new FileOperationService(stub);

        await service.CancelOperationAsync("op_123_4");

        Assert.Equal("op_123_4", cancelled);
    }

    [Fact]
    public async Task CalculateFolderSizeAsync_CancellationSendsBackendCancel()
    {
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            CalculateFolderSizeHandler = (_, ct) =>
            {
                cts.Cancel();
                return Task.FromCanceled<ulong>(ct);
            },
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CalculateFolderSizeAsync(@"S:\Movies", cts.Token));

        Assert.Equal(1, stub.CancelFolderSizeCalls);
        // The cancel names its folder, so it cannot stop another folder's request.
        Assert.Equal([@"S:\Movies"], stub.CancelFolderSizePaths);
    }

    [Fact]
    public async Task CountFolderItemsAsync_CancellationSendsBackendCancel()
    {
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            CountFolderItemsHandler = (_, ct) =>
            {
                cts.Cancel();
                return Task.FromCanceled<ulong>(ct);
            },
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CountFolderItemsAsync(@"S:\Movies", cts.Token));

        Assert.Equal(1, stub.CancelFolderItemCountCalls);
        Assert.Equal([@"S:\Movies"], stub.CancelFolderItemCountPaths);
    }

    [Fact]
    public async Task GetFolderMetricsAsync_CancellationSendsBackendCancel()
    {
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            GetFolderMetricsHandler = (_, ct) =>
            {
                cts.Cancel();
                return Task.FromCanceled<FolderMetrics>(ct);
            },
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetFolderMetricsAsync(@"S:\Movies", cts.Token));

        Assert.Equal(1, stub.CancelFolderMetricsCalls);
        Assert.Equal([@"S:\Movies"], stub.CancelFolderMetricsPaths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyAsync_TokenCancel_CallsBackendCancelAndWaitsForWorkerCleanup(bool launchSetup)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelRequested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? copyOperationId = null;
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalls = 0;
        var stub = new ConfigurableIpc
        {
            InstallUpdateHandler = (_, _) => Task.CompletedTask,
            CopyWithProgressHandler = async (sources, destination, operationId, conflictAction, ct) =>
            {
                copyOperationId = operationId;
                started.SetResult();
                Assert.False(ct.CanBeCanceled);
                await cleanup.Task;
                return Array.Empty<TransferResult>();
            },
            CancelOperationHandler = (operationId, ct) =>
            {
                Interlocked.Increment(ref cancelCalls);
                cancelRequested.TrySetResult(operationId);
                return Task.CompletedTask;
            }
        };
        var service = new FileOperationService(stub);
        using var cts = new CancellationTokenSource();

        var copyTask = service.CopyAsync(
            [@"C:\a.txt"],
            @"C:\dest",
            "skip",
            ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The launch reply can be followed by a refusal while the UI remains open.
        if (launchSetup) await service.InstallUpdateAsync(CheckedUpdate);
        cts.Cancel();

        var cancelled = await cancelRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(copyTask.IsCompleted);
        cleanup.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copyTask);
        Assert.Equal(copyOperationId, cancelled);
        Assert.False(string.IsNullOrEmpty(cancelled));
        Assert.Equal(1, Volatile.Read(ref cancelCalls));
    }

    [Fact]
    public async Task CopyAsync_ReturnedPartialResultAfterTokenCancel_IsCancellation()
    {
        var journal = TempJournal();
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
            {
                cts.Cancel();
                return Task.FromResult(new[]
                {
                    new TransferResult { Source = sources[0], Destination = Path.Combine(destination, "a.txt") },
                });
            },
        };
        var service = new FileOperationService(stub, journal);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CopyAsync([@"C:\a.txt"], @"C:\dest", "skip", ct: cts.Token));

        var entries = journal.ReadEntries();
        Assert.Contains(entries, entry => entry.OperationType == "copy" && entry.State == "cancelled");
        Assert.DoesNotContain(entries, entry => entry.OperationType == "copy" && entry.State == "completed");
    }

    [Fact]
    public async Task BackendCancellationWithoutLocalTokenNeverReportsCompletion()
    {
        var outcome = new TransferBatchOutcome
        {
            Status = "cancelled",
            Committed = [new TransferResult { Source = @"C:\a", Destination = @"C:\dest\a" }],
            Skipped = [], Failed = [], Pending = [@"C:\b"],
        };
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (_, _, id, _, _) =>
            {
                outcome.OperationId = id!;
                throw new IpcException(Protocol.ErrApplication, "Operation cancelled", JsonSerializer.SerializeToElement(outcome));
            },
        };
        var service = new FileOperationService(stub);
        var error = await Assert.ThrowsAsync<TransferCanceledException>(() =>
            service.CopyAsync([@"C:\a", @"C:\b"], @"C:\dest", "error"));
        Assert.Equal(@"C:\a", error.Committed.Single().Source);
        Assert.Equal(@"C:\b", error.Pending.Single());
        Assert.False(error.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public void StructuredConflictRetryExcludesCommittedAndSkippedSources()
    {
        var outcome = new TransferBatchOutcome
        {
            OperationId = "conflict", Status = "failed",
            Committed = [new TransferResult { Source = @"C:\a", Destination = @"C:\dest\a" }],
            Skipped = [new TransferResult { Source = @"C:\skip", Destination = @"C:\dest\skip" }],
            Failed = [], Pending = [@"C:\b"],
        };
        var error = new TransferOperationException("CONFLICT: destination exists", outcome,
            new IpcException(Protocol.ErrApplication, "CONFLICT: destination exists"));
        Assert.True(FileOperationService.IsConflict(error));
        Assert.Equal(new[] { @"C:\b" }, error.RemainingSources(["c:/A", @"C:\b", "c:/B", @"C:\skip\"]));
    }

    [Fact]
    public async Task CopyAsync_IpcPartialFailure_ThrowsTransferOperationException()
    {
        static object Outcome(string? operationId) => new
        {
            operation_id = operationId,
            status = "failed",
            committed = new[]
            {
                new { source = @"C:\a.txt", destination = @"C:\dest\a.txt" },
            },
            skipped = Array.Empty<object>(),
            failed = new[]
            {
                new { source = @"C:\b.txt", error = "missing" },
            },
            pending = new[] { @"C:\c.txt" },
        };
        string? requestedId = null;
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
            {
                requestedId = operationId;
                var data = JsonSerializer.SerializeToElement(Outcome(operationId));
                throw new IpcException(Protocol.ErrApplication, "copy failed", data);
            },
        };
        var service = new FileOperationService(stub);

        var error = await Assert.ThrowsAsync<TransferOperationException>(() =>
            service.CopyAsync([@"C:\a.txt", @"C:\b.txt", @"C:\c.txt"], @"C:\dest", "skip"));

        Assert.Equal("copy failed", error.Message);
        Assert.Equal(requestedId, error.Outcome.OperationId);
        Assert.Equal(@"C:\dest\a.txt", error.Outcome.Committed.Single().Destination);
        Assert.Equal(@"C:\b.txt", error.Outcome.Failed.Single().Source);
        Assert.Equal(@"C:\c.txt", error.Outcome.Pending.Single());
    }

    [Fact]
    public async Task CopyAsync_FailuresCarryDestinationAndKind_AndConflictsAreRecognisedByKind()
    {
        static object Outcome(string? operationId) => new
        {
            operation_id = operationId,
            status = "failed",
            committed = new[] { new { source = @"C:\src\ok.txt", destination = @"C:\dest\ok.txt" } },
            skipped = Array.Empty<object>(),
            failed = new[]
            {
                new
                {
                    source = @"C:\src\Album\same.jpg",
                    destination = @"C:\dest\Album\same.jpg",
                    kind = "conflict",
                    error = @"CONFLICT: destination already exists: C:\dest\Album\same.jpg",
                },
            },
            pending = Array.Empty<string>(),
        };
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
                throw new IpcException(Protocol.ErrApplication, "copy failed", JsonSerializer.SerializeToElement(Outcome(operationId))),
        };
        var service = new FileOperationService(stub);

        var error = await Assert.ThrowsAsync<TransferOperationException>(() =>
            service.CopyAsync([@"C:\src\ok.txt", @"C:\src\Album"], @"C:\dest", "error"));

        var failure = error.Outcome.Failed.Single();
        Assert.Equal(@"C:\dest\Album\same.jpg", failure.Destination);
        Assert.Equal("conflict", failure.Kind);
        Assert.True(failure.IsConflict);
        Assert.True(FileOperationService.IsConflict(error), "a conflict kind counts even when the message is generic");
    }

    [Fact]
    public async Task CopyItemsAsync_SendsExactItemsAsTargetedRetry()
    {
        TransferItemRequest[]? sent = null;
        string? sentDestination = null;
        var stub = new ConfigurableIpc
        {
            CopyItemsWithProgressHandler = (items, destination, operationId, ct) =>
            {
                sent = items;
                sentDestination = destination;
                return Task.FromResult(items
                    .Select(item => new TransferResult { Source = item.Source, Destination = item.Destination })
                    .ToArray());
            },
        };
        var service = new FileOperationService(stub);
        var items = new[]
        {
            new TransferItemRequest { Source = @"C:\src\Album\same.jpg", Destination = @"C:\dest\Album\same.jpg", Action = "replace" },
            new TransferItemRequest { Source = @"C:\src\Album\other.jpg", Destination = @"C:\dest\Album\other.jpg", Action = "keep-both" },
        };

        var results = await service.CopyItemsAsync(items, @"C:\dest");

        Assert.Same(items, sent);
        Assert.Equal(@"C:\dest", sentDestination);
        Assert.Equal(2, results.Length);
        Assert.Equal(@"C:\dest\Album\same.jpg", results[0].Destination);
        Assert.Single(stub.ItemRetries);
    }

    [Fact]
    public async Task MoveAsync_TokenCancel_CallsBackendCancelAndWaitsForWorkerCleanup()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelRequested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? moveOperationId = null;
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalls = 0;
        var stub = new ConfigurableIpc
        {
            MoveWithProgressHandler = async (sources, destination, operationId, conflictAction, ct) =>
            {
                moveOperationId = operationId;
                started.SetResult();
                Assert.False(ct.CanBeCanceled);
                await cleanup.Task;
                return Array.Empty<TransferResult>();
            },
            CancelOperationHandler = (operationId, ct) =>
            {
                Interlocked.Increment(ref cancelCalls);
                cancelRequested.TrySetResult(operationId);
                return Task.CompletedTask;
            }
        };
        var service = new FileOperationService(stub);
        using var cts = new CancellationTokenSource();

        var moveTask = service.MoveAsync(
            [@"C:\a.txt"],
            @"C:\dest",
            "skip",
            ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        var cancelled = await cancelRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(moveTask.IsCompleted);
        cleanup.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask);
        Assert.Equal(moveOperationId, cancelled);
        Assert.False(string.IsNullOrEmpty(cancelled));
        Assert.Equal(1, Volatile.Read(ref cancelCalls));
    }

    [Fact]
    public async Task SearchAsync_StreamsEventsAndDisposesSubscriptions()
    {
        var batches = new List<SearchResult[]>();
        var completes = new List<int>();
        var stub = new ConfigurableIpc
        {
            SearchFilesHandler = (options, onBatch, onComplete, ct) =>
            {
                onBatch?.Invoke(new[] { new SearchResult { Name = "alpha.txt", Path = @"C:\alpha.txt" } });
                onComplete?.Invoke(1);
                return Task.FromResult(new[] { new SearchResult { Name = "alpha.txt", Path = @"C:\alpha.txt" } });
            }
        };
        var service = new FileOperationService(stub);

        var results = await service.SearchAsync(
            new SearchOptions { Query = "alpha", SearchPath = @"C:\" },
            batches.Add,
            completes.Add);

        Assert.Single(results);
        Assert.Single(batches);
        Assert.Equal([1], completes);
    }

    [Fact]
    public async Task DiskCleanupAsync_CancellationDisposesProgressSubscription()
    {
        var seen = new List<ProgressUpdate>();
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc();
        stub.DiskCleanupHandler = (path, minSize, opId, ct) =>
        {
            stub.Emit(
                Protocol.OperationProgressEvent,
                new ProgressUpdate
                {
                    OperationId = opId!,
                    OperationType = "cleanup",
                    Current = 1,
                    Total = 10,
                    Status = "running",
                });
            cts.Cancel();
            return Task.FromCanceled<CleanupResult>(ct);
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DiskCleanupAsync(
                @"C:\test",
                1024,
                new InlineProgress<ProgressUpdate>(seen.Add),
                cts.Token));

        var seenAfterCancel = seen.Count;
        Assert.True(seenAfterCancel >= 1);
        Assert.Equal(1, stub.CancelDiskCleanupCalls);
        Assert.Equal(seen[0].OperationId, stub.LastDiskCleanupCancelOperationId);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));
        stub.Emit(
            Protocol.OperationProgressEvent,
            new ProgressUpdate { OperationId = seen[0].OperationId, OperationType = "cleanup" });
        Assert.Equal(seenAfterCancel, seen.Count);
    }

    [Fact]
    public async Task DuplicateCheckAsync_CancellationDisposesProgressSubscription()
    {
        var seen = new List<ProgressUpdate>();
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc();
        stub.DuplicateCheckHandler = (path, options, opId, ct) =>
        {
            stub.Emit(
                Protocol.OperationProgressEvent,
                new ProgressUpdate
                {
                    OperationId = opId!,
                    OperationType = "duplicate-check",
                    Current = 1,
                    Total = 10,
                    Status = "running",
                });
            cts.Cancel();
            return Task.FromCanceled<DuplicateCheckResult>(ct);
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DuplicateCheckAsync(
                @"C:\test",
                new DuplicateScanOptions { MinSize = 1024 },
                new InlineProgress<ProgressUpdate>(seen.Add),
                cts.Token));

        var seenAfterCancel = seen.Count;
        Assert.True(seenAfterCancel >= 1);
        Assert.Equal(1, stub.CancelDuplicateCheckCalls);
        Assert.Equal(seen[0].OperationId, stub.LastDuplicateCancelOperationId);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));
        stub.Emit(
            Protocol.OperationProgressEvent,
            new ProgressUpdate { OperationId = seen[0].OperationId, OperationType = "duplicate-check" });
        Assert.Equal(seenAfterCancel, seen.Count);
    }

    private static readonly UpdateOffer CheckedUpdate =
        new("2.0.0", "stable", "https://example.invalid/setup.exe", new string('b', 64), 100);

    [Fact]
    public async Task InstallUpdateAsync_ForwardsCheckedOfferReportsProgressAndDisposesSubscription()
    {
        var seen = new List<long[]>();
        var stub = new ConfigurableIpc();
        stub.InstallUpdateHandler = (offer, ct) =>
        {
            Assert.Same(CheckedUpdate, offer);
            stub.Emit(Protocol.UpdateChunkEvent, new long[] { 42, 100 });
            return Task.CompletedTask;
        };
        var service = new FileOperationService(stub);

        await service.InstallUpdateAsync(CheckedUpdate, new InlineProgress<long[]>(seen.Add));

        Assert.Single(seen);
        Assert.Equal(new long[] { 42, 100 }, seen[0]);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.UpdateChunkEvent));

        stub.Emit(Protocol.UpdateChunkEvent, new long[] { 100, 100 });
        Assert.Single(seen);
    }

    [Fact]
    public async Task InstallUpdateAsync_CancellationReleasesProgressAndClosesJournalEntry()
    {
        using var cancellation = new CancellationTokenSource();
        var journal = TempJournal();
        var stub = new ConfigurableIpc
        {
            InstallUpdateHandler = (offer, ct) =>
            {
                Assert.Same(CheckedUpdate, offer);
                Assert.Equal(cancellation.Token, ct);
                cancellation.Cancel();
                return Task.FromCanceled(ct);
            }
        };
        var service = new FileOperationService(stub, journal);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InstallUpdateAsync(
            CheckedUpdate, new InlineProgress<long[]>(_ => { }), cancellation.Token));
        Assert.Equal(0, stub.SubscriptionCount(Protocol.UpdateChunkEvent));
        Assert.Single(journal.ReadEntries(), entry => entry.OperationType == "update" && entry.State == "cancelled");
    }

    [Fact]
    public async Task OperationJournal_RecordsTransferLifecycle()
    {
        var journal = TempJournal();
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
            {
                Assert.NotNull(operationId);
                return Task.FromResult(new[]
                {
                    new TransferResult { Source = sources[0], Destination = Path.Combine(destination, "a.txt") },
                });
            },
        };
        var service = new FileOperationService(stub, journal);

        await service.CopyAsync([@"C:\a.txt"], @"C:\dest", "replace");

        var entries = journal.ReadEntries();
        Assert.Equal(["started", "completed"], entries.Select(entry => entry.State));
        Assert.All(entries, entry => Assert.Equal("copy", entry.OperationType));
        Assert.Equal(@"C:\a.txt", entries[0].Sources.Single());
        Assert.Equal(@"C:\dest", entries[0].Destination);
        Assert.Equal(entries[0].OperationId, entries[1].OperationId);
    }

    [Fact]
    public async Task OperationJournal_RecordsScanLifecycle()
    {
        var journal = TempJournal();
        var stub = new ConfigurableIpc
        {
            DiskCleanupHandler = (directory, minSize, operationId, ct) =>
            {
                Assert.Equal(@"C:\temp", directory);
                Assert.Equal(1024UL, minSize);
                Assert.NotNull(operationId);
                return Task.FromResult(new CleanupResult { ScannedFiles = 3 });
            },
            DuplicateCheckHandler = (directory, options, operationId, ct) =>
            {
                Assert.Equal(@"C:\temp", directory);
                Assert.Equal(2048UL, options?.MinSize);
                Assert.Equal(4096UL, options?.PartialHashBytes);
                Assert.NotNull(operationId);
                return Task.FromResult(new DuplicateCheckResult { ScannedFiles = 4 });
            },
        };
        var service = new FileOperationService(stub, journal);

        await service.DiskCleanupAsync(@"C:\temp", 1024);
        await service.DuplicateCheckAsync(
            @"C:\temp",
            new DuplicateScanOptions { MinSize = 2048, PartialHashBytes = 4096 });

        var entries = journal.ReadEntries();
        var cleanup = entries.Where(entry => entry.OperationType == "cleanup").ToList();
        var duplicates = entries.Where(entry => entry.OperationType == "duplicate-check").ToList();

        Assert.Equal(["started", "completed"], cleanup.Select(entry => entry.State));
        Assert.Equal(["started", "completed"], duplicates.Select(entry => entry.State));
        Assert.Equal(@"C:\temp", cleanup[0].Sources.Single());
        Assert.Equal(@"C:\temp", duplicates[0].Sources.Single());
        Assert.Equal(cleanup[0].OperationId, cleanup[1].OperationId);
        Assert.Equal(duplicates[0].OperationId, duplicates[1].OperationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperationJournal_RecordsCancellationAndFailure(bool lostReply)
    {
        var journal = TempJournal();
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
            {
                cts.Cancel();
                return lostReply ? Task.FromCanceled<TransferResult[]>(cts.Token) : Task.FromResult(Array.Empty<TransferResult>());
            },
            CancelOperationHandler = (operationId, ct) => Task.CompletedTask,
            InstallUpdateHandler = (_, _) => throw new InvalidOperationException("signature mismatch"),
        };
        var service = new FileOperationService(stub, journal);

        var copy = service.CopyAsync([@"C:\a.txt"], @"C:\dest", "skip", ct: cts.Token);
        if (lostReply)
            Assert.Equal(IpcErrorKind.Transport, (await Assert.ThrowsAsync<IpcException>(() => copy)).Kind);
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallUpdateAsync(CheckedUpdate));

        var entries = journal.ReadEntries();
        Assert.Contains(entries, entry => entry.OperationType == "copy" && entry.State == (lostReply ? "failed" : "cancelled"));
        var failedUpdate = Assert.Single(entries, entry => entry.OperationType == "update" && entry.State == "failed");
        Assert.Contains("signature mismatch", failedUpdate.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectionMethods_CallTypedIpc()
    {
        string? previewPath = null;
        ulong? previewSize = null;
        string? checksumPath = null;
        (string A, string B)? compared = null;
        var stub = new ConfigurableIpc
        {
            ReadFilePreviewHandler = (path, maxSize, ct) =>
            {
                previewPath = path;
                previewSize = maxSize;
                return Task.FromResult(new FilePreview
                {
                    FileType = "text",
                    MimeType = "text/plain",
                    Content = "hello",
                    Encoding = "utf-8",
                    Size = 5,
                });
            },
            ComputeChecksumHandler = (path, ct) =>
            {
                checksumPath = path;
                return Task.FromResult(new Checksums { Md5 = "m", Sha1 = "s1", Sha256 = "s256" });
            },
            CompareFilesHandler = (pathA, pathB, ct) =>
            {
                compared = (pathA, pathB);
                return Task.FromResult(new FileComparison { LeftPath = pathA, RightPath = pathB, Identical = true });
            },
        };
        var service = new FileOperationService(stub);

        var preview = await service.ReadFilePreviewAsync(@"C:\a.txt", 512);
        var checksums = await service.ComputeChecksumAsync(@"C:\a.txt");
        var comparison = await service.CompareFilesAsync(@"C:\a.txt", @"C:\b.txt");

        Assert.Equal("hello", preview.Content);
        Assert.Equal(@"C:\a.txt", previewPath);
        Assert.Equal(512ul, previewSize);
        Assert.Equal(@"C:\a.txt", checksumPath);
        Assert.Equal("s256", checksums.Sha256);
        Assert.Equal((@"C:\a.txt", @"C:\b.txt"), compared);
        Assert.True(comparison.Identical);
    }

    [Fact]
    public async Task ArchiveMethods_CallTypedIpc()
    {
        string? listed = null;
        bool capabilitiesRequested = false;
        (string Archive, string Destination)? extracted = null;
        (string[] Paths, string Archive, string Format)? created = null;
        string? extractOperationId = "unset";
        string? createOperationId = "unset";
        var stub = new ConfigurableIpc
        {
            ListArchiveHandler = (path, ct) =>
            {
                listed = path;
                return Task.FromResult(new ArchiveInfo
                {
                    Path = path,
                    Format = "zip",
                    Entries =
                    [
                        new ArchiveEntry { Name = "notes.txt", Path = "notes.txt", Size = 5 },
                    ],
                    TotalSize = 5,
                    CompressedSize = 4,
                });
            },
            GetArchiveCapabilitiesHandler = ct =>
            {
                capabilitiesRequested = true;
                return Task.FromResult(new ArchiveCapabilities
                {
                    Formats =
                    [
                        new ArchiveFormatCapability
                        {
                            Format = "zip",
                            Extension = ".zip",
                            CanCreate = true,
                        },
                    ],
                });
            },
            ExtractArchiveHandler = (archive, destination, operationId, ct) =>
            {
                extracted = (archive, destination);
                extractOperationId = operationId;
                return Task.CompletedTask;
            },
            CreateArchiveHandler = (paths, archive, format, operationId, ct) =>
            {
                created = (paths, archive, format);
                createOperationId = operationId;
                return Task.CompletedTask;
            },
        };
        var service = new FileOperationService(stub);

        var info = await service.ListArchiveAsync(@"C:\pack.zip");
        var capabilities = await service.GetArchiveCapabilitiesAsync();
        await service.ExtractArchiveAsync(@"C:\pack.zip", @"C:\out");
        await service.CreateArchiveAsync([@"C:\a.txt", @"C:\b.txt"], @"C:\pack.zip", "zip");

        Assert.Equal(@"C:\pack.zip", listed);
        Assert.Equal("notes.txt", info.Entries[0].Name);
        Assert.True(capabilitiesRequested);
        Assert.Equal("zip", capabilities.Formats[0].Format);
        Assert.Equal((@"C:\pack.zip", @"C:\out"), extracted);
        Assert.Null(extractOperationId);
        Assert.Null(createOperationId);
        Assert.NotNull(created);
        Assert.Equal([@"C:\a.txt", @"C:\b.txt"], created.Value.Paths);
        Assert.Equal(@"C:\pack.zip", created.Value.Archive);
        Assert.Equal("zip", created.Value.Format);
    }

    [Fact]
    public async Task ExtractArchiveTrackedAsync_SendsOperationIdAndReportsMatchingProgress()
    {
        string? sentOperationId = null;
        string? startedOperationId = null;
        var sentToken = new CancellationToken(canceled: true);
        (string Archive, string Destination)? extracted = null;
        var reported = new List<ProgressUpdate>();
        var stub = new ConfigurableIpc();
        stub.ExtractArchiveHandler = (archive, destination, operationId, ct) =>
        {
            extracted = (archive, destination);
            sentOperationId = operationId;
            sentToken = ct;
            stub.Emit(Protocol.OperationProgressEvent, new ProgressUpdate
            {
                OperationId = "archive-someone-else",
                OperationType = "extract-archive",
                Current = 1,
                Total = 2,
                Status = "running",
            });
            stub.Emit(Protocol.OperationProgressEvent, new ProgressUpdate
            {
                OperationId = operationId!,
                OperationType = "extract-archive",
                Current = 50,
                Total = 100,
                Status = "running",
            });
            return Task.CompletedTask;
        };
        var service = new FileOperationService(stub);

        await service.ExtractArchiveTrackedAsync(
            @"C:\pack.7z",
            @"C:\out",
            new InlineProgress<ProgressUpdate>(reported.Add),
            id => startedOperationId = id,
            CancellationToken.None);

        Assert.Equal((@"C:\pack.7z", @"C:\out"), extracted);
        Assert.NotNull(sentOperationId);
        Assert.Matches("^archive-[0-9a-f]{32}$", sentOperationId);
        Assert.Equal(sentOperationId, startedOperationId);
        Assert.False(sentToken.CanBeCanceled);
        var update = Assert.Single(reported);
        Assert.Equal(sentOperationId, update.OperationId);
        Assert.Equal(50UL, update.Current);
        Assert.Null(stub.LastCancelledOperationId);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));
    }

    [Fact]
    public async Task ExtractArchiveTrackedAsync_CancelSendsCancelOperationOnceAndThrowsCanceled()
    {
        var requestSent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new List<string>();
        var stub = new ConfigurableIpc
        {
            ExtractArchiveHandler = (archive, destination, operationId, ct) =>
            {
                requestSent.TrySetResult(operationId!);
                return reply.Task;
            },
            CancelOperationHandler = (operationId, ct) =>
            {
                lock (cancelled)
                {
                    cancelled.Add(operationId);
                }

                // The service fails the request with the protocol's cancelled message.
                reply.TrySetException(new IpcException(-32000, FileOperationService.ArchiveCancelledMessage));
                return Task.CompletedTask;
            },
        };
        var service = new FileOperationService(stub);
        using var cts = new CancellationTokenSource();

        var run = service.ExtractArchiveTrackedAsync(
            @"C:\pack.7z",
            @"C:\out",
            new InlineProgress<ProgressUpdate>(_ => { }),
            null,
            cts.Token);
        var operationId = await requestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        cts.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.Equal([operationId], cancelled);
        Assert.Equal("Archive operation cancelled", FileOperationService.ArchiveCancelledMessage);
    }

    [Fact]
    public async Task ExtractArchiveTrackedAsync_CancelledReplyWithoutCancelThrowsCanceled()
    {
        var stub = new ConfigurableIpc
        {
            ExtractArchiveHandler = (archive, destination, operationId, ct) =>
                Task.FromException(new IpcException(-32000, FileOperationService.ArchiveCancelledMessage)),
        };
        var service = new FileOperationService(stub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExtractArchiveTrackedAsync(
            @"C:\pack.7z",
            @"C:\out",
            new InlineProgress<ProgressUpdate>(_ => { }),
            null,
            CancellationToken.None));
        Assert.Null(stub.LastCancelledOperationId);
    }

    [Fact]
    public async Task ExtractArchiveTrackedAsync_OtherFailuresKeepTheirMessage()
    {
        var stub = new ConfigurableIpc
        {
            ExtractArchiveHandler = (archive, destination, operationId, ct) =>
                Task.FromException(new IpcException(-32000, "7-Zip support requires the SumaFile 7-Zip plugin.")),
        };
        var service = new FileOperationService(stub);

        var exception = await Assert.ThrowsAsync<IpcException>(() => service.ExtractArchiveTrackedAsync(
            @"C:\pack.7z",
            @"C:\out",
            new InlineProgress<ProgressUpdate>(_ => { }),
            null,
            CancellationToken.None));
        Assert.Equal("7-Zip support requires the SumaFile 7-Zip plugin.", exception.Message);
        Assert.Equal(0, stub.SubscriptionCount(Protocol.OperationProgressEvent));
    }

    [Fact]
    public async Task CreateArchiveTrackedAsync_SendsOperationIdAndFormat()
    {
        (string[] Paths, string Archive, string Format, string? OperationId)? created = null;
        string? startedOperationId = null;
        var reported = new List<ProgressUpdate>();
        var stub = new ConfigurableIpc();
        stub.CreateArchiveHandler = (paths, archive, format, operationId, ct) =>
        {
            created = (paths, archive, format, operationId);
            stub.Emit(Protocol.OperationProgressEvent, new ProgressUpdate
            {
                OperationId = operationId!,
                OperationType = "create-archive",
                Current = 3,
                Total = 4,
                Status = "running",
            });
            return Task.CompletedTask;
        };
        var service = new FileOperationService(stub);

        await service.CreateArchiveTrackedAsync(
            [@"C:\a.txt", @"C:\b.txt"],
            @"C:\pack.7z",
            "7z",
            new InlineProgress<ProgressUpdate>(reported.Add),
            id => startedOperationId = id,
            CancellationToken.None);

        Assert.NotNull(created);
        Assert.Equal([@"C:\a.txt", @"C:\b.txt"], created.Value.Paths);
        Assert.Equal(@"C:\pack.7z", created.Value.Archive);
        Assert.Equal("7z", created.Value.Format);
        Assert.Matches("^archive-[0-9a-f]{32}$", created.Value.OperationId);
        Assert.Equal(created.Value.OperationId, startedOperationId);
        Assert.Equal(created.Value.OperationId, Assert.Single(reported).OperationId);
    }

    [Fact]
    public async Task SettingsMethods_CallTypedIpc()
    {
        string? requestedKey = null;
        (string Key, string Value)? saved = null;
        var stub = new ConfigurableIpc
        {
            GetDbSettingHandler = (key, ct) =>
            {
                requestedKey = key;
                return Task.FromResult<string?>("{\"version\":1}");
            },
            SetDbSettingHandler = (key, value, ct) =>
            {
                saved = (key, value);
                return Task.CompletedTask;
            },
        };
        var service = new FileOperationService(stub);

        var value = await service.GetSettingAsync("winui.workspace.layout.v1");
        await service.SetSettingAsync("winui.workspace.layout.v1", "{\"version\":1}");

        Assert.Equal("winui.workspace.layout.v1", requestedKey);
        Assert.Equal("{\"version\":1}", value);
        Assert.Equal(("winui.workspace.layout.v1", "{\"version\":1}"), saved);
    }

    [Fact]
    public async Task CopyAsync_CancelAfterSomeFilesCommit_PreservesCommittedAndPendingInTransferCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var stub = new ConfigurableIpc
        {
            CopyWithProgressHandler = (sources, destination, operationId, conflictAction, ct) =>
            {
                cts.Cancel();
                return Task.FromResult(new[]
                {
                    new TransferResult { Source = sources[0], Destination = Path.Combine(destination, "a.txt") },
                });
            },
        };
        var service = new FileOperationService(stub);

        var canceled = await Assert.ThrowsAsync<TransferCanceledException>(() =>
            service.CopyAsync([@"C:\a.txt", @"C:\b.txt", @"C:\c.txt"], @"C:\dest", "keep-both", ct: cts.Token));

        Assert.Equal("cancelled", canceled.Outcome.Status);
        var committed = Assert.Single(canceled.Committed);
        Assert.Equal(@"C:\a.txt", committed.Source);
        Assert.Equal(@"C:\dest\a.txt", committed.Destination);
        Assert.Equal([@"C:\b.txt", @"C:\c.txt"], canceled.Pending);
        Assert.Equal(canceled.Committed, canceled.Outcome.Committed);
        Assert.Equal(canceled.Pending, canceled.Outcome.Pending);
    }

    private static OperationJournal TempJournal()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"sumafile-operation-journal-{Guid.NewGuid():N}.jsonl");
        return new OperationJournal(path);
    }
}
