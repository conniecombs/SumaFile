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
        Task<bool> ConfirmAsync(IReadOnlyList<EngineMoveItem> files)
        {
            if (!Current()) throw new InvalidOperationException("The selection changed. Select the files again.");
            return EngineMoveDialog.ConfirmAsync(Content.XamlRoot, files, folderContents);
        }
        if (folderContents) SetStatusText($"Checking {rows[0].Name} and its matching output folders…");
        var folders = folderContents && engine.Browser is not null ? ReviewFolders(workspace, move: true) : null;
        await QueueEngineCopiesAsync(workspace, destination, _ => folderContents
            ? engine.EnqueueMoveFolderAsync(manager, sources[0], destination, ConfirmAsync, Current, folders)
            : engine.EnqueueMoveAsync(manager, sources, destination, ConfirmAsync, Current), move: true, folders: folders);
    }

    private EngineFolderRequest ReviewFolders(ExplorerWorkspace workspace, bool move) =>
        new(plan => EngineFolderDialog.ConfirmTreeAsync(Content.XamlRoot, plan, move), new Progress<int>(count =>
        {
            if (!_engineBrowserClosed && ReferenceEquals(workspace, _workspace))
                SetStatusText($"Created {count} matching folders…");
        }));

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

        EngineFolderRequest? folders = null;
        if (engine.Browser is not null) folders = ReviewFolders(workspace, move: false);
        else if (!await EngineFolderDialog.ConfirmFilesAsync(Content.XamlRoot, engine, source, target)) return;
        if (_engineBrowserClosed) return;
        if (!stillCurrent() || !CanCopyEngineSelection(workspace, ActiveSelectedRows, folderContents: true))
        {
            SetStatusText("The selection or destination changed. Select the folder again.");
            return;
        }
        SetStatusText($"Checking {rows[0].Name} and its matching output folders…");
        await QueueEngineCopiesAsync(workspace, destination,
            reviewConflicts => engine.EnqueueFolderAsync(manager, source, destination, null, reviewConflicts,
                folders, stillCurrent), folders: folders);
    }

    private delegate Task<TransferOperationViewModel[]> EnqueueReviewedCopies(Func<EngineConflictReview, Task<bool>> review);

    private async Task<TransferRunStatus> QueueEngineCopiesAsync(ExplorerWorkspace workspace, string destination,
        EnqueueReviewedCopies enqueue, bool move = false, EngineFolderRequest? folders = null)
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

        finally
        {
            if (folders is { Created: > 0 } && !_engineBrowserClosed && ReferenceEquals(_workspace, workspace))
                await workspace.RefreshAffectedPanesAsync([destination], CancellationToken.None);
        }
        if (_engineBrowserClosed) return TransferRunStatus.NoOp;
        if (rows.Length == 0 && folders is { Created: > 0 })
        {
            SetStatusText($"Created {folders.Created} matching folders.");
            return TransferRunStatus.Completed;
        }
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
        var result = EngineTransferResult.Summarize(outcomes, rows[0].Sources[0], move, replace);
        if (result.AnyCompleted || move || replace)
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
        if (rows.Length == 1 && result.Status == TransferOperationStatus.Failed)
            ShowMessage(move ? "Engine move" : "Engine copy", rows[0].ErrorMessage, InfoBarSeverity.Warning);
        else SetStatusText(result.Message);
        return TransferStatusToRunStatus(result.Status);
    }
}
