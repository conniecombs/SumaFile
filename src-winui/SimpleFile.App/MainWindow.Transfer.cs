using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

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
        if (_engineRoute is not null) return false;
        var selection = rows.ToArray();
        if (selection.Any(row => row.IsPending || _rangeLoads.ContainsKey(row.Pane))) return false;
        _dragPaths = selection.Select(row => row.Path).ToArray();
        if (_dragPaths.Length == 0)
        {
            return false;
        }

        data.SetText(InternalDragText.Write(_dragPaths));
        data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;

        // Defer StorageItem resolution so we don't block the UI thread on slow/network paths.
        // The provider callback runs asynchronously when an external drop target requests the data.
        var paths = _dragPaths;
        var folders = selection.Select(row => row.IsDir).ToArray();
        var dispatcher = DispatcherQueue;
        data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                request.SetData(await ResolveStorageItemsAsync(paths, folders));
            }
            catch (Exception)
            {
                // Complete without a payload. Never supply a subset to a move target.
                dispatcher.TryEnqueue(() => ShowMessage("Drag items",
                    "Some items are unavailable. Check the drive and try again.", InfoBarSeverity.Warning));
            }
            finally
            {
                try { deferral.Complete(); }
                catch (Exception) { /* The receiving app dropped the request. */ }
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

        var hovered = HoveredFileRow(e, pane);
        var target = DropDestination.Resolve(_workspace.Pane(pane).Path, hovered?.Path, hovered?.IsDir == true);
        if (_providerDrag is { } remote && e.DataView.Contains(ProviderDragFormat))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
            e.DragUIOverride.Caption = $"Download from {remote.Source.Session.Name} to {target.Destination}";
            SetPaneDragHighlight(pane, !target.OntoFolder);
            ShowDropTargetRow(pane, target.OntoFolder ? hovered : null);
            return;
        }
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
        if (_engineRoute is not null || _workspace?.FileOps is null)
        {
            return;
        }

        var hovered = HoveredFileRow(e, pane);
        var target = DropDestination.Resolve(_workspace.Pane(pane).Path, hovered?.Path, hovered?.IsDir == true);
        if (_providerDrag is { } remote && e.DataView.Contains(ProviderDragFormat))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
            _workspace.ActivatePane(pane);
            EndProviderDrag(remote.Source);
            await remote.Source.DownloadAsync(target.Destination, remote.Paths);
            return;
        }
        var move = DropDestination.IsMove(
            internalDrag: _dragPaths.Length > 0,
            controlHeld: (e.Modifiers & Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control) != 0);
        var workspace = _workspace;
        var deferral = e.GetDeferral();
        List<string> sources;
        try { sources = await ReadDroppedPathsAsync(e); }
        finally { deferral.Complete(); }
        if (sources.Count == 0 || _workspace != workspace) return;

        if (!DropDestination.IsValidDrop(sources, target.Destination, move))
        {
            SetStatusText("Cannot drop into that location");
            return;
        }

        _workspace.ActivatePane(pane);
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
        var point = e.GetPosition(list);
        foreach (var (index, container) in DetailsFileListView.RealizedContainers(list))
        {
            var bounds = container.TransformToVisual(list)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (bounds.Contains(point))
            {
                // The compact cache can skip thousands of files between pages.
                return index >= 0 && index < list.Items.Count && list.Items[index] is FileRow { IsPending: false } row ? row : null;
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
                var paths = await ReadPackageAsync(e.DataView, async (view, token) =>
                    ClipboardFiles.Parse(InternalDragText.Read(await view.GetTextAsync()), token));
                return [.. paths];
            }

            return [];
        }

        return [.. await ReadPackageAsync(e.DataView, ReadStoragePathsAsync)];
    }

    // The offer to continue interrupted transfers. It outlives the messages that take the bar from it: the file
    // service offers a transfer once in its life.
    private readonly ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>> _continueOffer = new();
    private bool _continueHooked;

    /// <summary>
    /// Shows the message about interrupted transfers with a Continue button, when one of them can be continued.
    /// The button lets the user review one job and start it through the queue, as a pass of the items that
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

    private async Task<InterruptedTransferContinuation?> ReviewRecoveryAsync(
        ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>>.Shown offer, bool discard)
    {
        if (!ReferenceEquals(_continueOffer.Current, offer)) return null;
        try
        {
            var dialog = new RecoveryDialog(Content.XamlRoot, offer.What, discard);
            if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary ||
                !ReferenceEquals(_continueOffer.Current, offer) || dialog.Selected is not { } selected ||
                _workspace?.FileOps is null) return null;
            return ReferenceEquals(_continueOffer.Current, offer) ? selected : null;
        }
        catch (Exception error)
        {
            SetStatusText(error.Message);
            return null;
        }
    }

    private void ShowContinueOffer(ContinueOffer<IReadOnlyList<InterruptedTransferContinuation>>.Shown offer)
    {
        ShowMessage(offer.Title, offer.Message, (InfoBarSeverity)offer.Severity);
        var button = new Button { Content = "Continue" };
        AutomationProperties.SetName(
            button,
            offer.What.Count == 1 ? "Continue the interrupted transfer" : "Continue the interrupted transfers");
        button.Click += async (_, _) =>
        {
            if (await ReviewRecoveryAsync(offer, discard: false) is not { } transfer) return;
            if (_continueOffer.Use() is not { } continuations)
            {
                return;
            }

            MessageBar.ActionButton = null;
            MessageBar.Content = null;
            var left = RecoveryReview.Remaining(continuations, transfer, discard: false);
            if (InterruptedTransfersText.ContinueMessage(left) is { } remaining)
                ShowContinueOffer(_continueOffer.Offer(offer.Title, remaining, (int)InfoBarSeverity.Informational, left));
            else
                MessageBar.IsOpen = false;

            if (transfer.QueueId is { } id) _ = RunUiActionAsync("Continue", () => ResumeSavedTransferAsync(id, transfer));
            else _ = TransferWithConflictAsync(transfer.Sources, transfer.Destination, transfer.Move, transfer.Items, transfer.Kept);
        };
        MessageBar.ActionButton = button;

        // Large files that were kept to be continued take room on the destination until they are continued or
        // seven days have passed. Who does not want them deletes them here. That deletes the kept files and
        // nothing else: a transfer of the same message that was only cut short stays on offer.
        TransferKept[] checkpoints = [.. offer.What.SelectMany(transfer => transfer.Kept)];
        if (checkpoints.Length == 0)
        {
            MessageBar.Content = null;
            return;
        }

        var delete = new Button { Content = "Delete kept files" };
        AutomationProperties.SetName(
            delete,
            checkpoints.Length == 1
                ? "Delete the file that was kept to be continued"
                : "Delete the files that were kept to be continued");
        delete.Click += async (_, _) =>
        {
            if (await ReviewRecoveryAsync(offer, discard: true) is not { } transfer) return;
            if (_continueOffer.Use() is not { } continuations)
            {
                return;
            }

            MessageBar.ActionButton = null;
            MessageBar.Content = null;
            var settled = await DiscardKeptFilesAsync(transfer.Kept);
            // A response with a failed or busy checkpoint does not say which one.
            // Leave this exact offer available for another guarded attempt.
            var left = settled ? RecoveryReview.Remaining(continuations, transfer, discard: true) : continuations;
            if (left.Count == 0 || InterruptedTransfersText.ContinueMessage(left) is not { } remaining)
            {
                MessageBar.IsOpen = false;
                return;
            }

            ShowContinueOffer(_continueOffer.Offer(offer.Title, remaining,
                (int)(settled ? InfoBarSeverity.Informational : InfoBarSeverity.Warning), left));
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
    /// <param name="chosen">Identity of the folder confirmed in Copy or move to, retained on Retry and restart.</param>
    private async Task<TransferRunStatus> TransferWithConflictAsync(
        string[] sources,
        string destination,
        bool move,
        TransferItemRequest[]? startItems = null,
        IReadOnlyList<TransferKept>? kept = null,
        string? decidedAction = null,
        TransferTicket? restored = null,
        TransferTarget? chosen = null,
        TransferPolicy? retryPolicy = null)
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

        // An engine-owned copy must never also create a legacy queue ticket.
        if (_engineRoute is { } engine)
            return await CopyWithEngineAsync(engine, workspace, _transfer, sources, destination, move, chosen,
                startItems is null && kept is null && decidedAction is null && restored is null && retryPolicy is null);

        // Queue immediately so the row is available to Pause/Cancel. Commit its
        // source list off the UI thread before permitting any filesystem change.
        chosen ??= restored?.Header.ChosenFolder;
        var policy = restored?.Header.Policy ?? TransferTicket.SafePolicy(retryPolicy);
        var saving = restored is not null ? Task.FromResult<TransferTicket?>(restored)
            : SaveTransferAsync(sources, destination, move, startItems, chosen, policy);
        _ = KeepQueueWriteAsync(saving);
        var journal = new TransferQueueJournal(saving, restored?.Header.Started == true, KeepQueueWriteAsync, SetStatusText);
        var freshScan = restored?.Header.LegacyResult == true || kept is not null;
        var operation = _transfer.Enqueue(
            sources, destination, move, async (queuedOperation, token) =>
            {
                token.ThrowIfCancellationRequested();
                queuedOperation.ChosenFolder = chosen;
                queuedOperation.RequireFreshScan = freshScan;
                queuedOperation.PolicyOverride ??= policy;
                await journal.StartingAsync(queuedOperation);
                token.ThrowIfCancellationRequested();
                var coordinator = new TransferCoordinator(workspace, CreateTransferPrompts(), new TransferPresentation(this));
                return await coordinator.RunAsync(queuedOperation, token, startItems, decidedAction);
            });
        operation.ChosenFolder = chosen;
        operation.PolicyOverride = policy;
        var tracking = journal.TrackAsync(operation, startItems);
        if (kept is { Count: > 0 })
        {
            operation.NoteKept(kept);
        }

        ShowTransferProgressWindow(activate: false);

        var status = await operation.CompletionTask;
        await tracking;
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
        var checkpoints = operation.KeptFiles.ToArray();
        if (checkpoints.Length == 0)
        {
            return;
        }

        if (await DiscardKeptFilesAsync(checkpoints))
            operation.ForgetKept(checkpoints.Select(file => file.Destination));
    }

    private sealed class TransferPresentation(MainWindow owner) : ITransferPresentation
    {
        public bool IsCurrent(ExplorerWorkspace workspace) => ReferenceEquals(owner._workspace, workspace);

        public void StartTransferProgress(TransferOperationViewModel operation, string operationId) =>
            owner.StartTransferProgress(operation, operationId);

        public void OnTransferProgress(TransferOperationViewModel operation, ProgressUpdate update) =>
            owner.OnTransferProgress(operation, update);

        public void UndoChanged(TransferOperationViewModel operation, UndoStack? undo)
        {
            owner._lastTransferReplaced = undo is null;
            if (undo is not null) owner.MarkTransferUndoable(operation, undo);
        }

        public void CompleteTransferProgress(bool move, int itemCount, string destination, int skipped,
            bool undoable, int skippedChildren) =>
            owner.CompleteTransferProgress(move, itemCount, destination, skipped, undoable, skippedChildren);

        public void ShowWarning(string title, string message) => owner.ShowMessage(title, message, InfoBarSeverity.Warning);

        public void ShowError(string title, string message) => owner.ShowMessage(title, message, InfoBarSeverity.Error);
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

    private ITransferPrompts CreateTransferPrompts(ConflictDialog? reuse = null) =>
        new WinUiTransferPrompts(() => Content.XamlRoot, PaneForDestination, LoadConflictThumbnailAsync,
            _transferPromptGate, reuse);

    private Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken) =>
        CreateTransferPrompts().AskAboutPreflightAsync(lines, move, cancellationToken);

    // Paste as links shares the same conflict rules, with replacement disabled.
    private Task<string?> PromptConflictActionAsync(string destination, IReadOnlyList<string> conflicts,
        bool move, string[] sources, TransferConflictSession session, CancellationToken cancellationToken,
        string? existingConflictPath = null, bool allowReplace = true, string? incomingConflictPath = null,
        bool links = false) =>
        session.ChooseAsync(CreateTransferPrompts(), new TransferConflictRequest(destination, conflicts, move, sources,
            existingConflictPath, AllowReplace: allowReplace, IncomingConflictPath: incomingConflictPath, Links: links),
            cancellationToken);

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

        if (_engineRoute is not null && (move || !workspace.DualPaneEnabled || workspace.ActivePane != PaneId.Primary))
        {
            SetStatusText(EngineCommandUnavailable);
            return;
        }

        if (!move && !workspace.DualPaneEnabled && ActiveProvider is { } remote)
        {
            await remote.UploadSelectedAsync();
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
        // The engine route refreshes its pinned panes on completion.
        if (_engineRoute is not null) return;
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

        var folders = rows.OrderBy(row => row.VectorIndex >= 0 ? row.VectorIndex : place.GetValueOrDefault(row, int.MaxValue))
            .Select(row => row.Path).ToArray();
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

        var folder = workspace.Active.Path;
        var archiveCts = BeginArchiveOperation();
        try
        {
            var review = await DialogHost.RunWithProgressAsync(
                Content.XamlRoot, "Read archive", $"Reading {row.Name}…",
                (_, token) => ArchiveReview.LoadAsync(fileOps, row.Path, token), archiveCts.Token);
            if (!ReferenceEquals(_workspace, workspace) || archiveCts.IsCancellationRequested)
            {
                return;
            }

            var destination = folder;
            if (mode == "ctx-extract-folder")
            {
                destination = PathRules.JoinPath(folder, ArchivePaths.ExtractFolderName(row.Name));
            }
            else if (mode == "ctx-extract-to")
            {
                var picked = await PickFolderAsync(folder);
                if (picked is null
                    || !ReferenceEquals(_workspace, workspace)
                    || archiveCts.IsCancellationRequested)
                {
                    return;
                }

                destination = picked;
            }

            if (review.NeedsReview)
            {
                var viewer = new ArchiveViewerDialog(Content.XamlRoot, review, destination);
                if (await DialogHost.ShowAsync(viewer) != ContentDialogResult.Primary ||
                    !review.CanExtract || archiveCts.IsCancellationRequested || !ReferenceEquals(_workspace, workspace)) return;
            }
            if (EnqueueArchiveTransfer(new ArchiveTransferRequest(
                $"Extracting {row.Name}",
                destination,
                (progress, operationStarted, token) => review.ExtractAsync(
                    fileOps, destination, progress, operationStarted, token),
                [destination])) is not null) return;

            await DialogHost.RunWithProgressAsync(
                Content.XamlRoot,
                "Extract archive",
                $"Extracting {row.Name} to {destination}…",
                (_, token) => review.ExtractAsync(fileOps, destination, new Progress<ProgressUpdate>(), null, token),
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

    private AdvancedRenameDialog? _advancedRenameWindow;

    private async Task PromptAdvancedRenameAsync()
    {
        if (_advancedRenameWindow is { } current)
        {
            current.Activate();
            return;
        }
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        var backend = _backend;
        var selected = ActiveSelectedRows;
        if (workspace is null || fileOps is null || backend is null || selected.Count == 0)
        {
            return;
        }

        var selectedEntries = selected.Select(row => row.Source ?? new FileEntry
        {
            Name = row.Name,
            Path = row.Path,
            IsDir = row.IsDir,
            IsSymlink = row.IsSymlink,
            LinkKind = row.LinkKind,
            Size = row.Size,
            Extension = row.Extension,
        }).ToArray();

        var renameWindow = new AdvancedRenameDialog(
            selectedEntries,
            workspace.Active.Path,
            (path, cancellationToken) => backend.ListDirectoryAsync(path, onChunk: null, cancellationToken), fileOps);

        _advancedRenameWindow = renameWindow;
        try
        {
            if (await renameWindow.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { _advancedRenameWindow = null; }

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
            var previous = await workspace.Undo.CapturePreviousAsync(requests.Select(request => request.Path), utilityCts.Token);
            await Task.Run(() => AdvancedRename.VerifyReviewed(renameWindow.ChangedRows, utilityCts.Token), utilityCts.Token);
            var renamed = await fileOps.BatchRenameAsync(requests, utilityCts.Token);
            await Task.Run(() =>
            {
                workspace.Undo.PushRename(requests.Select(request => request.Path).ToArray(), renamed, fileOps, previous);
            });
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

    private Task UndoLastAsync() => UndoLastAsync(_workspace?.Undo.NextUndo);

    private async Task UndoLastAsync(UndoEntry? expected)
    {
        var workspace = _workspace;
        if (workspace is null || expected is null)
        {
            SetStatusText(_lastTransferReplaced
                ? "Nothing to undo: a transfer that was allowed to replace files is not recorded for Undo"
                : "Nothing to undo");
            return;
        }

        var description = expected.Description;
        var utilityCts = BeginUtilityOperation("UndoLastAsync");
        try
        {
            try
            {
                if (!await Task.Run(() => workspace.Undo.UndoIfCurrentAsync(expected, utilityCts.Token), utilityCts.Token))
                {
                    if (ReferenceEquals(_workspace, workspace))
                        SetStatusText("The selected action is no longer the latest. Nothing was undone.");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                if (ReferenceEquals(_workspace, workspace)) ShowUndoFailure(workspace, expected, exception.Message);
                return;
            }

            if (ReferenceEquals(expected, _undoableTransferEntry)) ClearTransferUndoable();
            if (ReferenceEquals(_workspace, workspace) && !utilityCts.IsCancellationRequested)
            {
                // The step is undone by now: a refresh that fails is reported on its own, not as a failed Undo.
                var undone = string.IsNullOrWhiteSpace(description) ? "Undone" : $"Undid: {description}";
                try
                {
                    await workspace.RefreshAffectedPanesAsync(VisiblePanePaths(workspace), utilityCts.Token);
                    await RefreshReviewSortAsync();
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
            await Task.Run(() => workspace.Undo.RedoAsync(utilityCts.Token), utilityCts.Token);
            if (ReferenceEquals(_workspace, workspace) && !utilityCts.IsCancellationRequested)
            {
                await workspace.RefreshAffectedPanesAsync(VisiblePanePaths(workspace), utilityCts.Token);
                await RefreshReviewSortAsync();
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
}
