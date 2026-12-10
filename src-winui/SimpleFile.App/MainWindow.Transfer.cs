using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private enum TransferRunStatus
    {
        NoOp,
        Completed,
        Cancelled,
        Failed,
        Skipped,
    }

    private string[] _dragPaths = [];
    private bool _sidebarDragging;
    private bool _previewDragging;
    private bool _sidebarMoved;
    private bool _previewMoved;
    private bool _columnDragging;
    private string? _columnDragId;
    private PaneId _columnDragPane = PaneId.Primary;
    private double _columnDragStartX;
    private double _columnDragStartWidth;

    // True when the last finished transfer replaced files, so no undo entry was recorded.
    private bool _lastTransferReplaced;

    private void OnFileDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        // A drag from the empty part of a row is a drag-select, not a drag of the row.
        if (MarqueeTakesListDrag() || !PopulateFileDragData(e.Items.OfType<FileRow>(), e.Data))
        {
            e.Cancel = true;
        }
    }

    private void OnDetailsRowsDragStarting(object? sender, DetailsFileRowsDragStartingEventArgs e)
    {
        e.Cancel = MarqueeTakesListDrag() || !PopulateFileDragData(e.Rows, e.Data);
    }

    private void OnDetailsRowsDragCompleted(object? sender, EventArgs e)
    {
        ClearPaneDragHighlights();
        _dragPaths = [];
    }

    private bool PopulateFileDragData(IEnumerable<FileRow> rows, DataPackage data)
    {
        _dragPaths = rows.Select(row => row.Path).ToArray();
        if (_dragPaths.Length == 0)
        {
            return false;
        }

        data.SetText(InternalDragText.Write(_dragPaths));
        data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;

        // Defer StorageItem resolution so we don't block the UI thread on slow/network paths.
        // The provider callback runs asynchronously when an external drop target requests the data.
        var paths = _dragPaths;
        data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var storageItems = new List<IStorageItem>();
                foreach (var path in paths)
                {
                    try
                    {
                        if (Directory.Exists(path))
                        {
                            storageItems.Add(await StorageFolder.GetFolderFromPathAsync(path));
                        }
                        else if (File.Exists(path))
                        {
                            storageItems.Add(await StorageFile.GetFileFromPathAsync(path));
                        }
                    }
                    catch
                    {
                        // Skip items that cannot be resolved to StorageItems (e.g. permission issues).
                    }
                }

                request.SetData(storageItems);
            }
            finally
            {
                deferral.Complete();
            }
        });
        return true;
    }

    private void OnFileDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs e)
    {
        ClearPaneDragHighlights();
        _dragPaths = [];
    }

    private void SetPaneDragHighlight(PaneId pane, bool active)
    {
        var primaryHighlighted = active && pane == PaneId.Primary;
        var secondaryHighlighted = active && pane == PaneId.Secondary;
        PrimaryPaneRoot.BorderBrush = Brush(primaryHighlighted ? "SfAccentBrush" : "SfBorderBrush");
        PrimaryPaneRoot.BorderThickness = new Thickness(primaryHighlighted ? 1.5 : 0);
        SecondaryPaneRoot.BorderBrush = Brush(secondaryHighlighted ? "SfAccentBrush" : "SfBorderBrush");
        SecondaryPaneRoot.BorderThickness = new Thickness(secondaryHighlighted ? 1.5 : 0);
    }

    // The folder row a drag is over, shown as the drop's destination.
    private FileRowView? _dropTargetRowView;

    /// <summary>
    /// Shows <paramref name="folder"/>'s row as where a drop would go, and no other row. Null shows none.
    /// </summary>
    private void ShowDropTargetRow(PaneId pane, FileRow? folder)
    {
        var view = folder is null ? null : RealizedRowView(pane, folder);
        if (!ReferenceEquals(view, _dropTargetRowView))
        {
            _dropTargetRowView?.SetDropTarget(false);
            _dropTargetRowView = view;
        }

        // Set again on every move: a view recycled since the last one has cleared itself.
        view?.SetDropTarget(true);
    }

    private FileRowView? RealizedRowView(PaneId pane, FileRow row)
    {
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            return details.RealizedRowView(row);
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        return list.ContainerFromItem(row) is ListViewItem item ? FindDescendant<FileRowView>(item) : null;
    }

    private void ClearPaneDragHighlights()
    {
        ShowDropTargetRow(PaneId.Primary, null);
        ShowDropTargetChrome(null);
        PrimaryPaneRoot.BorderBrush = Brush("SfBorderBrush");
        PrimaryPaneRoot.BorderThickness = new Thickness(0);
        SecondaryPaneRoot.BorderBrush = Brush("SfBorderBrush");
        SecondaryPaneRoot.BorderThickness = new Thickness(0);
    }

    private void OnPrimaryFileDragOver(object sender, DragEventArgs e) => HandleFileDragOver(e, PaneId.Primary);

    private void OnSecondaryFileDragOver(object sender, DragEventArgs e) => HandleFileDragOver(e, PaneId.Secondary);

    private void OnFileDragLeave(object sender, DragEventArgs e)
    {
        ClearPaneDragHighlights();
        e.AcceptedOperation = DataPackageOperation.None;
    }

    private async void OnPrimaryFileDrop(object sender, DragEventArgs e) =>
        await RunUiActionAsync("Drop files", () => HandleFileDropAsync(e, PaneId.Primary));

    private async void OnSecondaryFileDrop(object sender, DragEventArgs e) =>
        await RunUiActionAsync("Drop files", () => HandleFileDropAsync(e, PaneId.Secondary));

    private void HandleFileDragOver(DragEventArgs e, PaneId pane)
    {
        if (_workspace is null)
        {
            return;
        }

        _workspace.ActivatePane(pane);
        var hovered = HoveredFileRow(e, pane);
        var target = DropDestination.Resolve(_workspace.Pane(pane).Path, hovered?.Path, hovered?.IsDir == true);
        var sources = _dragPaths.Length > 0 ? _dragPaths : [];
        var copy = !DropDestination.IsMove(
            internalDrag: sources.Length > 0,
            controlHeld: (e.Modifiers & Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control) != 0);
        var valid = sources.Length == 0 || DropDestination.IsValidDrop(sources, target.Destination, move: !copy);
        // The highlight is where the files would land: the folder row under the pointer, or else the pane.
        SetPaneDragHighlight(pane, valid && !target.OntoFolder);
        ShowDropTargetRow(pane, valid && target.OntoFolder ? hovered : null);
        e.AcceptedOperation = valid
            ? (copy ? DataPackageOperation.Copy : DataPackageOperation.Move)
            : DataPackageOperation.None;
        e.DragUIOverride.Caption = $"{(copy ? "Copy" : "Move")} to {target.Destination}";
        e.Handled = true;
    }

    private async Task HandleFileDropAsync(DragEventArgs e, PaneId pane)
    {
        ClearPaneDragHighlights();
        if (_workspace?.FileOps is null)
        {
            return;
        }

        _workspace.ActivatePane(pane);
        var hovered = HoveredFileRow(e, pane);
        var target = DropDestination.Resolve(_workspace.Pane(pane).Path, hovered?.Path, hovered?.IsDir == true);
        var sources = await ReadDroppedPathsAsync(e);
        if (sources.Count == 0)
        {
            return;
        }

        var move = DropDestination.IsMove(
            internalDrag: _dragPaths.Length > 0,
            controlHeld: (e.Modifiers & Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control) != 0);
        if (!DropDestination.IsValidDrop(sources, target.Destination, move))
        {
            SetStatusText("Cannot drop into that location");
            return;
        }

        var transfer = TransferWithConflictAsync(sources.ToArray(), target.Destination, move);
        _dragPaths = [];
        await transfer;
    }

    private FileRow? HoveredFileRow(DragEventArgs e, PaneId pane)
    {
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        if (details.Visibility == Visibility.Visible)
        {
            return details.RowFromPoint(e.GetPosition(details));
        }

        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        var rows = pane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles;
        var point = e.GetPosition(list);
        foreach (var (index, container) in DetailsFileListView.RealizedContainers(list))
        {
            var bounds = container.TransformToVisual(list)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (bounds.Contains(point))
            {
                return index < rows.Count ? rows[index] : container.Content as FileRow;
            }
        }

        return null;
    }

    /// <summary>A small picture of a file for the conflict dialog's card, from the file service; null without one.</summary>
    private async Task<ImageSource?> LoadConflictThumbnailAsync(string path, CancellationToken token)
    {
        if (_workspace?.FileOps is not { } fileOps)
        {
            return null;
        }

        var bytes = await fileOps.GenerateThumbnailAsync(path, 128, token);
        return bytes is { Length: > 0 } ? await PreviewImageSourceFactory.FromBytesAsync(bytes, path) : null;
    }

    private async Task<List<string>> ReadDroppedPathsAsync(DragEventArgs e)
    {
        if (_dragPaths.Length > 0)
        {
            return [.. _dragPaths];
        }

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            if (e.DataView.Contains(StandardDataFormats.Text))
            {
                return [.. InternalDragText.Read(await e.DataView.GetTextAsync())];
            }

            return [];
        }

        var items = await e.DataView.GetStorageItemsAsync();
        return items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
    }

    // The offer to continue interrupted transfers. It outlives the messages that take the bar from it: the file
    // service offers a transfer once in its life.
    private readonly ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>> _continueOffer = new();
    private bool _continueHooked;

    /// <summary>
    /// Shows the message about interrupted transfers with a Continue button, when one of them can be continued.
    /// The button starts each through the queue, like a transfer the user starts, as a pass of the items that
    /// are left. Another message that takes the bar takes the button with it; the offer waits behind it and is
    /// shown again when the bar is closed, until it is used or closed itself.
    /// </summary>
    private void OfferToContinue(
        string title,
        string message,
        InfoBarSeverity severity,
        IReadOnlyList<InterruptedTransferContinuation> continuations)
    {
        if (continuations.Count == 0)
        {
            return;
        }

        if (!_continueHooked)
        {
            _continueHooked = true;
            MessageBar.RegisterPropertyChangedCallback(InfoBar.MessageProperty, (_, _) =>
            {
                if (_continueOffer.MessageChanged(MessageBar.Message))
                {
                    MessageBar.ActionButton = null;
                    MessageBar.Content = null;
                }
            });
            MessageBar.Closed += (_, _) =>
            {
                if (_continueOffer.Closed() is null)
                {
                    return;
                }

                // Once the bar has finished closing. Another message may have taken it by then: the offer
                // then waits again.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_continueOffer.Current is { } again)
                    {
                        ShowContinueOffer(again);
                    }
                });
            };
        }

        ShowContinueOffer(_continueOffer.Offer(title, message, (int)severity, continuations));
    }

    private void ShowContinueOffer(ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>>.Shown offer)
    {
        ShowMessage(offer.Title, offer.Message, (InfoBarSeverity)offer.Severity);
        var button = new Button { Content = "Continue" };
        AutomationProperties.SetName(
            button,
            offer.What.Count == 1 ? "Continue the interrupted transfer" : "Continue the interrupted transfers");
        button.Click += (_, _) =>
        {
            if (_continueOffer.Use() is not { } continuations)
            {
                return;
            }

            MessageBar.ActionButton = null;
            MessageBar.Content = null;
            MessageBar.IsOpen = false;
            foreach (var transfer in continuations)
            {
                _ = TransferWithConflictAsync(transfer.Sources, transfer.Destination, transfer.Move, transfer.Items, transfer.Kept);
            }
        };
        MessageBar.ActionButton = button;

        // Large files that were kept to be continued take room on the destination until they are continued or
        // seven days have passed. Who does not want them deletes them here. That deletes the kept files and
        // nothing else: a transfer of the same message that was only cut short stays on offer.
        string[] keptDestinations = [.. offer.What.SelectMany(transfer => transfer.Kept).Select(kept => kept.Destination)];
        if (keptDestinations.Length == 0)
        {
            MessageBar.Content = null;
            return;
        }

        var delete = new Button { Content = "Delete kept files" };
        AutomationProperties.SetName(
            delete,
            keptDestinations.Length == 1
                ? "Delete the file that was kept to be continued"
                : "Delete the files that were kept to be continued");
        delete.Click += (_, _) =>
        {
            if (_continueOffer.Use() is not { } continuations)
            {
                return;
            }

            MessageBar.ActionButton = null;
            MessageBar.Content = null;
            _ = DiscardKeptFilesAsync(keptDestinations);
            // What was cut short is continued over what was selected; a file that had been kept is then
            // copied from its first byte. The message that stays says so without the kept files.
            var left = InterruptedTransfersText.WithoutKeptFiles(continuations);
            if (left.Count == 0 || InterruptedTransfersText.ContinueMessage(left) is not { } remaining)
            {
                MessageBar.IsOpen = false;
                return;
            }

            ShowContinueOffer(_continueOffer.Offer(offer.Title, remaining, (int)InfoBarSeverity.Informational, left));
        };
        MessageBar.Content = delete;
    }

    /// <param name="startItems">
    /// For a transfer that is continued after it was cut short: the items that are left, each with its exact
    /// destination. The transfer then begins as a pass of these items, which recognizes what was already
    /// transferred, instead of a first pass over <paramref name="sources"/>.
    /// </param>
    /// <param name="kept">
    /// The large files an earlier task kept for this one to continue (a row's Retry, or Continue at start). The
    /// row has them from its first moment: cancelling it, also while it waits in the queue, deletes them.
    /// </param>
    /// <param name="decidedAction">
    /// The answer for files that are already there, when it was given before the transfer was started (a button
    /// of the comparison's result). The transfer then asks nothing at its start.
    /// </param>
    private async Task<TransferRunStatus> TransferWithConflictAsync(
        string[] sources,
        string destination,
        bool move,
        TransferItemRequest[]? startItems = null,
        IReadOnlyList<TransferKept>? kept = null,
        string? decidedAction = null)
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null || sources.Length == 0)
        {
            return TransferRunStatus.NoOp;
        }

        if (_transfer is null)
        {
            return TransferRunStatus.NoOp;
        }

        var operation = _transfer.Enqueue(
            sources,
            destination,
            move,
            (queuedOperation, token) => RunTransferOperationAsync(
                queuedOperation,
                workspace,
                fileOps,
                sources,
                destination,
                move,
                token,
                startItems,
                decidedAction));
        if (kept is { Count: > 0 })
        {
            operation.NoteKept(kept);
        }

        ShowTransferProgressWindow(activate: false);

        var status = await operation.CompletionTask;
        if (status == TransferOperationStatus.Cancelled && !operation.EndedByReset)
        {
            // Cancel deletes what the task kept: here, for a task that ran and for one cancelled in the queue.
            // A task that ended with the queue (SumaFile closing, the file service gone) was not cancelled by
            // anyone: what it kept stays, and is offered at the next start.
            await DiscardKeptFilesOfAsync(operation);
        }

        var finalStatus = TransferStatusToRunStatus(status);
        if (finalStatus != TransferRunStatus.NoOp && ReferenceEquals(_workspace, workspace))
        {
            if (finalStatus == TransferRunStatus.Skipped)
            {
                SetStatusText(TransferProgressFormatter.SkippedReceipt(move, sources.Length, destination));
            }

            workspace.RememberOperation(
                move ? "move" : "copy",
                $"{(move ? "Move" : "Copy")} {sources.Length} item(s) to {destination}",
                sources,
                destination,
                move,
                finalStatus.ToString().ToLowerInvariant());
        }

        return finalStatus;
    }

    /// <summary>Deletes the large files a task the user cancelled had kept, and takes them off its row.</summary>
    private async Task DiscardKeptFilesOfAsync(TransferOperationViewModel operation)
    {
        string[] destinations = [.. operation.KeptFiles.Select(file => file.Destination)];
        if (destinations.Length == 0)
        {
            return;
        }

        await DiscardKeptFilesAsync(destinations);
        operation.ForgetKept(destinations);
    }

    private async Task<TransferOperationStatus> RunTransferOperationAsync(
        TransferOperationViewModel operation,
        ExplorerWorkspace workspace,
        FileOperationService fileOps,
        string[] sources,
        string destination,
        bool move,
        CancellationToken cancellationToken,
        TransferItemRequest[]? startItems = null,
        string? decidedAction = null)
    {
        var conflictSession = new TransferConflictSession();
        // Per-name choices made up front when several top-level names conflict; the engine
        // reports those items as conflicts and they are resolved here without a second prompt.
        var preDecided = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Action? registerPartialUndo = null;

        try
        {
            // What cannot work is said before the first question and the first byte. A transfer that is
            // continued is not checked: much of what it counts is at the destination already, and the check
            // would say that it does not fit. Nor is one started from a comparison, for the same reason: the
            // comparison has just shown how much of the selection is there.
            TransferPreflight? preflight = null;
            if (startItems is null && decidedAction is null && !await ConfirmPreflightAsync(fileOps, sources, destination, move, cancellationToken, found => preflight = found))
            {
                return TransferOperationStatus.Cancelled;
            }

            // An earlier pass may have saved which of these folders it finished. The same job going on goes by
            // that without a question: a transfer that is continued, and a copy started from a comparison's
            // result. A move saves and uses nothing of the kind.
            var useSavedScan = !move && (startItems is not null || decidedAction is not null);

            // A continued transfer asks nothing at the top either: its folders are there, half filled. Its pass
            // of exact items recognizes what was transferred and reports what differs as a conflict. A transfer
            // whose answer was given with its start (a comparison's button) does not ask for it again.
            var action = startItems is not null
                ? "error"
                : decidedAction ?? await ChooseConflictActionAsync(
                sources,
                destination,
                move,
                conflictSession,
                preDecided,
                cancellationToken);
            if (action is null)
            {
                return TransferOperationStatus.Cancelled;
            }

            // A copy the user starts is asked each time whether to go by what was saved, since not looking
            // misses what changed since, and reading everything is the default. The question comes once the
            // answer for files that are there is known: what was saved under one answer does not hold under
            // every other, and the check says what a copy under this one would really skip.
            if (!move && !useSavedScan && SavedScanText.For(preflight, action) is { } saved)
            {
                if (await AskAboutSavedScanAsync(saved, sources.Length, cancellationToken) is not { } skipFinished)
                {
                    return TransferOperationStatus.Cancelled;
                }

                useSavedScan = skipFinished;
            }

            var progressAccumulator = new TransferProgressAccumulator();
            if (!string.Equals(action, "skip", StringComparison.OrdinalIgnoreCase) && preDecided.Count > 0)
            {
                await Task.Run(
                    () => progressAccumulator.SeedPreDecidedConflicts(
                        sources,
                        destination,
                        preDecided,
                        NativePath.ExistsNoFollow,
                        NativePath.IsDirectoryNoFollow,
                        TransferProgressAccumulator.MeasureSourceItem),
                    cancellationToken);
            }

            var progress = new Progress<ProgressUpdate>(update =>
                OnTransferProgress(operation, progressAccumulator.Apply(update)));
            var tuning = new Progress<TuningUpdate>(operation.ApplyTuning);
            void OnPassStarted(string operationId)
            {
                progressAccumulator.BeginPass(operationId);
                StartTransferProgress(operation, operationId);
            }
            var canRegisterUndo = !TransferConflictActions.MayReplace(action);
            // Everything committed across the first pass and any retry passes is undone as one
            // entry, and skipped conflicts are counted so the receipt is honest.
            var committedAll = new List<TransferResult>();
            var skippedCount = 0;
            var skippedSelections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selection = sources.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var replacedOnRetry = false;
            var undoRegistered = false;
            void PushUndoIfAny()
            {
                if ((!canRegisterUndo || replacedOnRetry) && committedAll.Count > 0)
                {
                    _lastTransferReplaced = true;
                }

                if (!canRegisterUndo || committedAll.Count == 0 || !committedAll.Any(item => item.CanUndo) || !ReferenceEquals(_workspace, workspace))
                {
                    return;
                }

                if (move)
                {
                    workspace.Undo.PushMove(committedAll.ToArray(), fileOps);
                }
                else
                {
                    workspace.Undo.PushCopy(committedAll.ToArray(), fileOps);
                }

                _lastTransferReplaced = false;
                undoRegistered = true;
                MarkTransferUndoable(operation, workspace.Undo);
                committedAll.Clear();
            }

            registerPartialUndo = PushUndoIfAny;
            void ShowCompletion() => CompleteTransferProgress(move, sources.Length - skippedSelections.Count,
                destination, skippedSelections.Count, undoRegistered, skippedCount - skippedSelections.Count);

            // After the first pass, failures are resolved one file at a time and
            // sent back as exact (source, destination, action) items.
            TransferItemRequest[]? retryItems = startItems;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    TransferResult[] results;
                    try
                    {
                        if (retryItems is not null)
                        {
                            results = move
                                ? await fileOps.MoveItemsAsync(
                                    retryItems,
                                    destination,
                                    progress,
                                    OnPassStarted,
                                    cancellationToken, tuning, operation.PolicyOverride)
                                // A pass of exact items is the same job going on (Retry, Continue): it does
                                // not read again the folders the passes before it finished.
                                : await fileOps.CopyItemsAsync(
                                    retryItems,
                                    destination,
                                    progress,
                                    OnPassStarted,
                                    cancellationToken, tuning, operation.PolicyOverride, useSavedScan: true);
                        }
                        else if (move)
                        {
                            results = await fileOps.MoveAsync(
                                sources,
                                destination,
                                action,
                                progress,
                                OnPassStarted,
                                cancellationToken, tuning, operation.PolicyOverride);
                        }
                        else
                        {
                            results = await fileOps.CopyAsync(
                                sources,
                                destination,
                                action,
                                progress,
                                OnPassStarted,
                                cancellationToken, tuning, operation.PolicyOverride, useSavedScan);
                        }
                    }
                    finally
                    {
                        // The file service has no task of this row until the next pass begins: its
                        // Pause button is off while the user is asked about what failed.
                        operation.PassEnded();
                    }

                    if (string.Equals(action, "skip", StringComparison.OrdinalIgnoreCase) && retryItems is null)
                    {
                        // One set of what arrived, asked once for each selected item.
                        var arrived = new PathSet(results.Select(item => item.Source));
                        foreach (var source in sources)
                        {
                            if (!arrived.Contains(source)
                                && skippedSelections.Add(source))
                            {
                                skippedCount++;
                            }
                        }
                    }

                    committedAll.AddRange(results);
                    PushUndoIfAny();
                    // What the task had kept of these files is kept no longer: they arrived.
                    operation.NotePassDone(results);

                    if (ReferenceEquals(_workspace, workspace) && !cancellationToken.IsCancellationRequested)
                    {
                        ShowCompletion();
                        await workspace.RefreshAffectedPanesAsync(
                            OperationLogController.TransferAffectedPaths(sources, destination, move),
                            cancellationToken);
                    }

                    break;
                }
                catch (TransferCanceledException exception)
                {
                    var committed = exception.Outcome.Committed;
                    committedAll.AddRange(committed);
                    PushUndoIfAny();

                    if (committed.Length > 0 && ReferenceEquals(_workspace, workspace))
                    {
                        await workspace.RefreshAffectedPanesAsync(
                            OperationLogController.TransferAffectedPaths(sources, destination, move),
                            CancellationToken.None);
                    }

                    return TransferOperationStatus.Cancelled;
                }
                catch (TransferOperationException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    var committed = exception.Outcome.Committed;
                    committedAll.AddRange(committed);
                    var selected = new PathSet(sources);
                    foreach (var skippedItem in exception.Outcome.Skipped)
                    {
                        if (selected.TryGetWritten(skippedItem.Source, out var matched) && skippedSelections.Add(matched))
                        {
                            skippedCount++;
                        }
                    }

                    if (ReferenceEquals(_workspace, workspace))
                    {
                        await workspace.RefreshAffectedPanesAsync(
                            OperationLogController.TransferAffectedPaths(sources, destination, move),
                            cancellationToken);
                    }

                    // The row knows what the pass kept and left before the user is asked: whatever the
                    // answer, the row says it, and its Retry goes on with it.
                    operation.NotePassLeft(retryItems, exception.Outcome);
                    var failures = exception.Outcome.Failed;
                    if (failures.Length == 0)
                    {
                        // Planning-level failure without per-item detail (older
                        // service): keep the top-level retry path.
                        if (!FileOperationService.IsConflict(exception)) throw;
                        var remaining = exception.RemainingSources(sources);
                        if (remaining.Length == 0)
                        {
                            PushUndoIfAny();
                            break;
                        }
                        var retryAction = await ChooseConflictActionFromBackendConflictAsync(
                            exception.Message, destination, move, remaining, conflictSession, cancellationToken);
                        if (retryAction is null) return TransferOperationStatus.Cancelled;
                        progressAccumulator.CompletePass([], TransferProgressAccumulator.MeasureSourceItem);
                        sources = remaining;
                        action = retryAction;
                        canRegisterUndo &= !TransferConflictActions.MayReplace(action);
                        continue;
                    }

                    var items = await ResolveTransferFailuresAsync(
                        failures, destination, move, sources, conflictSession, cancellationToken, preDecided,
                        TransferRetryPlan.NotStarted(exception.Outcome.Pending, failures), exception.Outcome.KeptFiles);
                    if (items is null)
                    {
                        return TransferOperationStatus.Cancelled;
                    }

                    // A pass the service stopped (a full destination) left selections it never started.
                    // Retry goes on with them. Letting the failed file go ends the task here: going on
                    // would only meet the same answer.
                    var pending = exception.Outcome.Pending;
                    if (pending.Length > 0 && items.Length == 0)
                    {
                        PushUndoIfAny();
                        // Why the pass was stopped, not the first thing it reported: that can be a conflict.
                        var stopped = TransferRetryPlan.StopReason(failures);
                        var (reason, _) = TransferFailureText.Describe(stopped.Kind, stopped.Error, stopped.Source);
                        operation.SetErrorMessage(reason);
                        ShowMessage(
                            move ? "Move stopped" : "Copy stopped",
                            TransferRetryPlan.StoppedMessage(reason, TransferRetryPlan.NotStarted(pending, failures), move),
                            InfoBarSeverity.Warning);
                        return TransferOperationStatus.Failed;
                    }
                    var retrySources = items.Select(item => item.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var skippedFailures = failures.Where(f => !retrySources.Contains(f.Source)).ToArray();
                    foreach (var failure in skippedFailures)
                    {
                        skippedCount++;
                        if (selection.Contains(failure.Source)) skippedSelections.Add(failure.Source);
                    }
                    if (items.Length == 0)
                    {
                        // Every failure was skipped by the user; what was committed stands.
                        PushUndoIfAny();
                        if (ReferenceEquals(_workspace, workspace))
                        {
                            ShowCompletion();
                        }
                        break;
                    }

                    await Task.Run(
                        () => progressAccumulator.CompletePass(
                            skippedFailures,
                            TransferProgressAccumulator.MeasureSourceItem),
                        cancellationToken);

                    // Counted above by what the user chose; the pending selections join them only now.
                    // A conflict the user skipped inside a folder that goes on is sent as a skip, or the
                    // folder's walk would meet the file again.
                    var skippedConflicts = skippedFailures
                        .Where(failure => failure.IsConflict)
                        .Select(failure => new TransferItemRequest { Source = failure.Source, Destination = failure.Destination })
                        .ToArray();
                    retryItems = TransferRetryPlan.WithPending(items, pending, destination, retryItems, skippedConflicts);
                    // The service marks replaced files ineligible. Other additions in this merge
                    // remain undoable, including files copied before the conflict was reported.
                    replacedOnRetry |= items.Any(item => TransferConflictActions.MayReplace(item.Action));
                }
                catch (IpcException exception) when (FileOperationService.IsConflict(exception) && !cancellationToken.IsCancellationRequested)
                {
                    var retryAction = await ChooseConflictActionFromBackendConflictAsync(
                        exception.Message,
                        destination,
                        move,
                        sources,
                        conflictSession,
                        cancellationToken);
                    if (retryAction is null)
                    {
                        return TransferOperationStatus.Cancelled;
                    }

                    progressAccumulator.CompletePass([], TransferProgressAccumulator.MeasureSourceItem);
                    action = retryAction;
                    canRegisterUndo &= !TransferConflictActions.MayReplace(action);
                }
            }

            return cancellationToken.IsCancellationRequested
                ? TransferOperationStatus.Cancelled
                : TransferOperationStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            return TransferOperationStatus.Cancelled;
        }
        catch (Exception exception)
        {
            var (summary, details) = TransferFailureText.Describe(null, exception.Message, null);
            operation.SetErrorMessage(summary);
            ShowMessage(
                move ? "Move" : "Copy",
                string.IsNullOrWhiteSpace(details) || string.Equals(details, summary, StringComparison.Ordinal)
                    ? summary
                    : $"{summary}{Environment.NewLine}Details: {details}",
                InfoBarSeverity.Error);
            return TransferOperationStatus.Failed;
        }
        finally
        {
            registerPartialUndo?.Invoke();
        }
    }

    private static TransferRunStatus TransferStatusToRunStatus(TransferOperationStatus status) => status switch
    {
        TransferOperationStatus.Completed => TransferRunStatus.Completed,
        TransferOperationStatus.Cancelled => TransferRunStatus.Cancelled,
        TransferOperationStatus.Failed => TransferRunStatus.Failed,
        TransferOperationStatus.Skipped => TransferRunStatus.Skipped,
        _ => TransferRunStatus.NoOp,
    };

    private static IReadOnlyList<string> VisiblePanePaths(ExplorerWorkspace workspace) =>
        workspace.DualPaneEnabled
            ? [workspace.Primary.Path, workspace.Secondary.Path]
            : [workspace.Active.Path];

    private async Task<string?> ChooseConflictActionAsync(
        string[] sources,
        string destination,
        bool move,
        TransferConflictSession session,
        Dictionary<string, string> preDecided,
        CancellationToken cancellationToken)
    {
        if (_workspace is null)
        {
            return null;
        }

        var conflicts = await ProbeDestinationConflictsAsync(sources, destination, cancellationToken);
        if (conflicts is null)
        {
            return "error";
        }

        if (conflicts.Count == 0)
        {
            return "error";
        }

        return await PromptEachConflictAsync(destination, conflicts, move, sources, session, preDecided, cancellationToken);
    }

    /// <summary>
    /// Several top-level names conflict: ask once per name (one dialog instance reused) until
    /// "Do this for all remaining conflicts" is ticked. Each choice applies only to that exact destination.
    /// </summary>
    private async Task<string?> PromptEachConflictAsync(
        string destination,
        IReadOnlyList<string> conflicts,
        bool move,
        string[] sources,
        TransferConflictSession session,
        Dictionary<string, string> preDecided,
        CancellationToken cancellationToken)
    {
        ConflictDialog? dialog = null;
        for (var index = 0; index < conflicts.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = conflicts[index];
            string? chosen;
            if (session.TryGetSticky(out var sticky))
            {
                chosen = sticky;
            }
            else
            {
                dialog ??= new ConflictDialog { XamlRoot = Content.XamlRoot };
                chosen = await PromptConflictActionAsync(
                    destination,
                    [name],
                    move,
                    sources,
                    session,
                    cancellationToken,
                    existingConflictPath: null,
                    reuse: dialog,
                    position: conflicts.Count > 1 ? (index + 1, conflicts.Count) : null);
            }

            if (chosen is null)
            {
                return null;
            }

            preDecided[name] = chosen;
        }

        if (session.TryGetSticky(out var stickyAll)
            && string.Equals(stickyAll, "skip", StringComparison.OrdinalIgnoreCase)
            && preDecided.Values.All(choice => string.Equals(choice, "skip", StringComparison.OrdinalIgnoreCase)))
        {
            preDecided.Clear();
            return "skip";
        }

        return "error";
    }

    /// <summary>The up-front choice for a reported conflict, matched by its top-level name under the destination.</summary>
    private static bool TryGetPreDecidedAction(
        IReadOnlyDictionary<string, string>? preDecided,
        string destination,
        TransferFailure failure,
        out string action)
    {
        action = "";
        if (preDecided is null || preDecided.Count == 0 || string.IsNullOrWhiteSpace(failure.Destination))
        {
            return false;
        }

        string relative;
        try
        {
            relative = System.IO.Path.GetRelativePath(destination, failure.Destination);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!string.Equals(relative, System.IO.Path.GetFileName(relative), StringComparison.Ordinal))
        {
            return false;
        }

        if (preDecided.TryGetValue(relative, out var found))
        {
            action = found;
            return true;
        }

        return false;
    }

    private async Task<IReadOnlyList<string>?> ProbeDestinationConflictsAsync(
        string[] sources,
        string destination,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(
                () => DropDestination.ProbeConflictingTransferNames(
                    sources,
                    destination,
                    NativePath.ExistsNoFollow,
                    cancellationToken,
                    NativePath.IsDirectoryNoFollow),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // A name-only listing cannot distinguish a merge from a conflict.
            // Let the service inspect the actual source and destination.
            return null;
        }
    }

    /// <summary>
    /// Turn the engine's per-file failures into exact retry items. Conflicts are
    /// decided one file at a time (or once with "apply to all"); errors are
    /// offered as a group with Retry or Skip. Returns null when the user cancels,
    /// an empty array when nothing is left to retry.
    /// </summary>
    private async Task<TransferItemRequest[]?> ResolveTransferFailuresAsync(
        TransferFailure[] failures,
        string destination,
        bool move,
        string[] sources,
        TransferConflictSession session,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? preDecided = null,
        int notStarted = 0,
        IReadOnlyList<TransferKept>? kept = null)
    {
        var items = new List<TransferItemRequest>();
        var errors = new List<TransferFailure>();
        // Two conflicts can have one destination: two files of one name from different folders. Replace is
        // offered for the first only, or the second would replace what the first had just put there.
        var replaced = new TransferReplaceTargets();
        foreach (var failure in failures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!failure.IsConflict)
            {
                if (!string.Equals(failure.Kind, "cancelled", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(failure.Source))
                {
                    errors.Add(failure);
                }
                continue;
            }

            var allowReplace = !failure.Error.Contains("different type", StringComparison.OrdinalIgnoreCase)
                && !failure.Error.Contains("multiple sources would replace", StringComparison.OrdinalIgnoreCase)
                && !PathRules.PathsEqual(failure.Source, failure.Destination)
                && !replaced.Contains(failure.Destination);
            string? chosen;
            // A per-name answer given up front wins over a later "do this for all" choice.
            if (TryGetPreDecidedAction(preDecided, destination, failure, out var decided) && (allowReplace || !TransferConflictActions.MayReplace(decided)))
            {
                chosen = decided;
            }
            else if (session.TryGetSticky(out var sticky) && (allowReplace || !TransferConflictActions.MayReplace(sticky)))
            {
                chosen = sticky;
            }
            else
            {
                var name = PathRules.Basename(string.IsNullOrWhiteSpace(failure.Destination)
                    ? failure.Source
                    : failure.Destination);
                chosen = await PromptConflictActionAsync(
                    destination,
                    [name],
                    move,
                    sources,
                    session,
                    cancellationToken,
                    string.IsNullOrWhiteSpace(failure.Destination) ? null : failure.Destination,
                    allowReplace: allowReplace,
                    incomingConflictPath: failure.Source);
            }

            if (chosen is null)
            {
                return null;
            }
            if (string.Equals(chosen, "skip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (TransferConflictActions.MayReplace(chosen))
            {
                replaced.Add(failure.Destination);
            }
            items.Add(new TransferItemRequest
            {
                Source = failure.Source,
                Destination = failure.Destination,
                Action = chosen,
            });
        }

        if (errors.Count > 0)
        {
            var retry = await PromptRetryFailedTransfersAsync(errors, move, notStarted, kept ?? [], cancellationToken);
            if (retry is null)
            {
                return null;
            }
            if (retry.Value)
            {
                items.AddRange(errors.Select(failure => new TransferItemRequest
                {
                    Source = failure.Source,
                    Destination = failure.Destination,
                    Action = "error",
                }));
            }
        }

        return items.ToArray();
    }

    /// <summary>
    /// Asks the file service what is in the way of the transfer (too little room, files the destination's file
    /// system cannot hold, a destination that takes no file) and, when something is, asks the user whether to go
    /// on. Nothing found shows nothing. False ends the task before it started.
    /// </summary>
    private async Task<bool> ConfirmPreflightAsync(
        FileOperationService fileOps,
        string[] sources,
        string destination,
        bool move,
        CancellationToken cancellationToken,
        Action<TransferPreflight>? answered = null)
    {
        TransferPreflight result;
        try
        {
            // Off the UI thread: the service walks the sources for up to two seconds. A share that is half
            // offline can hold its answer for much longer: after AnswerWithin the transfer starts without it.
            result = await Task.Run(
                    () => fileOps.PreflightTransferAsync(sources, destination, move, cancellationToken),
                    cancellationToken)
                .WaitAsync(TransferPreflightText.AnswerWithin, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // A file service that cannot be asked: the transfer starts, and the engine refuses what it must.
            return true;
        }

        answered?.Invoke(result);
        var lines = TransferPreflightText.Lines(result, destination, move);
        return lines.Count == 0 || await AskAboutPreflightAsync(lines, move, cancellationToken);
    }

    /// <summary>
    /// The question before a copy whose folders were found finished earlier: true to skip the finished folders,
    /// false to read everything, which is the default, and null for Cancel.
    /// </summary>
    private async Task<bool?> AskAboutSavedScanAsync(SavedScans saved, int selected, CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new ContentDialog
            {
                Title = SavedScanText.Title,
                Content = new TextBlock { Text = SavedScanText.Question(saved, selected), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = SavedScanText.ReadEverything,
                SecondaryButtonText = SavedScanText.SkipFinished,
                CloseButtonText = SavedScanText.Cancel,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };
            using var cancelDialog = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            var answer = await DialogHost.ShowAsync(dialog);
            cancellationToken.ThrowIfCancellationRequested();
            return answer switch
            {
                ContentDialogResult.Primary => false,
                ContentDialogResult.Secondary => true,
                _ => null,
            };
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    /// <summary>
    /// The dialog for what the check before a transfer found: a line for each finding, Cancel as the default and
    /// "Continue anyway". True when the user goes on.
    /// </summary>
    private async Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new StackPanel { Spacing = 8 };
            foreach (var line in lines)
            {
                rows.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
            }

            var dialog = new ContentDialog
            {
                Title = TransferPreflightText.Title(move),
                Content = rows,
                PrimaryButtonText = "Continue anyway",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot,
            };
            using var cancelDialog = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            var answer = await DialogHost.ShowAsync(dialog);
            cancellationToken.ThrowIfCancellationRequested();
            return answer == ContentDialogResult.Primary;
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    /// <summary>True = retry the failed files, false = skip them, null = cancel the operation.</summary>
    /// <param name="notStarted">
    /// The selected items a stopped pass (a full destination) never started. The prompt says how many: Retry
    /// goes on with them, and Skip leaves them.
    /// </param>
    /// <param name="kept">
    /// The large files the pass kept to be continued. A failed file that is one of them says so, and a line
    /// says what Retry, Skip and Cancel do with it.
    /// </param>
    private async Task<bool?> PromptRetryFailedTransfersAsync(
        IReadOnlyList<TransferFailure> errors,
        bool move,
        int notStarted,
        IReadOnlyList<TransferKept> kept,
        CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new StackPanel { Spacing = 4 };
            foreach (var failure in errors.Take(6))
            {
                var (summary, details) = TransferFailureText.Describe(failure.Kind, failure.Error, failure.Source);
                var text = FailureRowText(failure.Source, summary);
                if (TransferKeptFiles.IsKept(failure, kept))
                {
                    text += " (can be continued)";
                }

                if (!string.IsNullOrWhiteSpace(details) && (summary.StartsWith("The original was kept", StringComparison.Ordinal)
                    || summary.StartsWith("Replacement stopped", StringComparison.Ordinal)))
                {
                    text += Environment.NewLine + details;
                }

                var row = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
                if (!string.IsNullOrWhiteSpace(details))
                {
                    // Compact rows keep the raw error in a tooltip.
                    ToolTipService.SetToolTip(row, details);
                }

                rows.Children.Add(row);
            }

            if (errors.Count > 6)
            {
                rows.Children.Add(new TextBlock { Text = $"… and {errors.Count - 6} more", Opacity = 0.8 });
            }

            if (TransferKeptFiles.PromptLine(errors, kept) is { } continued)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = continued,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }

            if (TransferRetryPlan.NotStartedLine(notStarted, move) is { } left)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = left,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }

            var dialog = new ContentDialog
            {
                Title = errors.Count == 1
                    ? $"1 item could not be {(move ? "moved" : "copied")}"
                    : $"{errors.Count} items could not be {(move ? "moved" : "copied")}",
                Content = rows,
                PrimaryButtonText = "Retry",
                SecondaryButtonText = "Skip",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };
            using var cancelDialog = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            var result = await DialogHost.ShowAsync(dialog);
            cancellationToken.ThrowIfCancellationRequested();
            return result switch
            {
                ContentDialogResult.Primary => true,
                ContentDialogResult.Secondary => false,
                _ => null,
            };
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    /// <summary>One retry-prompt row: the plain summary, prefixed with the file name when it does not already name it.</summary>
    private static string FailureRowText(string source, string summary)
    {
        var name = PathRules.Basename(source);
        return string.IsNullOrWhiteSpace(name) || summary.Contains(name, StringComparison.OrdinalIgnoreCase)
            ? summary
            : $"{name} — {summary}";
    }

    private async Task<string?> ChooseConflictActionFromBackendConflictAsync(
        string message,
        string destination,
        bool move,
        string[] sources,
        TransferConflictSession session,
        CancellationToken cancellationToken)
    {
        if (session.TryGetSticky(out var sticky))
        {
            return sticky;
        }

        var conflictPath = ConflictPathFromMessage(message);
        var conflictName = string.IsNullOrWhiteSpace(conflictPath)
            ? PathRules.Basename(destination)
            : PathRules.Basename(conflictPath);
        IReadOnlyList<string> conflicts = string.IsNullOrWhiteSpace(conflictName)
            ? Array.Empty<string>()
            : [conflictName];
        return await PromptConflictActionAsync(destination, conflicts, move, sources, session, cancellationToken, conflictPath);
    }

    private static string ConflictPathFromMessage(string message)
    {
        var detail = message.StartsWith(Protocol.PrefixConflict, StringComparison.Ordinal)
            ? message[Protocol.PrefixConflict.Length..].Trim()
            : message.Trim();
        foreach (var marker in new[]
                 {
                     "destination already exists:",
                     "multiple sources would replace the same destination:",
                 })
        {
            var index = detail.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                return detail[(index + marker.Length)..].Trim();
            }
        }

        return detail;
    }

    private async Task<string?> PromptConflictActionAsync(
        string destination,
        IReadOnlyList<string> conflicts,
        bool move,
        string[] sources,
        TransferConflictSession session,
        CancellationToken cancellationToken,
        string? existingConflictPath = null,
        ConflictDialog? reuse = null,
        (int Index, int Count)? position = null,
        bool allowReplace = true,
        string? incomingConflictPath = null,
        bool links = false)
    {
        if (session.TryGetSticky(out var sticky) && (allowReplace || !TransferConflictActions.MayReplace(sticky)))
        {
            return sticky;
        }

        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = reuse ?? new ConflictDialog { XamlRoot = Content.XamlRoot };
            dialog.SetConflict(new TransferConflictPromptContext(
                Move: move,
                SourceCount: sources.Length,
                Destination: destination,
                TargetPane: PaneForDestination(destination),
                Conflicts: conflicts,
                Links: links));
            if (position is { } at)
            {
                dialog.Title = $"{dialog.Title} ({at.Index} of {at.Count})";
            }
            var comparisons = await Task.Run(() => TransferConflictComparisonLoader.Load(
                sources, destination, conflicts, cancellationToken, existingConflictPath, incomingConflictPath), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            dialog.ThumbnailLoader ??= LoadConflictThumbnailAsync;
            dialog.SetComparisons(comparisons, allowReplace);
            using var cancelDialog = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            await DialogHost.ShowAsync(dialog);
            cancellationToken.ThrowIfCancellationRequested();
            // The dialog's own Result is the radio choice made with Continue; Stop / Escape is Cancel.
            string? action = dialog.Result switch
            {
                ConflictResolution.Replace => TransferConflictActions.Replace,
                ConflictResolution.Skip => TransferConflictActions.Skip,
                ConflictResolution.KeepBoth => TransferConflictActions.KeepBoth,
                ConflictResolution.ReplaceIfNewer => TransferConflictActions.ReplaceOlder,
                ConflictResolution.ReplaceIfDifferent => TransferConflictActions.ReplaceDifferent,
                _ => null,
            };
            if (action is null)
            {
                return null;
            }

            session.Remember(action, dialog.ApplyToAllChecked);
            return action;
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    private PaneId? PaneForDestination(string destination)
    {
        var workspace = _workspace;
        if (workspace is null)
        {
            return null;
        }

        foreach (var pane in new[] { PaneId.Primary, PaneId.Secondary })
        {
            if (PathRules.PathsEqual(workspace.Pane(pane).Path, destination))
            {
                return pane;
            }
        }

        return null;
    }

    private async Task CopyOrMoveToOtherPaneAsync(bool move)
    {
        var workspace = _workspace;
        var paths = SelectedPaths;
        if (workspace is null || paths is null || paths.Length == 0)
        {
            return;
        }

        var destination = workspace.OtherPanePath();
        if (destination is null)
        {
            // The cross-pane buttons are disabled in single-pane mode; a stray command just says why.
            SetStatusText("Turn on dual pane to copy or move to the other pane.");
            return;
        }

        if (PathRules.AllLieDirectlyIn(paths, destination))
        {
            // Both panes show the folder the selection is in: every item would land on itself.
            SetStatusText("The other pane shows the same folder. Open another folder there first.");
            return;
        }

        // The pane is named now. After the transfer the active pane can be a different one, and "the other
        // pane" would then be the pane the files came from.
        var destinationPane = workspace.OtherPane().Id;
        await TransferWithConflictAsync(paths, destination, move);
        if (!ReferenceEquals(_workspace, workspace)
            || !PathRules.PathsEqual(workspace.Pane(destinationPane).Path, destination))
        {
            // The window moved on, or that pane was taken elsewhere meanwhile: leave it where the user put it.
            return;
        }

        await workspace.NavigatePaneAsync(destinationPane, destination, HistoryMode.None, activate: false);
    }

    private async Task PromptPackIntoFolderAsync()
    {
        var workspace = _workspace;
        var paths = SelectedPaths;
        if (workspace is null || paths is null || paths.Length == 0)
        {
            return;
        }

        var input = new TextBox { PlaceholderText = "Folder name" };
        var dialog = new ContentDialog
        {
            Title = "Pack into Folder",
            Content = input,
            PrimaryButtonText = "Pack",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text))
        {
            return;
        }
        if (!ReferenceEquals(_workspace, workspace))
        {
            return;
        }

        var utilityCts = BeginUtilityOperation("PromptPackIntoFolderAsync");
        try
        {
            await workspace.PackIntoFolderAsync(paths, input.Text.Trim(), utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Pack into folder", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    /// <summary>
    /// "Unpack folder here" for every selected folder: one action with one Undo step. A question is asked first
    /// when names collide, and what stayed behind is said in the message bar.
    /// </summary>
    private async Task UnpackSelectedFoldersAsync()
    {
        var workspace = _workspace;
        var rows = ActiveSelectedRows;
        if (workspace is null || rows.Count == 0 || rows.Any(row => !row.IsDir))
        {
            return;
        }

        // In the pane's order, not the order of the clicks: with "Keep both, numbered" the folder that comes
        // first keeps the plain name.
        var files = workspace.ActivePane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles;
        var selected = rows.ToHashSet(ReferenceEqualityComparer.Instance);
        var place = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < files.Count && place.Count < selected.Count; index++)
        {
            if (selected.Contains(files[index]))
            {
                place[files[index]] = index;
            }
        }

        var folders = rows.OrderBy(row => place.GetValueOrDefault(row, int.MaxValue)).Select(row => row.Path).ToArray();
        var utilityCts = BeginUtilityOperation("UnpackSelectedFoldersAsync");
        try
        {
            // The unpack lists the folders off this thread; the question is shown on it.
            var outcome = await workspace.UnpackFoldersAsync(
                folders,
                collisions => PluginUiDispatch.RunAsync(
                    DispatcherQueue,
                    () => AskAboutUnpackCollisionsAsync(folders.Length, collisions)),
                utilityCts.Token);
            if (UnpackText.Result(outcome) is { } text && ReferenceEquals(_workspace, workspace))
            {
                // A warning when an item could not be moved; what else stayed, the user chose.
                ShowMessage("Unpack", text, outcome.NotMoved > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Unpack", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    /// <summary>
    /// Asks what to do with the items whose names are taken: the folder's name in front, a number, or leaving
    /// them where they are. Null when the dialog is closed any other way than with Unpack.
    /// </summary>
    private async Task<UnpackCollisionAnswer?> AskAboutUnpackCollisionsAsync(int folders, UnpackCollisions collisions)
    {
        var (dialog, answers) = BuildUnpackQuestion(folders, collisions);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        return UnpackAnswerOf(answers);
    }

    /// <summary>The question, with the three answers and the first of them selected. The UI smoke shows it too.</summary>
    private (ContentDialog Dialog, RadioButtons Answers) BuildUnpackQuestion(int folders, UnpackCollisions collisions)
    {
        var options = new RadioButtons();
        // The group is read with the question, and each answer with its words and its example: a radio button
        // whose content is a panel has no name of its own for a screen reader.
        AutomationProperties.SetName(options, UnpackText.Question(collisions));
        foreach (var answer in Enum.GetValues<UnpackCollisionAnswer>())
        {
            // The example goes below the words, so a long name is cut at the dialog's edge, not pushed past it.
            var label = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };
            label.Children.Add(new TextBlock { Text = UnpackText.OptionLabel(answer) });
            var example = UnpackText.OptionExample(answer, collisions);
            if (example.Length > 0)
            {
                label.Children.Add(new TextBlock
                {
                    Text = example,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var option = new RadioButton { Content = label };
            AutomationProperties.SetName(option, UnpackText.OptionSpoken(answer, collisions));
            ToolTipService.SetToolTip(option, UnpackText.OptionSpoken(answer, collisions));
            options.Items.Add(option);
        }

        // The first answer, the folder's name in front, is the one the question exists for.
        options.SelectedIndex = 0;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = UnpackText.Question(collisions), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(options);
        var dialog = new ContentDialog
        {
            Title = UnpackText.Title(folders),
            Content = content,
            PrimaryButtonText = "Unpack",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        return (dialog, options);
    }

    /// <summary>The answer that is selected, in the order the answers are shown.</summary>
    private static UnpackCollisionAnswer? UnpackAnswerOf(RadioButtons answers)
    {
        var all = Enum.GetValues<UnpackCollisionAnswer>();
        var chosen = answers.SelectedIndex;
        return chosen >= 0 && chosen < all.Length ? all[chosen] : null;
    }

    private async Task ExtractSelectedArchiveAsync(string mode)
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null || ActiveSelectedRow is not { } row || !ArchivePaths.IsArchiveFile(row.Path))
        {
            return;
        }

        var archiveCts = BeginArchiveOperation();
        try
        {
            var info = await fileOps.ListArchiveAsync(row.Path, archiveCts.Token);
            if (!ReferenceEquals(_workspace, workspace) || archiveCts.IsCancellationRequested)
            {
                return;
            }

            var destination = workspace.Active.Path;
            if (mode == "ctx-extract-folder")
            {
                destination = PathRules.JoinPath(workspace.Active.Path, ArchivePaths.ExtractFolderName(row.Name));
            }
            else if (mode == "ctx-extract-to")
            {
                var picked = await PickFolderAsync(workspace.Active.Path);
                if (picked is null
                    || !ReferenceEquals(_workspace, workspace)
                    || archiveCts.IsCancellationRequested)
                {
                    return;
                }

                destination = picked;
            }

            if (ArchivePaths.IsEngineArchive(info.Path))
            {
                // Plugin formats run as a Transfers row with progress and Cancel; the built-ins keep the dialog.
                var archivePath = info.Path;
                var extractDestination = destination;
                if (EnqueueArchiveTransfer(new ArchiveTransferRequest(
                    $"Extracting {row.Name}",
                    extractDestination,
                    (progress, operationStarted, token) => fileOps.ExtractArchiveTrackedAsync(
                        archivePath, extractDestination, progress, operationStarted, token),
                    [extractDestination])) is not null)
                {
                    return;
                }
            }

            await DialogHost.RunWithProgressAsync(
                Content.XamlRoot,
                "Extract archive",
                $"Extracting {row.Name} to {destination}…",
                (_, token) => fileOps.ExtractArchiveAsync(info.Path, destination, token),
                archiveCts.Token);
            if (ReferenceEquals(_workspace, workspace) && !archiveCts.IsCancellationRequested)
            {
                await workspace.RefreshAffectedPanesAsync([destination], archiveCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Extract archive", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishArchiveOperation(archiveCts);
        }
    }

    private async Task<string?> PickFolderAsync(string? defaultPath)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        if (!string.IsNullOrWhiteSpace(defaultPath))
        {
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        }

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private async Task PromptAdvancedRenameAsync()
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        var backend = _backend;
        var selected = ActiveSelectedRows;
        if (workspace is null || fileOps is null || backend is null || selected.Count == 0)
        {
            return;
        }

        var selectedEntries = selected.Select(row => new FileEntry
        {
            Name = row.Name,
            Path = row.Path,
            IsDir = row.IsDir,
            Size = row.Size,
            Extension = row.Extension,
        }).ToArray();

        var renameWindow = new AdvancedRenameDialog(
            selectedEntries,
            workspace.Active.Path,
            (path, cancellationToken) => backend.ListDirectoryAsync(path, onChunk: null, cancellationToken));

        if (await renameWindow.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var requests = renameWindow.RenameRequests;
        if (requests.Length == 0)
        {
            ShowMessage("Advanced rename", "No names would change.", InfoBarSeverity.Informational);
            return;
        }

        if (!ReferenceEquals(_workspace, workspace))
        {
            return;
        }

        var utilityCts = BeginUtilityOperation("PromptAdvancedRenameAsync");
        try
        {
            var renamed = await fileOps.BatchRenameAsync(requests, utilityCts.Token);
            utilityCts.Token.ThrowIfCancellationRequested();
            workspace.Undo.PushRename(requests.Select(request => request.Path).ToArray(), renamed, fileOps);
            if (ReferenceEquals(_workspace, workspace) && !utilityCts.IsCancellationRequested)
            {
                await workspace.RefreshAffectedPanesAsync(
                    [.. requests.Select(request => request.Path), .. renamed],
                    utilityCts.Token);
            }

            SetStatusText(requests.Length == 1
                ? "Renamed 1 item"
                : $"Renamed {requests.Length} items");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Advanced rename", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    private async Task UndoLastAsync()
    {
        var workspace = _workspace;
        if (workspace is null || !workspace.Undo.CanUndo)
        {
            SetStatusText(_lastTransferReplaced
                ? "Nothing to undo: a transfer that was allowed to replace files is not recorded for Undo"
                : "Nothing to undo");
            return;
        }

        // Captured before undoing: the entry is gone afterwards.
        var description = workspace.Undo.NextUndoDescription;
        var failed = workspace.Undo.NextUndo;
        var utilityCts = BeginUtilityOperation("UndoLastAsync");
        try
        {
            try
            {
                await workspace.Undo.UndoAsync(utilityCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                ShowUndoFailure(workspace, failed, exception.Message);
                return;
            }

            ClearTransferUndoable();
            if (ReferenceEquals(_workspace, workspace) && !utilityCts.IsCancellationRequested)
            {
                // The step is undone by now: a refresh that fails is reported on its own, not as a failed Undo.
                var undone = string.IsNullOrWhiteSpace(description) ? "Undone" : $"Undid: {description}";
                try
                {
                    await workspace.RefreshAffectedPanesAsync(VisiblePanePaths(workspace), utilityCts.Token);
                    SetStatusText(undone);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception exception)
                {
                    ShowMessage("Undo", $"{undone}. The folder view could not be refreshed: {exception.Message}", InfoBarSeverity.Warning);
                }
            }
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    private async Task RedoLastAsync()
    {
        var workspace = _workspace;
        if (workspace is null || !workspace.Undo.CanRedo)
        {
            SetStatusText("Nothing to redo");
            return;
        }

        var utilityCts = BeginUtilityOperation("RedoLastAsync");
        try
        {
            await workspace.Undo.RedoAsync(utilityCts.Token);
            if (ReferenceEquals(_workspace, workspace) && !utilityCts.IsCancellationRequested)
            {
                await workspace.RefreshAffectedPanesAsync(VisiblePanePaths(workspace), utilityCts.Token);
                SetStatusText(workspace.Undo.LastNotice is { } notice ? $"Redone. {notice}" : "Redone");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Redo", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    private void OnSidebarDividerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_workspace?.Settings.SidebarVisible != true)
        {
            return;
        }

        _sidebarDragging = true;
        _sidebarMoved = false;
        SidebarDivider.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSidebarDividerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_sidebarDragging || _workspace is null)
        {
            return;
        }

        var width = UiSettings.NormalizeSidebarWidth(e.GetCurrentPoint(RootGrid).Position.X);
        if (Math.Abs(width - _workspace.Settings.SidebarWidth) > 1)
        {
            _sidebarMoved = true;
        }

        _workspace.Settings.SidebarWidth = width;
        ApplySidebarLayout();
        e.Handled = true;
    }

    private async void OnSidebarDividerReleased(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _sidebarDragging;
        _sidebarDragging = false;
        SidebarDivider.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (wasDragging && _sidebarMoved && _workspace is not null)
        {
            await RunUiActionAsync("Resize sidebar", () => _workspace.SaveUiSettingsAsync());
        }
    }

    private async void OnSidebarDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_workspace?.Settings.SidebarVisible != true)
        {
            return;
        }

        await RunUiActionAsync("Sidebar", () => ToggleSidebarAsync());
    }

    private void OnPreviewDividerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_workspace?.Settings.PreviewVisible != true)
        {
            return;
        }

        _previewDragging = true;
        _previewMoved = false;
        PreviewDivider.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPreviewDividerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_previewDragging || _workspace is null)
        {
            return;
        }

        var hostWidth = ExplorerContentGrid.ActualWidth;
        if (hostWidth <= 0)
        {
            return;
        }

        var width = UiSettings.NormalizePreviewWidth(
            hostWidth - e.GetCurrentPoint(ExplorerContentGrid).Position.X);
        if (Math.Abs(width - _workspace.Settings.PreviewWidth) > 1)
        {
            _previewMoved = true;
        }

        _workspace.Settings.PreviewWidth = width;
        ApplyPreviewVisibility();
        e.Handled = true;
    }

    private async void OnPreviewDividerReleased(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _previewDragging;
        _previewDragging = false;
        PreviewDivider.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        var workspace = _workspace;
        if (wasDragging && _previewMoved && workspace is not null)
        {
            await RunUiActionAsync("Resize preview pane", () => workspace.SaveUiSettingsAsync());
        }
    }

    private void OnPreviewDividerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_workspace?.Settings.PreviewVisible != true)
        {
            return;
        }

        OnTogglePreview(sender, e);
    }

    private void OnColumnThumbPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not ColumnResizeTarget target)
        {
            return;
        }

        _columnDragging = true;
        _columnDragId = target.ColumnId;
        _columnDragPane = target.Pane;
        _columnDragStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _columnDragStartWidth = ColumnLayoutHost.For(_columnDragPane).WidthOf(_columnDragId);
        element.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnColumnThumbMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_columnDragging || _columnDragId is null)
        {
            return;
        }

        var delta = e.GetCurrentPoint(RootGrid).Position.X - _columnDragStartX;
        var columns = _workspace?.ColumnsFor(_columnDragPane) ?? ColumnLayoutHost.For(_columnDragPane);
        columns.Resize(_columnDragId, _columnDragStartWidth + delta);
        ApplyColumnWidths();
        e.Handled = true;
    }

    private async void OnColumnThumbReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_columnDragging)
        {
            return;
        }

        _columnDragging = false;
        _columnDragId = null;
        if (sender is FrameworkElement element)
        {
            element.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
        if (_workspace is not null)
        {
            await RunUiActionAsync("Resize columns", () => _workspace.SaveUiSettingsAsync());
        }
    }

    private void OnColumnThumbDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not ColumnResizeTarget target)
        {
            return;
        }

        e.Handled = true;
        _columnDragging = false;
        _columnDragId = null;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (shift)
        {
            SizeAllColumnsToFit(target.Pane);
        }
        else
        {
            SizeColumnToFit(target.ColumnId, target.Pane, save: true);
        }
    }

    private void ApplyColumnWidths()
    {
        var primaryBase = _workspace?.ColumnsFor(PaneId.Primary) ?? ColumnLayoutHost.For(PaneId.Primary);
        var secondaryBase = _workspace?.ColumnsFor(PaneId.Secondary) ?? ColumnLayoutHost.For(PaneId.Secondary);
        var primary = EffectiveColumnsForPane(primaryBase, PaneId.Primary);
        var secondary = EffectiveColumnsForPane(secondaryBase, PaneId.Secondary);
        ColumnLayoutHost.ApplyEffective(primary, secondary);
        ApplyColumnHeader(PrimaryColumnHeader, primary, PaneId.Primary, ref _primaryColumnHeaderKey);
        ApplyColumnHeader(SecondaryColumnHeader, secondary, PaneId.Secondary, ref _secondaryColumnHeaderKey);
        ApplyDetailsSurface(PaneId.Primary, primary);
        ApplyDetailsSurface(PaneId.Secondary, secondary);
    }

    private ColumnLayout EffectiveColumnsForPane(ColumnLayout columns, PaneId pane)
    {
        var paneWidth = pane == PaneId.Secondary ? SecondaryPaneRoot.ActualWidth : PrimaryPaneRoot.ActualWidth;
        return columns.EffectiveForPaneWidth(
            paneWidth,
            _workspace?.DualPaneEnabled == true,
            // The status column shows only when a plugin decorates rows.
            decorationsAvailable: _workspace?.RowDecorations.HasProviders == true);
    }

    private static void ClearDetailsItemWidths(ListView list)
    {
        foreach (var (_, item) in DetailsFileListView.RealizedContainers(list))
        {
            item.MinWidth = 0;
            item.Width = double.NaN;
        }
    }

    private void ApplyDetailsSurface(PaneId pane, ColumnLayout columns)
    {
        var details = EffectiveFileListViewForPane(pane) == "details";
        var scrollBar = pane == PaneId.Secondary ? SecondaryDetailsHorizontalScrollBar : PrimaryDetailsHorizontalScrollBar;
        var surface = pane == PaneId.Secondary ? SecondaryFileSurface : PrimaryFileSurface;
        var viewport = pane == PaneId.Secondary ? SecondaryFileViewport : PrimaryFileViewport;
        var header = pane == PaneId.Secondary ? SecondaryColumnHeader : PrimaryColumnHeader;
        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        var detailsList = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        var paneWidth = pane == PaneId.Secondary ? SecondaryPaneRoot.ActualWidth : PrimaryPaneRoot.ActualWidth;
        var viewportWidth = Math.Max(1, FileViewportWidthForPane(pane, paneWidth));

        if (!details)
        {
            list.Width = double.NaN;
            surface.HorizontalAlignment = HorizontalAlignment.Stretch;
            scrollBar.Visibility = Visibility.Collapsed;
            scrollBar.Value = 0;
            ClearDetailsItemWidths(list);
            ApplyDetailsHorizontalOffset(pane, header, 0);
            ResetHiddenListHorizontalScroll(list);
            return;
        }

        var contentWidth = DetailsContentWidth(columns);
        var maxOffset = Math.Max(0, contentWidth - viewportWidth);
        var nextOffset = Math.Min(scrollBar.Value, maxOffset);
        surface.HorizontalAlignment = HorizontalAlignment.Stretch;
        ConfigureDetailsHorizontalScrollBar(scrollBar, viewportWidth, maxOffset, nextOffset);
        ApplyDetailsHorizontalOffset(pane, header, nextOffset);
        detailsList.ApplyDetailsLayout(columns, FileListViewHost.IconSizeFor(pane), viewportWidth, nextOffset);
        surface.InvalidateMeasure();
        viewport.InvalidateMeasure();
        detailsList.InvalidateMeasure();
        ResetHiddenListHorizontalScroll(list);
    }

    private static void ConfigureDetailsHorizontalScrollBar(
        ScrollBar scrollBar,
        double viewportWidth,
        double maxOffset,
        double value)
    {
        scrollBar.Minimum = 0;
        scrollBar.Maximum = maxOffset;
        scrollBar.ViewportSize = viewportWidth;
        scrollBar.SmallChange = 32;
        scrollBar.LargeChange = Math.Max(32, viewportWidth * 0.85);
        scrollBar.Visibility = maxOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        if (Math.Abs(scrollBar.Value - value) > 0.5)
        {
            scrollBar.Value = value;
        }
    }

    private void OnPrimaryDetailsHorizontalScrollChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        OnDetailsHorizontalScrollChanged(PaneId.Primary, e.NewValue);

    private void OnSecondaryDetailsHorizontalScrollChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        OnDetailsHorizontalScrollChanged(PaneId.Secondary, e.NewValue);

    private void OnDetailsHorizontalScrollChanged(PaneId pane, double offset)
    {
        var header = pane == PaneId.Secondary ? SecondaryColumnHeader : PrimaryColumnHeader;
        var maxOffset = pane == PaneId.Secondary
            ? SecondaryDetailsHorizontalScrollBar.Maximum
            : PrimaryDetailsHorizontalScrollBar.Maximum;
        ApplyDetailsHorizontalOffset(pane, header, Math.Min(offset, maxOffset));
    }

    private static void ApplyDetailsHorizontalOffset(PaneId pane, Grid header, double offset)
    {
        var nextOffset = Math.Max(0, offset);
        if (header.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            header.RenderTransform = transform;
        }

        transform.X = Math.Abs(nextOffset) > 0.5 ? -nextOffset : 0;
        FileListHorizontalScrollHost.Apply(pane, nextOffset);
    }

    private void QueueDetailsScrollRefresh()
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            PrimaryFileSurface.UpdateLayout();
            SecondaryFileSurface.UpdateLayout();
            PrimaryDetailsFileList.UpdateLayout();
            SecondaryDetailsFileList.UpdateLayout();
            ResetHiddenListHorizontalScroll(PrimaryFileList);
            ResetHiddenListHorizontalScroll(SecondaryFileList);
            ApplyColumnWidths();
        });
    }

    private static void ResetHiddenListHorizontalScroll(ListView list)
    {
        if (FindDescendantScrollViewer(list) is not { } scroller)
        {
            return;
        }

        scroller.HorizontalScrollMode = ScrollMode.Disabled;
        scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        if (Math.Abs(scroller.HorizontalOffset) > 0.5)
        {
            scroller.ChangeView(0, null, null, disableAnimation: true);
        }
    }
}
