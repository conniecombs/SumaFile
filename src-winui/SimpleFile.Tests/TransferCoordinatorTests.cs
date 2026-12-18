using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>Exercise real queue rows and service receipts. Only the IPC peer and the window are scripted.</summary>
public sealed class TransferCoordinatorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sumafile-coordinator-");
    private readonly FakeExplorerBackend _backend = FakeExplorerBackend.Typical();
    private readonly ConfigurableIpc _ipc = new();
    private readonly ScriptedTransferPrompts _prompts = new();
    private readonly Presentation _ui = new();
    private readonly ExplorerWorkspace _workspace;
    private readonly string _destination;
    private string Source(string name) => Path.Combine(_root.FullName, "in", name);
    private string Target(string name) => Path.Combine(_destination, name);

    public TransferCoordinatorTests()
    {
        _destination = _root.CreateSubdirectory("out").FullName;
        _workspace = new ExplorerWorkspace(_backend, new FileOperationService(_ipc));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Presentation : ITransferPresentation
    {
        internal bool Current = true;
        internal List<string> Passes { get; } = [];
        internal List<UndoStack?> UndoUpdates { get; } = [];
        internal List<(int Count, int Skipped, bool Undoable, int Children)> Completions { get; } = [];
        internal List<string> Errors { get; } = [];
        internal List<string> Warnings { get; } = [];
        internal TransferOperationViewModel Row { get; private set; } = null!;

        public bool IsCurrent(ExplorerWorkspace workspace) => Current;
        public void StartTransferProgress(TransferOperationViewModel operation, string operationId)
        {
            Row = operation;
            operation.SetOperationId(operationId);
            Passes.Add(operationId);
        }

        public void OnTransferProgress(TransferOperationViewModel operation, ProgressUpdate update) =>
            operation.ApplyProgress(update);
        public void UndoChanged(TransferOperationViewModel operation, UndoStack? undo) => UndoUpdates.Add(undo);
        public void CompleteTransferProgress(bool move, int itemCount, string destination, int skipped,
            bool undoable, int skippedChildren) => Completions.Add((itemCount, skipped, undoable, skippedChildren));
        public void ShowWarning(string title, string message) => Warnings.Add(message);
        public void ShowError(string title, string message) => Errors.Add(message);
    }

    private async Task<TransferOperationViewModel> RunAsync(string[] sources, bool move = false,
        TransferItemRequest[]? items = null, string? decision = null, TransferTarget? chosen = null,
        IReadOnlyList<TransferKept>? kept = null, TransferPolicy? policy = null)
    {
        var runner = new TransferCoordinator(_workspace, _prompts, _ui);
        var row = new TransferManagerViewModel().Enqueue(sources, _destination, move, (operation, token) =>
        {
            operation.ChosenFolder = chosen;
            operation.PolicyOverride = policy;
            if (kept is not null)
            {
                operation.RequireFreshScan = true;
                operation.NoteKept(kept);
            }
            return runner.RunAsync(operation, token, items, decision);
        });
        await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(20));
        return row;
    }

    private Task<TransferOperationViewModel> RetryAsync(TransferOperationViewModel report)
    {
        Assert.True(report.CanRetry);
        var items = Assert.IsType<TransferItemRequest[]>(report.FailedRetryItems);
        Assert.NotEmpty(items);
        var targets = new PathSet(items.Select(item => item.Destination));
        report.RetireFailedRetry();
        Assert.False(report.CanRetry);
        return RunAsync(items.Select(item => item.Source).ToArray(), report.Move, items, chosen: report.ChosenFolder,
            kept: report.KeptFiles.Where(file => targets.Contains(file.Destination)).ToArray());
    }

    private TransferResult Receipt(string name, bool omitted = false) => new()
    {
        Source = Source(name), Destination = Target(name), Revision = "receipt-" + name, StreamsOmitted = omitted,
    };

    private TransferFailure Failure(string name, string kind = "error") => new()
    {
        Source = Source(name), Destination = Target(name), Kind = kind, Error = "Access denied",
    };

    // Exercise the actual service's conversion of an IPC error with partial receipts.
    private static IpcException Interrupted(string? id, TransferBatchOutcome outcome)
    {
        outcome.OperationId = id!;
        if (outcome.Status.Length == 0) outcome.Status = "failed";
        return new IpcException(Protocol.ErrApplication, "Transfer interrupted", JsonSerializer.SerializeToElement(outcome));
    }

    private static TransferPreflight Warning() => new() { NeededBytes = 10, FreeBytes = 1, Complete = true };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedCopyResultsAreReportedOnceEvenIfCancelled(bool cancel)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            if (cancel) _ui.Row.CancelToken();
            throw Interrupted(id, new()
            {
                Status = cancel ? "cancelled" : "failed",
                Committed = [Receipt("done")],
                Failed = [Failure("conflict", "conflict"), Failure("b", "uncertain")],
                Pending = [Source("c")],
                KeptFiles = [new() { Source = Source("b"), Destination = Target("b"), Bytes = 7 }],
            });
        };

        var row = await RunAsync([Source("done"), Source("conflict"), Source("b"), Source("c")]);

        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.True(row.HasUnconfirmedResults);
        Assert.True(row.CanRetry);
        Assert.True(row.CanRemove);
        Assert.Equal("Retry failed files", row.RetryText);
        Assert.Equal([Source("conflict"), Source("b")], row.FailedRetryItems!.Select(item => item.Source));
        Assert.All(row.FailedRetryItems!, item => Assert.Equal("error", item.Action));
        Assert.Equal(7UL, Assert.Single(row.KeptFiles).Bytes);
        Assert.Equal([Source("c")], row.LeftPending);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        Assert.Equal(2, Assert.Single(row.Evidence!.Review(false).Counts).Failed);
        Assert.Empty(_prompts.Calls);
        Assert.Single(_ui.Passes);
        Assert.Single(_ui.Warnings);
        Assert.Empty(_ui.Completions);
        Assert.Empty(_ipc.ItemRetries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothCopiesAreReportedButUndoOnlyRemovesTheOwnedFile(bool interrupted)
    {
        var reconciled = Target("reconciled.jpg");
        var owned = Target("owned.jpg");
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            File.WriteAllText(reconciled, "matched after lost reply");
            File.WriteAllText(owned, "owned");
            // The service reports an empty set of changes when only the contents were confirmed.
            var match = new TransferResult { Source = Source("reconciled.jpg"), Destination = reconciled, Changes = new() };
            var copy = new TransferResult { Source = Source("owned.jpg"), Destination = owned, Revision = FileRevision.Read(owned) };
            if (interrupted)
                throw Interrupted(id, new() { Committed = [match, copy], Failed = [Failure("other.jpg", "uncertain")] });

            _ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk { OperationId = id!, Results = [match] });
            return Task.FromResult(new[] { copy });
        };
        var recycled = Path.Combine(_root.FullName, "recycled");
        _ipc.MoveToTrashHandler = (paths, _) =>
        {
            Assert.Equal(owned, Assert.Single(paths));
            File.Move(owned, recycled);
            return Task.FromResult(new[] { recycled });
        };

        string[] sources = [Source("reconciled.jpg"), Source("owned.jpg")];
        var row = await RunAsync(interrupted ? [.. sources, Source("other.jpg")] : sources);

        Assert.Equal(interrupted ? TransferOperationStatus.Failed : TransferOperationStatus.Completed, row.Status);
        Assert.Equal(2, Assert.Single(row.Evidence!.Review(false).Counts).Committed);
        if (interrupted) Assert.Equal(Source("other.jpg"), Assert.Single(row.FailedRetryItems!).Source);
        Assert.Same(_workspace.Undo, Assert.Single(_ui.UndoUpdates));
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        await _workspace.Undo.UndoAsync();
        Assert.False(_workspace.Undo.CanUndo);
        Assert.Equal("owned", File.ReadAllText(recycled));
        Assert.Equal("matched after lost reply", File.ReadAllText(reconciled));
        Assert.Empty(_prompts.Calls);
    }

    [Fact]
    public async Task APartialMoveNeverReplaysAnAmbiguousSourceOrItsParent()
    {
        _ipc.MoveWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Committed = [Receipt("done")],
            Failed = [Failure("folder"), Failure(Path.Combine("folder", "b"), "uncertain"), Failure("c")],
            Pending = [Source("folder"), Source("other")],
        });

        var row = await RunAsync([Source("done"), Source("folder"), Source("c"), Source("other")], move: true);

        Assert.True(row.HasUnconfirmedResults);
        Assert.True(row.CanRemove);
        Assert.Empty(_prompts.Calls);
        Assert.Single(_ui.Passes);
        var item = Assert.Single(row.FailedRetryItems!);
        Assert.Equal(Source("c"), item.Source);
        Assert.Equal(Target("c"), item.Destination);
        Assert.Equal("error", item.Action);
        Assert.False(item.AllowStreamLoss);

        // If the one eligible retry also loses its reply, the new report has no replayable work.
        _ipc.MoveItemsWithProgressHandler = (_, _, id, _) => throw Interrupted(id, new()
        {
            Failed = [Failure("c", "uncertain")],
        });
        var retried = await RetryAsync(row);
        Assert.Equal(1, _ipc.MoveWithProgressCalls);
        var sent = Assert.Single(Assert.Single(_ipc.ItemRetries));
        Assert.Equal(Source("c"), sent.Source);
        Assert.Equal(Target("c"), sent.Destination);
        Assert.True(retried.HasUnconfirmedResults);
        Assert.False(retried.CanRetry);
        Assert.Empty(_prompts.Calls);
        Assert.Equal(2, _ui.Passes.Count);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("held")]
    [InlineData("receipt")]
    [InlineData("cancelled pipe")]
    [InlineData("invalid result")]
    [InlineData("invalid batch")]
    [InlineData("malformed conflict")]
    [InlineData("missing id")]
    [InlineData("empty failure")]
    [InlineData("wrong pass")]
    public async Task AClosedPipeOrRejectedDestinationCannotBecomeAWholeSelectionRetry(string failure)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw (failure switch
        {
            "transport" => IpcException.Transport("IPC pipe closed."),
            "held" => new IpcException(Protocol.ErrApplication, "Rejected: UNCERTAIN_DESTINATION: review first"),
            "cancelled pipe" => new OperationCanceledException("Pipe write interrupted."),
            "invalid result" => new JsonException("Incomplete transfer response"),
            "invalid batch" => Interrupted(id, new() { Failed = null! }),
            "wrong pass" => Interrupted("previous", new() { Committed = [Receipt("a")], Failed = [Failure("b")] }),
            "empty failure" => Interrupted(id, new()),
            "missing id" => new IpcException(Protocol.ErrApplication, Protocol.PrefixConflict + "file",
                JsonSerializer.SerializeToElement(new { failed = new[] { Failure("a", "conflict") } })),
            "malformed conflict" => new IpcException(Protocol.ErrApplication, Protocol.PrefixConflict + "file",
                JsonSerializer.SerializeToElement(new { operation_id = "op", failed = "malformed" })),
            _ => (Exception)new IOException("Incomplete receipt"),
        });

        var row = await RunAsync([Source("a")]);

        Assert.True(row.HasUnconfirmedResults);
        Assert.False(row.CanRetry);
        Assert.True(row.CanRemove);
        Assert.True(row.CanExportReport);
        Assert.Equal("Unconfirmed", row.StatusLabel);
        Assert.Empty(row.FailedRetryItems!);
        Assert.Empty(_ui.UndoUpdates);
        Assert.Single(_ui.Passes);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Single(_ui.Warnings);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ui.Completions);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("streams_unsupported")]
    public async Task AnOutOfFolderFailureCannotPromptOrSubmitAnExactRetry(string kind)
    {
        var failure = Failure("a", kind);
        failure.Destination = Target(Path.Combine("..", "elsewhere", "a"));
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new() { Failed = [failure] });

        var row = await RunAsync([Source("a")]);

        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.Empty(row.FailedRetryItems!);
        Assert.False(row.CanRetry);
        Assert.Empty(_prompts.Calls);
        Assert.Single(_ui.Passes);
        Assert.Empty(_ipc.ItemRetries);
    }

    [Fact]
    public async Task ARejectedPlanPreservesTheReasonWithoutInventingAnUnconfirmedWrite()
    {
        _ipc.CopyWithProgressHandler = (sources, _, id, _, _) => throw new IpcException(Protocol.ErrApplication,
            "Destination unavailable.", JsonSerializer.SerializeToElement(
                new TransferBatchOutcome { OperationId = id!, Status = "failed", Pending = sources }));

        var row = await RunAsync([Source("a"), Source("b")]);

        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.False(row.HasUnconfirmedResults);
        Assert.Equal([Source("a"), Source("b")], row.LeftPending);
        Assert.Empty(row.FailedRetryItems!);
        Assert.False(row.CanRetry);
        Assert.Contains("Destination unavailable. 2 not started.", Assert.Single(_ui.Warnings));
        Assert.Single(_ui.Passes);
        Assert.Empty(_ui.UndoUpdates);
    }

    [Fact]
    public async Task FailureSavingOptionsPrecedesDispatchAndLeavesTheOriginalSelectionRetryable()
    {
        var sent = false;
        _ipc.SetDbSettingHandler = (_, _, _) => throw IpcException.Transport("Settings unavailable.");
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) =>
        {
            sent = true;
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")], policy: new());

        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.False(sent);
        Assert.Empty(_ui.Passes);
        Assert.False(row.HasUnconfirmedResults);
        Assert.Null(row.FailedRetryItems);
        Assert.True(row.CanRetry);
        Assert.Empty(_ui.Warnings);
        Assert.Single(_ui.Errors);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    public async Task InvalidChunksBeatConcurrentCancellationAndCannotCreateAnotherPass(int first, int second)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            foreach (var offset in new[] { first, second })
                _ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk
                {
                    OperationId = id!, Field = "committed", Offset = offset, Results = [Receipt("a")],
                });
            _ui.Row.CancelToken();
            throw Interrupted(id, new()
            {
                Status = "cancelled",
                StreamCounts = new() { ["committed"] = 2, ["skipped"] = 0, ["failed"] = 0, ["pending"] = 0, ["kept_files"] = 0 },
            });
        };

        var row = await RunAsync([Source("a"), Source("b")]);

        Assert.True(row.HasUnconfirmedResults);
        Assert.False(row.CanRetry);
        Assert.Single(_ui.Passes);
        Assert.Single(_ui.Warnings);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Empty(_ui.UndoUpdates);
    }

    [Fact]
    public async Task LegacyUncertaintyWithoutAnIdentifiedMoveDisablesEveryRetry()
    {
        _ipc.MoveWithProgressHandler = (_, _, id, _, _) => throw new IpcException(Protocol.ErrApplication,
            "UNCERTAIN_DESTINATION: could not check the last move", JsonSerializer.SerializeToElement(
                new TransferBatchOutcome { OperationId = id!, Status = "failed", Failed = [Failure("a")] }));

        var row = await RunAsync([Source("a"), Source("b")], move: true);

        Assert.True(row.HasUnconfirmedResults);
        Assert.Empty(row.FailedRetryItems!);
        Assert.False(row.CanRetry);
        Assert.Equal(1, _ipc.MoveWithProgressCalls);
        Assert.Empty(_prompts.Calls);
    }

    [Fact]
    public async Task APartialFolderReceiptDoesNotHideAFailedMoveOfTheRoot()
    {
        var partial = Receipt("folder");
        partial.Changes = new() { Files = ["child.txt"], Revisions = ["issued"] };
        _ipc.MoveWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Committed = [partial], Failed = [Failure("folder")],
        });

        var row = await RunAsync([Source("folder")], move: true);

        var item = Assert.Single(row.FailedRetryItems!);
        Assert.Equal(Source("folder"), item.Source);
        Assert.Equal(Target("folder"), item.Destination);
        Assert.Equal("error", item.Action);
        Assert.Single(_ui.UndoUpdates);
        Assert.Equal(1, _ipc.MoveWithProgressCalls);
    }

    [Fact]
    public async Task DecliningPreflightStopsBeforeAnExistingNamesConflictOrAnyWrite()
    {
        File.WriteAllText(Target("a"), "original");
        _ipc.PreflightTransferHandler = (_, _, _, _) => Task.FromResult(Warning());
        _prompts.Preflight = (_, _) => false;

        var row = await RunAsync([Source("a")]);

        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.Equal(["preflight"], _prompts.Calls);
        Assert.Empty(_ui.Passes);
        Assert.False(_workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task AnUnresponsiveAdvisoryCheckCannotBlockTheTransfer()
    {
        var stalled = new TaskCompletionSource<TransferPreflight>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken check = default;
        _ipc.PreflightTransferHandler = (_, _, _, token) => { check = token; return stalled.Task; };
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) => Task.FromResult(new[] { Receipt("a") });

        try
        {
            var row = await RunAsync([Source("a")]);
            Assert.True(check.IsCancellationRequested);
            Assert.Equal(TransferOperationStatus.Completed, row.Status);
            Assert.Single(_ui.Passes);
            Assert.Empty(_prompts.Calls);
        }
        finally { stalled.TrySetResult(Warning()); }
    }

    [Theory]
    [InlineData(false, TransferOperationStatus.Completed)]
    [InlineData(true, TransferOperationStatus.Cancelled)]
    public async Task AServiceErrorIsAdvisoryButUserCancellationStopsTheCopy(bool cancel, TransferOperationStatus expected)
    {
        _ipc.PreflightTransferHandler = (_, _, _, _) =>
        {
            if (cancel) throw new OperationCanceledException();
            throw new IOException("Service unavailable");
        };
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) => Task.FromResult(new[] { Receipt("a") });

        var row = await RunAsync([Source("a")]);

        Assert.Equal(expected, row.Status);
        Assert.Equal(!cancel, _workspace.Undo.CanUndo);
        Assert.Equal(cancel, _ui.Passes.Count == 0);
    }

    [Theory]
    [InlineData("read", false, "plain")]
    [InlineData("skip", false, "saved")]
    [InlineData("cancel", false, "")]
    [InlineData("skip", true, "move")]
    public async Task OnlyAnExplicitFreshCopyChoiceCanSkipFinishedFolders(string choice, bool move, string expected)
    {
        var check = Warning();
        check.SavedScans = [new() { Answer = "error", Selected = 1, Folders = 2 }];
        _ipc.PreflightTransferHandler = (_, _, _, _) => Task.FromResult(check);
        _prompts.Preflight = (_, _) => true;
        _prompts.SavedScan = (_, _) => choice switch
        {
            "read" => SavedScanChoice.ReadEverything,
            "skip" => SavedScanChoice.SkipFinished,
            _ => SavedScanChoice.Cancel,
        };
        string route = "";
        Task<TransferResult[]> Copy(string mode)
        {
            route = mode;
            return Task.FromResult(new[] { Receipt("a") });
        }
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) => Copy("plain");
        _ipc.CopyWithSavedScanHandler = (_, _, _, _, _) => Copy("saved");
        _ipc.MoveWithProgressHandler = (_, _, _, _, _) => Copy("move");

        var row = await RunAsync([Source("a")], move);

        Assert.Equal(expected, route);
        Assert.Equal(choice == "cancel" ? TransferOperationStatus.Cancelled : TransferOperationStatus.Completed, row.Status);
        Assert.Equal(move ? new[] { "preflight" } : ["preflight", "saved scan"], _prompts.Calls);
    }

    [Theory]
    [InlineData(TransferConflictActions.Replace)]
    [InlineData(TransferConflictActions.ReplaceOlder)]
    [InlineData(TransferConflictActions.ReplaceDifferent)]
    public async Task ComparisonCopiesBypassPreflightAndNeverCreateAnUnsafeUndo(string action)
    {
        var checkedSources = false;
        _ipc.PreflightTransferHandler = (_, _, _, _) => { checkedSources = true; return Task.FromResult(Warning()); };
        string? actual = null;
        _ipc.CopyWithSavedScanHandler = (_, _, _, chosen, _) =>
        {
            actual = chosen;
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")], decision: action);

        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.False(checkedSources);
        Assert.Equal(action, actual);
        Assert.Empty(_prompts.Calls);
        Assert.False(_workspace.Undo.CanUndo);
        Assert.Null(Assert.Single(_ui.UndoUpdates));
        Assert.False(Assert.Single(_ui.Completions).Undoable);
    }

    [Fact]
    public async Task ResumeUsesExactItemsAndSavedScanButNeverReplaysMetadataConsent()
    {
        var checkedSources = false;
        _ipc.PreflightTransferHandler = (_, _, _, _) => { checkedSources = true; return Task.FromResult(Warning()); };
        TransferItemRequest[]? sent = null;
        _ipc.CopyItemsWithSavedScanHandler = (items, _, _, _) =>
        {
            sent = items;
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")], items:
            [new() { Source = Source("a"), Destination = Target("a"), AllowStreamLoss = true }]);

        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.False(checkedSources);
        Assert.False(Assert.Single(sent!).AllowStreamLoss);
        Assert.Empty(_prompts.Calls);
    }

    [Fact]
    public async Task RetryStartsOnlyFailedFilesWithTheirCheckpointAndPreservesOriginalEvidence()
    {
        var checkpoint = new TransferKept { Source = Source("b"), Destination = Target("b (2)"), Bytes = 7 };
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Committed = [Receipt("a")], Failed = [Failure("b"), Failure("B")], KeptFiles = [checkpoint],
            Pending = [Source("b"), Source("c")],
        });
        RetryFile[]? estimate = null;
        _ipc.PreflightRetryHandler = (items, _, _, _) =>
        {
            estimate = items;
            return Task.FromResult(new TransferPreflight { Complete = true });
        };
        _ipc.CopyItemsWithProgressHandler = (_, _, _, _) =>
        {
            var result = Receipt("b");
            result.Destination = checkpoint.Destination;
            return Task.FromResult(new[] { result });
        };

        var report = await RunAsync([Source("a"), Source("b"), Source("c")]);
        Assert.Equal(TransferOperationStatus.Failed, report.Status);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Equal([Source("b"), Source("c")], report.LeftPending);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        Assert.Contains("1 not started", Assert.Single(_ui.Warnings));
        Assert.Equal(7UL, Assert.Single(report.KeptFiles).Bytes);
        Assert.Empty(_ui.Completions);

        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        var item = Assert.Single(Assert.Single(_ipc.ItemRetries));
        Assert.Equal(Source("b"), item.Source);
        Assert.Equal(checkpoint.Destination, item.Destination);
        Assert.Equal("error", item.Action);
        Assert.False(item.AllowStreamLoss);
        Assert.Equal(7UL, Assert.Single(estimate!).Saved);
        Assert.Equal(["Copy 1 item", "Copy 1 item"], _workspace.Undo.History);
        Assert.Equal((1, 0, true, 0), Assert.Single(_ui.Completions));
        Assert.Empty(row.KeptFiles);
        Assert.Empty(row.LeftPending);
        Assert.Empty(row.LeftFailed);
        Assert.True(report.CanExportReport);
        var first = Assert.Single(report.Evidence!.Review(false).Counts);
        Assert.Equal(1, first.Committed);
        Assert.Equal(2, first.Pending);
        Assert.Equal(1, first.Kept);
        Assert.Equal(2, first.Failed);
        Assert.Equal(1, Assert.Single(row.Evidence!.Review(false).Counts).Committed);
        Assert.Equal(2, _ui.Passes.Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissingAFailurePreservesConfirmedUndoAndNeverReplaysUnstartedFiles(bool pending)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Committed = [Receipt("a")], Failed = [Failure("b")], Pending = pending ? [Source("b"), Source("c")] : [],
        });
        var row = await RunAsync(pending ? [Source("a"), Source("b"), Source("c")] : [Source("a"), Source("b")]);
        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        Assert.Empty(_ipc.ItemRetries);
        Assert.Empty(_prompts.Calls);
        Assert.Equal(Source("b"), Assert.Single(row.LeftFailed).Source);
        Assert.True(row.CanExportReport);
        Assert.True(row.CanRemove);
        Assert.Contains("1 failed", Assert.Single(_ui.Warnings));
        Assert.Empty(_ui.Completions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationRetainsPartialReceiptsEvenWhenAFailureRacesTheCancelRequest(bool racingFailure)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            if (racingFailure) _ui.Row.CancelToken();
            throw Interrupted(id, new()
            {
                Status = racingFailure ? "failed" : "cancelled", Committed = [Receipt("a")],
                Pending = [Source("b")], Failed = racingFailure ? [Failure("b")] : [],
            });
        };

        var row = await RunAsync([Source("a"), Source("b")]);

        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        Assert.Equal(1, Assert.Single(row.Evidence!.Review(false).Counts).Committed);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ui.Completions);
        Assert.Empty(_ui.Errors);
    }

    [Fact]
    public async Task DecliningRetrySpaceWarningLeavesPreviousCommitsUndoable()
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Committed = [Receipt("a")], Failed = [Failure("b")],
        });
        _ipc.PreflightRetryHandler = (_, _, _, _) => Task.FromResult(Warning());
        _prompts.Preflight = (_, _) => false;

        var row = await RetryAsync(await RunAsync([Source("a"), Source("b")]));

        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.Equal(["preflight"], _prompts.Calls);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
    }

    [Fact]
    public async Task AStickyReplacementCannotOverwriteTheFirstSourceAtTheSameDestination()
    {
        var first = Failure("a", "conflict");
        var second = Failure("b", "conflict");
        second.Destination = first.Destination;
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new() { Failed = [first, second] });
        _prompts.Conflict = (request, _) => Task.FromResult<TransferConflictAnswer?>(request.AllowReplace
            ? new(TransferConflictActions.Replace, ApplyToAll: true)
            : new(TransferConflictActions.KeepBoth));
        _ipc.CopyItemsWithProgressHandler = (_, _, _, _) => Task.FromResult(Array.Empty<TransferResult>());

        var row = await RunAsync([first.Source, second.Source]);

        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.Equal([true, false], _prompts.Conflicts.Select(request => request.AllowReplace));
        Assert.Equal([first.Source, second.Source], _prompts.Conflicts.Select(request => request.IncomingConflictPath));
        Assert.Equal([TransferConflictActions.Replace, TransferConflictActions.KeepBoth],
            Assert.Single(_ipc.ItemRetries).Select(item => item.Action));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MetadataApprovalAppliesOnlyToTheSelectedFileAndRequiresConfirmation(bool confirmed)
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Failed = [Failure("a", "streams_unsupported"), Failure("b", "streams_unsupported"), Failure("c")],
        });
        _prompts.Metadata = (review, _) =>
        {
            review.Set(1, true);
            return confirmed;
        };
        _ipc.CopyItemsWithProgressHandler = (items, _, id, _) =>
        {
            if (items.Length == 3)
            {
                Assert.All(items, item => Assert.False(item.AllowStreamLoss));
                throw Interrupted(id, new()
                {
                    Committed = [Receipt("c")],
                    Failed = [Failure("a", "streams_unsupported"), Failure("b", "streams_unsupported")],
                });
            }
            return Task.FromResult(items.Select(item => Receipt(Path.GetFileName(item.Source), item.AllowStreamLoss)).ToArray());
        };

        var report = await RunAsync([Source("a"), Source("b"), Source("c")]);
        Assert.Empty(_prompts.Calls);
        Assert.Equal(3, report.FailedRetryItems!.Length);
        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.Equal(["metadata"], _prompts.Calls);
        Assert.Equal(confirmed ? 2 : 1, _ipc.ItemRetries.Count);
        if (confirmed)
        {
            var item = Assert.Single(_ipc.ItemRetries[1]);
            Assert.Equal(Source("b"), item.Source);
            Assert.True(item.AllowStreamLoss);
            Assert.Contains(Target("b"), row.StreamWarning);
            Assert.DoesNotContain(Target("a"), row.StreamWarning);
        }
        Assert.Equal(confirmed ? 2 : 1, _ui.Warnings.Count);
        Assert.Equal(confirmed ? 1 : 0, row.Evidence!.Review(false).Counts.Sum(pass => pass.Metadata));
    }

    [Fact]
    public async Task AFolderThatDisappearsBeforeManualRetryNeverReceivesASecondPass()
    {
        var chosen = await TransferTarget.InspectAsync(_destination, default);
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new() { Failed = [Failure("a")] });
        var report = await RunAsync([Source("a")], chosen: chosen);
        Directory.Move(_destination, _destination + "-previous");
        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.Empty(_prompts.Calls);
        Assert.Single(_ui.Passes);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Single(_ui.Errors);
        Assert.True(report.CanExportReport);
    }

    [Fact]
    public async Task ReconnectingBeforeCompletionDoesNotPublishUndoOrCompletionToTheNewWorkspace()
    {
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) =>
        {
            _ui.Current = false;
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")]);

        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.True(row.CanExportReport);
        Assert.False(_workspace.Undo.CanUndo);
        Assert.Empty(_ui.UndoUpdates);
        Assert.Empty(_ui.Completions);
    }

    [Fact]
    public Task EndedPassCannotBePausedBeforeExplicitRetryOrRevivedByOldProgress() => FakeUiThread.Run(async () =>
    {
        _ipc.CopyWithProgressHandler = async (_, _, id, _, _) =>
        {
            _ipc.Emit(Protocol.OperationProgressEvent, new ProgressUpdate
            {
                OperationId = id!, Status = "running", OperationType = "copy", Current = 1, Total = 10,
            });
            await Task.Yield();
            Assert.True(_ui.Row.CanPause);
            throw Interrupted(id, new() { Failed = [Failure("a")] });
        };
        _ipc.CopyItemsWithProgressHandler = async (_, _, _, _) =>
        {
            _ipc.Emit(Protocol.OperationProgressEvent, new ProgressUpdate
            {
                OperationId = _ui.Passes[0], Status = "paused", OperationType = "copy", Transferred = 999,
            });
            _ipc.Emit(Protocol.TransferTuningEvent, new TuningUpdate
            {
                OperationId = _ui.Passes[0], Explanation = "old settings",
            });
            _ipc.Emit(Protocol.TransferResultsEvent, new TransferResultChunk
            {
                OperationId = _ui.Passes[0], Results = [Receipt("old")],
            });
            await Task.Yield();
            Assert.False(_ui.Row.CanPause);
            Assert.False(_ui.Row.IsPaused);
            Assert.DoesNotContain("old settings", _ui.Row.TuningText);
            return [Receipt("a")];
        };

        var report = await RunAsync([Source("a")]);
        Assert.False(report.CanPause);
        Assert.Equal(0, _ipc.SubscriptionCount(Protocol.OperationProgressEvent));
        Assert.Equal(0, _ipc.SubscriptionCount(Protocol.TransferTuningEvent));
        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.Empty(_prompts.Calls);
        Assert.Equal(0UL, row.BytesWritten);
        Assert.Equal(1, Assert.Single(row.Evidence!.Review(false).Counts).Committed);
        Assert.Single(_ui.UndoUpdates);
    });

    [Fact]
    public async Task APerFileChoiceSurvivesALaterSkipAllAndDeterminesWhichScanCanBeUsed()
    {
        File.WriteAllText(Target("a"), "one");
        File.WriteAllText(Target("b"), "two");
        var check = Warning();
        check.SavedScans = [new() { Answer = "error", Selected = 2, Folders = 1 }];
        _ipc.PreflightTransferHandler = (_, _, _, _) => Task.FromResult(check);
        _prompts.Preflight = (_, _) => true;
        _prompts.Conflict = (request, _) => Task.FromResult<TransferConflictAnswer?>(
            request.Position?.Index == 1 ? new(TransferConflictActions.KeepBoth) : new(TransferConflictActions.Skip, true));
        _prompts.SavedScan = (_, _) => SavedScanChoice.ReadEverything;
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new()
        {
            Failed = [Failure("a", "conflict"), Failure("b", "conflict")],
        });
        _ipc.CopyItemsWithProgressHandler = (_, _, _, _) => Task.FromResult(new[] { Receipt("a") });

        var row = await RunAsync([Source("a"), Source("b")]);

        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.Equal(["preflight", "conflict", "conflict", "saved scan"], _prompts.Calls);
        var item = Assert.Single(Assert.Single(_ipc.ItemRetries));
        Assert.Equal(Source("a"), item.Source);
        Assert.Equal(TransferConflictActions.KeepBoth, item.Action);
        Assert.Equal((1, 1, true, 0), Assert.Single(_ui.Completions));
    }

    [Fact]
    public async Task ARepeatedLegacyConflictCannotResubmitAnUnchangedAction()
    {
        List<string> actions = [];
        _ipc.CopyWithProgressHandler = (_, _, _, action, _) =>
        {
            actions.Add(action);
            if (actions.Count > 2) throw new InvalidOperationException("Repeated write");
            throw new IpcException(Protocol.ErrApplication, Protocol.PrefixConflict + " destination already exists: " + Target("a"));
        };
        _prompts.Conflict = (_, _) =>
            Task.FromResult<TransferConflictAnswer?>(new(TransferConflictActions.KeepBoth, ApplyToAll: true));

        var row = await RunAsync([Source("a")]);

        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.Equal(["error", TransferConflictActions.KeepBoth], actions);
        Assert.Equal(Target("a"), Assert.Single(_prompts.Conflicts).ExistingConflictPath);
        Assert.Contains("same conflict again", Assert.Single(_ui.Errors));
    }

    [Fact]
    public async Task AnUnidentifiedConflictOnExactItemsCannotRestartTheSameRetry()
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new() { Failed = [Failure("a")] });
        _ipc.CopyItemsWithProgressHandler = (_, _, _, _) =>
            throw new IpcException(Protocol.ErrApplication, Protocol.PrefixConflict + " destination exists");

        var report = await RunAsync([Source("a")]);
        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Failed, row.Status);
        Assert.Empty(_prompts.Calls);
        Assert.Single(_ipc.ItemRetries);
        Assert.Contains("without identifying", Assert.Single(_ui.Errors));
        Assert.True(report.CanExportReport);
    }

    [Fact]
    public async Task DisconnectingDuringPreflightSuppressesTheWarningAndFirstWrite()
    {
        _ipc.PreflightTransferHandler = (_, _, _, _) =>
        {
            _ui.Current = false;
            return Task.FromResult(Warning());
        };
        var wrote = false;
        _ipc.CopyWithProgressHandler = (_, _, _, _, _) =>
        {
            wrote = true;
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")]);

        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.False(wrote);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ui.Errors);
    }

    [Fact]
    public async Task DisconnectingBeforeManualRetryPreventsAnotherPass()
    {
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) => throw Interrupted(id, new() { Failed = [Failure("a")] });
        var report = await RunAsync([Source("a")]);
        _ui.Current = false;
        var row = await RetryAsync(report);
        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.Empty(_prompts.Calls);
        Assert.Empty(_ipc.ItemRetries);
        Assert.Single(_ui.Passes);
        Assert.Empty(_ui.Errors);
        Assert.True(report.CanExportReport);
    }

    [Theory]
    [InlineData(false, TransferOperationStatus.Completed)]
    [InlineData(true, TransferOperationStatus.Cancelled)]
    public async Task AnIndependentRefreshFailureCannotInvalidateACommit(bool cancelled, TransferOperationStatus expected)
    {
        _workspace.Primary.Path = _destination;
        _backend.ListDirectoryHandler = (_, _) => throw new OperationCanceledException("Provider stopped listing");
        _ipc.CopyWithProgressHandler = (_, _, id, _, _) =>
        {
            if (cancelled) throw Interrupted(id, new() { Status = "cancelled", Committed = [Receipt("a")] });
            return Task.FromResult(new[] { Receipt("a") });
        };

        var row = await RunAsync([Source("a")]);

        Assert.Equal(expected, row.Status);
        Assert.Equal("Copy 1 item", Assert.Single(_workspace.Undo.History));
        Assert.Equal(1, Assert.Single(row.Evidence!.Review(false).Counts).Committed);
        Assert.Contains("Provider stopped listing", Assert.Single(_ui.Warnings));
        Assert.Empty(_ui.Errors);
    }
}
