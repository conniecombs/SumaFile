using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly ExplorerEngineRoute? _engineRoute;

    private BackendSession CreateBrowserSession() => new()
        { EngineExplorer = _engineRoute is not null, BackgroundBrowser = _engineRoute?.Browser };

    internal static MainWindow OpenEngineExplorer(Guid? fixture = null) => PilotExplorerStartup.Open(fixture);

    internal static MainWindow OpenTransferExplorer(ExplorerEngineRoute engine)
    {
        var window = new MainWindow(engine)
        {
            Title = engine.Browser is null ? "SumaFile · Engine transfer test" : "SumaFile · Background transfers",
        };
        window.Closed += (_, _) =>
        {
            window.ReleaseEngineFolders();
            engine.Dispose();
        };
        return window;
    }

    private Task<TransferRunStatus> CopyWithEngineAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace,
        TransferManagerViewModel manager, string[] sources, string destination, bool move, TransferTarget? chosen, bool fresh) =>
        QueueEngineCopiesAsync(workspace, destination,
            review => engine.EnqueueAsync(manager, sources, destination, move, fresh, chosen, review, CaptureEngineReview(workspace)));

    // A pane can be refreshed or navigate away and back while preflight or
    // a review dialog is pending. Comparing just its path misses both cases.
    private Func<bool> CaptureEngineReview(ExplorerWorkspace workspace)
    {
        static (string, int, int) Stamp(ExplorerPane pane) => (pane.Path, pane.NavigationToken, pane.ContentVersion);
        var from = Stamp(workspace.Primary);
        var to = Stamp(workspace.Secondary);
        var active = workspace.ActivePane;
        var manager = _transfer;
        var clipboard = workspace.Clipboard.Stamp;
        var selection = active == PaneId.Primary ? ActiveSelectedRows.Select(row => row.Path).ToArray() : null;
        return () => !_engineBrowserClosed && ReferenceEquals(workspace, _workspace) &&
            ReferenceEquals(manager, _transfer) && EngineFoldersReady(workspace) && workspace.ActivePane == active &&
            Stamp(workspace.Primary) == from && Stamp(workspace.Secondary) == to &&
            (selection is null ? workspace.Clipboard.Stamp == clipboard :
                selection.SequenceEqual(ActiveSelectedRows.Select(row => row.Path), StringComparer.Ordinal));
    }

    private async Task MoveEngineFilesAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace, bool folderContents = false)
    {
        var rows = ActiveSelectedRows;
        if (_transfer is not { } manager || !CanCopyEngineSelection(workspace, rows, folderContents)) return;
        var sources = rows.Select(row => row.Path).ToArray();
        var destination = workspace.Secondary.Path;
        var captured = CaptureEngineReview(workspace);
        bool Current() => captured() && CanCopyEngineSelection(workspace, ActiveSelectedRows, folderContents);
        async Task<bool> ConfirmAsync(IReadOnlyList<EngineMoveItem> files)
        {
            if (!Current()) throw new InvalidOperationException("The selection changed. Select the files again.");
            var warning = (folderContents ? "This includes hidden and system files. All source folders stay in place. " : "") +
                "Each successful move removes the file from input. No existing file will be replaced. " +
                (files.Count > 1 ? "Files move independently. Some may move even if others fail or are cancelled. " : "") +
                "Once a file starts moving, it cannot be paused or cancelled.";
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = files.Count == 1 ? "Move one file?" : $"Move {files.Count} files?",
                Content = EngineConflictDialog.ReviewContent(warning, files.Select(file => $"From {file.Source}\nTo {file.Destination}")),
                PrimaryButtonText = files.Count == 1 ? "Move file" : $"Move {files.Count} files",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            return await DialogHost.ShowIfFreeAsync(dialog) == ContentDialogResult.Primary;
        }
        if (folderContents) SetStatusText($"Checking {rows[0].Name} and its matching output folders…");
        await QueueEngineCopiesAsync(workspace, destination, _ => folderContents
            ? engine.EnqueueMoveFolderAsync(manager, sources[0], destination, ConfirmAsync, Current)
            : engine.EnqueueMoveAsync(manager, sources, destination, ConfirmAsync, Current), move: true);
    }

    private async Task CreateEngineFolderAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace)
    {
        var rows = ActiveSelectedRows;
        if (!CanCopyEngineSelection(workspace, rows, folderContents: true)) return;
        var current = CaptureEngineReview(workspace);
        var parent = workspace.Secondary.Path;
        var receipt = await engine.CreateFolderAsync(rows[0].Path, parent,
            review => EngineFolderDialog.ConfirmAsync(Content.XamlRoot, review), current);
        if (_engineBrowserClosed || !ReferenceEquals(workspace, _workspace)) return;
        if (receipt is null) { SetStatusText("Folder creation cancelled."); return; }
        await workspace.RefreshAffectedPanesAsync([parent], CancellationToken.None);
        SetStatusText(receipt.Status == "completed" ? $"Created {receipt.Destination}."
            : receipt.Reason == "destinationExists" ? "The output name is in use. Nothing was replaced."
            : $"Check folder operation {receipt.OperationId} in the copy window.");
    }

    private async Task CopyEngineFolderAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace)
    {
        var rows = ActiveSelectedRows;
        if (_transfer is not { } manager || !CanCopyEngineSelection(workspace, rows, folderContents: true)) return;
        var source = rows[0].Path;
        var destination = workspace.Secondary.Path;
        var stillCurrent = CaptureEngineReview(workspace);
        var target = Path.Combine(destination, Path.GetFileName(source));
        if (!LocalCopyScope.IsFolder(engine.Input, source) || !LocalCopyScope.IsFolder(engine.Output, target))
        {
            SetStatusText("Choose ordinary folders within 32 levels of input and output.");
            return;
        }

        var review = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Copy folder contents?",
            Content = $"From input{source[engine.Input.Length..]}\nTo output{target[engine.Output.Length..]}\n\n" +
                "This includes hidden files. All matching folders must already exist. Folder settings stay unchanged.\n\n" +
                $"Copy up to {ExplorerEngineRoute.SelectionLimit} files across up to {ExplorerEngineRoute.FolderLimit} folders. " +
                "Empty branches and links are unsupported. Existing files stay untouched. Only new copies can be undone.",
            PrimaryButtonText = "Copy files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowIfFreeAsync(review) != ContentDialogResult.Primary || _engineBrowserClosed) return;
        if (!stillCurrent() || !CanCopyEngineSelection(workspace, ActiveSelectedRows, folderContents: true))
        {
            SetStatusText("The selection or destination changed. Select the folder again.");
            return;
        }
        SetStatusText($"Checking {rows[0].Name} and its matching output folders…");
        await QueueEngineCopiesAsync(workspace, destination,
            reviewConflicts => engine.EnqueueFolderAsync(manager, source, destination, null, reviewConflicts));
    }

    private delegate Task<TransferOperationViewModel[]> EnqueueReviewedCopies(Func<EngineConflictReview, Task<bool>> review);

    private async Task<TransferRunStatus> QueueEngineCopiesAsync(ExplorerWorkspace workspace, string destination,
        EnqueueReviewedCopies enqueue, bool move = false)
    {
        if (!EngineFoldersReady(workspace)) return TransferRunStatus.NoOp;
        if (destination != workspace.Secondary.Path)
        {
            SetStatusText(EngineCommandUnavailable);
            return TransferRunStatus.NoOp;
        }
        TransferOperationViewModel[] rows;
        var stillCurrent = CaptureEngineReview(workspace);
        var replace = false;
        try
        {
            rows = await enqueue(async review =>
            {
                var accepted = await EngineConflictDialog.ReviewAsync(Content.XamlRoot, review, stillCurrent);
                replace = accepted && review.Replace;
                return accepted;
            });
        }
        catch (Exception) when (_engineBrowserClosed) { return TransferRunStatus.NoOp; }
        catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowMessage(move ? "Engine move" : "Engine copy", $"No files queued. {error.Message}", InfoBarSeverity.Warning);
            return TransferRunStatus.NoOp;
        }

        if (_engineBrowserClosed) return TransferRunStatus.NoOp;
        if (rows.Length == 0)
        {
            SetStatusText(move ? "Move cancelled. No files were queued." : "Copy cancelled. No files were queued.");
            return TransferRunStatus.Cancelled;
        }
        if (rows.Length > 1)
            SetStatusText($"Queued {rows.Length} {(move ? "moves" : "items")}. Keep Explorer open until they start.");
#if SUMAFILE_PILOT_DESKTOP
        if (!_explorerSmoke)
#endif
            ShowTransferProgressWindow(activate: false);
        var outcomes = await Task.WhenAll(rows.Select(row => row.CompletionTask));
        if (_engineBrowserClosed || rows.Any(row => row.EndedByReset) || !ReferenceEquals(_workspace, workspace))
            return TransferRunStatus.NoOp;
        var completed = outcomes.Count(status => status == TransferOperationStatus.Completed);
        if (completed > 0 || move || replace)
        {
            // A lost move reply can still mean the input name disappeared.
            var affected = rows.Select(row => row.Destination).Append(destination);
            if (move)
            {
                var sources = rows.Select(row => row.Sources.Single());
                affected = affected.Concat(sources.Select(source => Path.GetDirectoryName(source)!));
                if (rows.Any(row => row.OperationId is not null &&
                    workspace.Clipboard.SourcePaths.Contains(row.Sources.Single(), StringComparer.OrdinalIgnoreCase)))
                    workspace.Clipboard.Clear();
            }
            try { await workspace.RefreshAffectedPanesAsync(affected.Distinct(StringComparer.OrdinalIgnoreCase), CancellationToken.None); }
            catch (Exception error) { ShowMessage("Refresh the affected folders", error.Message, InfoBarSeverity.Warning); }
        }
        if (completed == rows.Length)
        {
            var label = completed == 1 ? Path.GetFileName(rows[0].Sources[0]) : $"{completed} files";
            SetStatusText(replace ? $"Replaced {label}. The original is retained for Undo in the copy window."
                : move ? $"Moved {label}. Check the copy window for Undo."
                : $"Copied {label}. Undo is available in the copy window.");
            return TransferRunStatus.Completed;
        }
        var failed = outcomes.Count(status => status == TransferOperationStatus.Failed);
        var cancelled = outcomes.Count(status => status == TransferOperationStatus.Cancelled);
        var skipped = outcomes.Count(status => status == TransferOperationStatus.Skipped);
        if (skipped == rows.Length)
        {
            SetStatusText(skipped == 1 ? "Skipped one existing file. Nothing was replaced."
                : $"Skipped {skipped} existing files. Nothing was replaced.");
            return TransferRunStatus.Skipped;
        }
        if (rows.Length == 1 && failed == 1)
            ShowMessage(move ? "Engine move" : "Engine copy", rows[0].ErrorMessage, InfoBarSeverity.Warning);
        else if (move && rows.Length == 1) SetStatusText("Move cancelled before starting.");
        else if (move) SetStatusText($"{completed} moved, {cancelled} cancelled, {failed} failed or unconfirmed. Check Transfers and both folders.");
        else SetStatusText($"{completed} copied, {skipped} skipped, {cancelled} cancelled, {failed} failed or unconfirmed. Check Transfers for details.");
        return failed > 0 ? TransferRunStatus.Failed :
            cancelled > 0 ? TransferRunStatus.Cancelled : TransferRunStatus.Completed;
    }
}
