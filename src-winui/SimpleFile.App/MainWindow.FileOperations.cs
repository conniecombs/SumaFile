using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    // One shared timer: a transfer still running after this delay brings the Transfers window up.
    private static readonly TimeSpan TransferWindowRevealDelay = TimeSpan.FromSeconds(3);
    private DispatcherQueueTimer? _transferRevealTimer;

    private ListView ActiveFileList
        => _workspace?.ActivePane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;

    private string[]? SelectedPaths
    {
        get
        {
            var rows = ActiveSelectedRows;
            return rows.Count == 0 ? null : rows.Select(row => row.Path).ToArray();
        }
    }

    private async Task PromptAndCreateFile(PaneId pane)
    {
        await _fileOperationDialogs.PromptAndCreateFileAsync(pane);
    }

    private async Task PromptAndCreateShortcut(PaneId pane)
    {
        await _fileOperationDialogs.PromptAndCreateShortcutAsync(pane);
    }

    // Create link: the one selected item, if any, is the target.
    private async Task PromptAndCreateLink()
    {
        if (_workspace is null)
        {
            return;
        }

        await _fileOperationDialogs.PromptAndCreateLinkAsync(_workspace.ActivePane, ActiveSelectedRow?.Path);
    }

    // Row-menu "Create shortcut": the selected item becomes the target and the name is suggested from it.
    private async Task PromptAndCreateShortcutForSelection()
    {
        if (_workspace is null || ActiveSelectedRow is not { } row)
        {
            return;
        }

        await _fileOperationDialogs.PromptAndCreateShortcutAsync(_workspace.ActivePane, row.Path);
    }

    private async Task CreateNewItem(PaneId pane, NewItemTemplate template)
    {
        await _fileOperationDialogs.CreateNewItemFromTemplateAsync(pane, template);
    }

    private async Task RunNewItemCommandAsync(string id, PaneId pane)
    {
        if (NewItemTemplate.Find(id) is not { } template)
        {
            return;
        }

        if (ReferenceEquals(template, NewItemTemplate.EmptyFile))
        {
            await PromptAndCreateFile(pane);
            return;
        }

        if (template.IsShortcut)
        {
            await PromptAndCreateShortcut(pane);
            return;
        }

        await CreateNewItem(pane, template);
    }

    private async Task PromptAndRename()
    {
        // Details view renames in place; other views (or no editable row) use the dialog.
        if (TryBeginInlineRename())
        {
            return;
        }

        await _fileOperationDialogs.PromptAndRenameAsync();
    }

    private async Task TrashSelected()
    {
        await _fileOperationDialogs.TrashSelectedAsync();
    }

    private async Task DeleteSelected()
    {
        await _fileOperationDialogs.DeleteSelectedAsync();
    }

    private async Task CopyToClipboard()
    {
        var paths = SelectedPaths;
        if (paths is not null && paths.Length > 0)
        {
            // Which are folders, for Paste as: known now from the rows, without asking the disk later.
            _workspace?.Clipboard.SetCopy(paths, folders: ActiveSelectedRows.Select(row => row.IsDir).ToArray());
            _workspace?.RememberClipboard();
            var stamp = _workspace?.Clipboard.Stamp ?? "";
            var exported = await TrySetWindowsFileClipboardAsync(
                paths,
                ClipboardOperation.Copy,
                stamp,
                () => StillOnClipboard(stamp));
            if (!StillOnClipboard(stamp))
            {
                // Something else was copied or cut meanwhile: this one is over.
                return;
            }

            if (!exported)
            {
                _workspace?.Clipboard.MarkLocalOnly();
            }

            SetStatusText(exported
                ? $"Copied {paths.Length} item(s)"
                : $"Copied {paths.Length} item(s) in SumaFile");
            RefreshView();
        }
    }

    private async Task CutToClipboard()
    {
        var paths = SelectedPaths;
        if (paths is not null && paths.Length > 0)
        {
            _workspace?.Clipboard.SetCut(paths);
            _workspace?.RememberClipboard();
            var stamp = _workspace?.Clipboard.Stamp ?? "";
            var exported = await TrySetWindowsFileClipboardAsync(
                paths,
                ClipboardOperation.Cut,
                stamp,
                () => StillOnClipboard(stamp));
            if (!StillOnClipboard(stamp))
            {
                // Something else was copied or cut meanwhile: this one is over.
                return;
            }

            if (!exported)
            {
                _workspace?.Clipboard.MarkLocalOnly();
            }

            SetStatusText(exported
                ? $"Cut {paths.Length} item(s)"
                : $"Cut {paths.Length} item(s) in SumaFile");
            RefreshView();
        }
    }

    /// <summary>True while what was copied or cut under <paramref name="stamp"/> is still what SumaFile holds.</summary>
    private bool StillOnClipboard(string stamp) =>
        string.Equals(_workspace?.Clipboard.Stamp ?? "", stamp, StringComparison.Ordinal);

    private async Task PasteFromClipboard(string? destinationOverride = null)
    {
        if (_workspace is null) return;

        // Where the paste goes is the folder that was active when it was asked for. Reading the Windows
        // clipboard takes a moment, and a pane switched or navigated meanwhile must not redirect the paste.
        var destination = destinationOverride ?? _workspace.Active.Path;
        var clipboard = _workspace.Clipboard;
        clipboard.ReconcileWith(await TryReadWindowsClipboardStampAsync());
        var stamp = clipboard.Stamp;
        var payload = clipboard.HasItems
            ? new ClipboardTransferPayload(clipboard.Operation, clipboard.SourcePaths, IsInternal: true)
            : await TryReadWindowsFileClipboardAsync();
        if (payload is null || payload.SourcePaths.Length == 0)
        {
            SetStatusText("Clipboard does not contain files");
            return;
        }

        if (!DropDestination.IsValidDrop(payload.SourcePaths, destination, move: payload.Operation == ClipboardOperation.Cut))
        {
            SetStatusText("Cannot paste into that location");
            return;
        }

        var outcome = await TransferWithConflictAsync(
            payload.SourcePaths,
            destination,
            payload.Operation == ClipboardOperation.Cut);
        // Not when something else was copied or cut while the move ran: that is what the clipboard holds now.
        if (payload.IsInternal
            && payload.Operation == ClipboardOperation.Cut
            && outcome == TransferRunStatus.Completed
            && clipboard.Stamp == stamp)
        {
            clipboard.Clear();
            RefreshView();
        }
    }

    /// <summary>
    /// Paste as: a link of <paramref name="kind"/> (<c>hard</c>, <c>symbolic</c>, <c>junction</c>) to each copied item,
    /// named after it, in <paramref name="destinationOverride"/> or the current folder. A taken name goes to the conflict
    /// prompt with Skip and Keep both; items the kind does not fit, and links the file service refuses, are listed
    /// after. The clipboard is left as it is.
    /// </summary>
    private async Task PasteAsLinksFromClipboard(string kind, string? destinationOverride = null)
    {
        if (_workspace is null) return;

        var destination = destinationOverride ?? _workspace.Active.Path;
        var clipboard = _workspace.Clipboard;
        clipboard.ReconcileWith(await TryReadWindowsClipboardStampAsync());
        var payload = clipboard.HasItems
            ? new ClipboardTransferPayload(clipboard.Operation, clipboard.SourcePaths, IsInternal: true)
            : await TryReadWindowsFileClipboardAsync();
        if (payload is null || payload.SourcePaths.Length == 0)
        {
            SetStatusText("Clipboard does not contain files");
            return;
        }

        if (payload.Operation == ClipboardOperation.Cut)
        {
            SetStatusText("Paste as needs copied items, not cut ones");
            return;
        }

        var folders = payload.IsInternal ? clipboard.SourceIsFolder : null;
        var planned = LinkPaste.Plan(kind, payload.SourcePaths, folders, destination, NativePath.ExistsNoFollow);
        var notMade = planned
            .Where(link => link.Refusal is not null)
            .Select(link => $"{PathRules.Basename(link.Request.Target)}: {link.Refusal}")
            .ToList();
        var requests = new List<LinkRequest>();
        var session = new TransferConflictSession();
        var taken = new HashSet<string>(planned.Select(link => link.Request.LinkPath), StringComparer.OrdinalIgnoreCase);
        foreach (var link in planned.Where(link => link.Refusal is null))
        {
            if (!link.NameTaken)
            {
                requests.Add(link.Request);
                continue;
            }

            var name = PathRules.Basename(link.Request.LinkPath);
            var action = await PromptConflictActionAsync(
                destination,
                [name],
                move: false,
                [link.Request.Target],
                session,
                CancellationToken.None,
                existingConflictPath: link.Request.LinkPath,
                allowReplace: false,
                incomingConflictPath: link.Request.Target,
                links: true);
            if (action is null)
            {
                SetStatusText("Paste as stopped");
                return;
            }

            if (action != TransferConflictActions.KeepBoth)
            {
                continue;
            }

            var other = TransferConflictComparisonLoader.NextName(
                name,
                candidate => NativePath.ExistsNoFollow($@"{destination.TrimEnd('\\')}\{candidate}")
                    || taken.Contains($@"{destination.TrimEnd('\\')}\{candidate}"));
            var otherPath = $@"{destination.TrimEnd('\\')}\{other}";
            taken.Add(otherPath);
            requests.Add(link.Request with { LinkPath = otherPath });
        }

        if (requests.Count > 0)
        {
            var outcome = await _workspace.CreateLinksAsync(PaneForDestination(destination) ?? _workspace.ActivePane, requests);
            notMade.AddRange(outcome.NotMade.Select(link => $"{PathRules.Basename(link.Request.LinkPath)}: {link.Message}"));
        }

        if (notMade.Count > 0)
        {
            await ShowLinksNotMadeAsync(notMade);
        }
    }

    private async Task ShowLinksNotMadeAsync(IReadOnlyList<string> notMade)
    {
        var dialog = new ContentDialog
        {
            Title = notMade.Count == 1 ? "1 link was not made" : $"{notMade.Count} links were not made",
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock { Text = string.Join("\n", notMade), TextWrapping = TextWrapping.Wrap },
            },
            CloseButtonText = "Close",
            XamlRoot = Content.XamlRoot,
        };
        await DialogHost.ShowAsync(dialog);
    }

    /// <summary>
    /// Shows the Transfers window. It is brought to the front only when the user asks for it
    /// (Status Center, the Transfers command) or when a job is still running after a few
    /// seconds; auto-created windows stay unactivated so background starts, retries and
    /// dequeues never steal focus or cover a conflict prompt on the main window.
    /// </summary>
    private void ShowTransferProgressWindow(bool activate = true)
    {
        if (_transfer is null)
        {
            return;
        }

        var window = EnsureTransferProgressWindow(out _);
        window.Start(_transfer, _workspace?.FileOps);
        if (activate)
        {
            window.Activate();
        }
    }

    private void StartTransferProgress(TransferOperationViewModel operation, string operationId)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => StartTransferProgress(operation, operationId));
            return;
        }

        operation.SetOperationId(operationId);
        ShowTransferProgressWindow(activate: false);
        ScheduleTransferWindowReveal(operation);
    }

    private void ScheduleTransferWindowReveal(TransferOperationViewModel operation)
    {
        if (_transferRevealTimer is null)
        {
            _transferRevealTimer = DispatcherQueue.CreateTimer();
            _transferRevealTimer.Interval = TransferWindowRevealDelay;
            _transferRevealTimer.IsRepeating = false;
            _transferRevealTimer.Tick += OnTransferRevealTimerTick;
        }

        if (!_transferRevealTimer.IsRunning)
        {
            _transferRevealTimer.Start();
        }

        // A job that finishes first cancels the reveal (unless another one is still running).
        _ = operation.CompletionTask.ContinueWith(
            _ => DispatcherQueue.TryEnqueue(CancelTransferWindowRevealIfIdle),
            TaskScheduler.Default);
    }

    private void OnTransferRevealTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!HasRunningTransfer())
        {
            return;
        }

        if (DialogHost.IsDialogOpen)
        {
            // A conflict or retry prompt is waiting on the main window; revealing the Transfers
            // window now would cover it. Try again after another delay.
            sender.Start();
            return;
        }

        ShowTransferProgressWindow(activate: true);
    }

    private void CancelTransferWindowRevealIfIdle()
    {
        if (_transferRevealTimer is { IsRunning: true } timer && !HasRunningTransfer())
        {
            timer.Stop();
        }
    }

    private bool HasRunningTransfer() =>
        _transfer?.Operations.Any(operation => operation.Status == TransferOperationStatus.Running) == true;

    private void OnTransferProgress(TransferOperationViewModel operation, ProgressUpdate update)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnTransferProgress(operation, update));
            return;
        }

        operation.ApplyProgress(update);
    }

    private void CompleteTransferProgress(
        bool move,
        int itemCount,
        string? destination = null,
        int skipped = 0,
        bool undoable = false,
        int skippedChildren = 0)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => CompleteTransferProgress(move, itemCount, destination, skipped, undoable, skippedChildren));
            return;
        }

        var receipt = TransferProgressFormatter.CompletionReceipt(move, itemCount, destination, skipped);
        if (skippedChildren > 0)
            receipt += $" ({skippedChildren} nested {(skippedChildren == 1 ? "item" : "items")} skipped)";
        SetStatusText(receipt);
        if (undoable)
        {
            ShowUndoReceipt(move ? "Move" : "Copy", receipt);
        }
    }

    private void OnFileProgressCancelRequested(TransferOperationViewModel operation)
    {
        _transfer?.Cancel(operation);
        SetStatusText($"Cancelling {operation.Title.ToLowerInvariant()}");
    }

    /// <summary>
    /// A row's Pause button: the file service pauses the task or lets it go on, and the row follows its answer.
    /// </summary>
    private async void OnTransferPauseRequested(TransferOperationViewModel operation)
    {
        if (_transfer is null || _workspace?.FileOps is not { } fileOps)
        {
            return;
        }

        var resuming = operation.IsPaused;
        try
        {
            await _transfer.TogglePauseAsync(operation, fileOps.PauseOperationAsync, fileOps.ResumeOperationAsync);
            if (operation.IsPaused != resuming)
            {
                SetStatusText($"{(operation.IsPaused ? "Paused" : "Resumed")} {operation.Title.ToLowerInvariant()}");
            }
        }
        catch (Exception error) when (error is IpcException or IOException or InvalidOperationException or OperationCanceledException)
        {
            ShowMessage(
                resuming ? "Could not resume the transfer" : "Could not pause the transfer",
                error.Message,
                InfoBarSeverity.Warning);
        }
    }

    private void OnTransferClearCompletedRequested()
    {
        _transfer?.ClearCompleted();
    }

    /// <summary>
    /// A row's Remove button. With the row gone nothing offers the large files its task kept to be continued,
    /// so they are deleted: the button's name says so.
    /// </summary>
    private void OnTransferRemoveRequested(TransferOperationViewModel operation)
    {
        if (_transfer?.Remove(operation, out var kept) == true)
        {
            _ = DiscardKeptFilesAsync(kept);
        }
    }

    /// <summary>
    /// A row's Retry button: what is left of its task is started as a new task, through the queue. The files
    /// the task kept go on where they stopped, the files that failed are tried again, and the selected items
    /// that were never started are started. A task that knows of nothing that is left starts over its
    /// selection, where the file service recognizes what is at the destination already.
    /// </summary>
    private void OnTransferRetryRequested(TransferOperationViewModel operation)
    {
        if (_transfer is null || !operation.CanRetry)
        {
            return;
        }

        var items = TransferKeptFiles.RetryItems(operation, operation.LeftFailed, operation.LeftPending);
        var kept = operation.KeptFiles.ToArray();
        // The row goes and its kept files stay: the new row has them from its first moment.
        _transfer.Remove(operation);
        SetStatusText($"Retrying {operation.Title.ToLowerInvariant()}");
        _ = TransferWithConflictAsync(
            items is null ? operation.Sources : items.Select(item => item.Source).ToArray(),
            operation.Destination,
            operation.Move,
            items,
            kept);
    }

    /// <summary>
    /// Deletes the large files that were kept to be continued for these destinations, and says how many went.
    /// A file service that cannot be asked leaves them: they are offered at the next start, and cleaned up
    /// after seven days.
    /// </summary>
    private async Task DiscardKeptFilesAsync(IReadOnlyList<string> destinations)
    {
        if (destinations.Count == 0 || _workspace?.FileOps is not { } fileOps)
        {
            return;
        }

        try
        {
            var discarded = await fileOps.DiscardKeptFilesAsync(destinations, CancellationToken.None);
            if (discarded.Files > 0)
            {
                SetStatusText(
                    $"{(discarded.Files == 1 ? "1 kept file" : $"{discarded.Files:N0} kept files")} deleted "
                    + $"({TransferProgressFormatter.FormatBytes(discarded.Bytes)})");
            }
        }
        catch (Exception error) when (error is IpcException or IOException or InvalidOperationException or OperationCanceledException)
        {
            SetStatusText(error.Message);
        }
    }

    private void OnTransferWindowCloseRequested()
    {
        CloseTransferProgressWindow();
    }

    private TransferProgressWindow EnsureTransferProgressWindow(out bool created)
    {
        created = false;
        if (_transferProgressWindow is { IsClosed: false } existing)
        {
            return existing;
        }

        created = true;

        var window = new TransferProgressWindow();
        window.CancelRequested += OnFileProgressCancelRequested;
        window.PauseRequested += OnTransferPauseRequested;
        window.ClearCompletedRequested += OnTransferClearCompletedRequested;
        window.RemoveRequested += OnTransferRemoveRequested;
        window.RetryRequested += OnTransferRetryRequested;
        window.CloseRequested += OnTransferWindowCloseRequested;
        window.Closed += OnTransferProgressWindowClosed;
        _transferProgressWindow = window;
        return window;
    }

    private void OnTransferProgressWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is TransferProgressWindow window)
        {
            window.CancelRequested -= OnFileProgressCancelRequested;
            window.PauseRequested -= OnTransferPauseRequested;
            window.RemoveRequested -= OnTransferRemoveRequested;
            window.RetryRequested -= OnTransferRetryRequested;
            window.ClearCompletedRequested -= OnTransferClearCompletedRequested;
            window.CloseRequested -= OnTransferWindowCloseRequested;
            window.Closed -= OnTransferProgressWindowClosed;
        }

        if (ReferenceEquals(_transferProgressWindow, sender))
        {
            _transferProgressWindow = null;
        }
    }

    private void CloseTransferProgressWindow()
    {
        var window = _transferProgressWindow;
        if (window is null)
        {
            return;
        }

        window.CancelRequested -= OnFileProgressCancelRequested;
        window.PauseRequested -= OnTransferPauseRequested;
        window.RemoveRequested -= OnTransferRemoveRequested;
        window.RetryRequested -= OnTransferRetryRequested;
        window.ClearCompletedRequested -= OnTransferClearCompletedRequested;
        window.CloseRequested -= OnTransferWindowCloseRequested;
        window.Closed -= OnTransferProgressWindowClosed;
        _transferProgressWindow = null;
        if (!window.IsClosed)
        {
            window.Close();
        }
    }

    private async void OnPrimaryNewItemRequested(object? sender, string id) =>
        await RunUiActionAsync("New", () => RunNewItemCommandAsync(id, ActiveUiPane));

    private FileRow[] GetSelectedEntries() => ActiveSelectedRows.ToArray();
    private void RefreshView() => SyncFromWorkspace();

    private async void OnSettingsClicked(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Settings", ShowSettingsAsync);

    private Task ShowSettingsAsync() => _fileOperationDialogs.ShowSettingsAsync();

    private async Task ViewSelectedArchiveAsync()
    {
        await _fileOperationDialogs.ViewSelectedArchiveAsync();
    }

    private async Task CreateArchiveAsync()
    {
        await _fileOperationDialogs.CreateArchiveAsync();
    }

    private async Task ShowDuplicateCheckerAsync()
    {
        await _fileOperationDialogs.ShowDuplicateCheckerAsync();
    }

    private async Task ShowDiskCleanupAsync()
    {
        await _fileOperationDialogs.ShowDiskCleanupAsync();
    }

    private async Task SetColorLabelAsync()
    {
        await _fileOperationDialogs.SetColorLabelAsync();
    }

    private async Task OpenTerminalInActivePathAsync()
    {
        if (_workspace?.FileOps == null) return;
        try
        {
            await _workspace.FileOps.OpenTerminalAsync(_workspace.Active.Path);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowMessage("Terminal", exception.Message, InfoBarSeverity.Error);
        }
    }
}
