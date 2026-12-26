using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly ExplorerEngineRoute? _engineRoute;

    private BackendSession CreateBrowserSession() => new() { EngineExplorer = _engineRoute is not null };

    internal static MainWindow OpenEngineExplorer(Guid? fixture = null)
    {
        var desktop = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var stage = Path.GetDirectoryName(desktop) ?? throw new InvalidDataException();
        if (Path.GetFileName(desktop) != "desktop" || Environment.ProcessPath != Path.Combine(desktop, "SumaFile.exe") ||
            stage != Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT") ||
            Environment.GetEnvironmentVariable("SUMAFILE_COPY_PILOT_ID") is not null || !StartedWithoutPlugins)
            throw new InvalidDataException("The staged desktop and a live engine are required.");

        var workspace = fixture is { } probe ? Path.Combine(stage, $"smoke-{probe:N}") : Path.Combine(stage, "workspace");
        var engine = new ExplorerEngineRoute(stage, Path.Combine(workspace, "profile"));
        IDisposable? shellPin = null;
        FileStream? database = null;
        try
        {
            // The general service gets a new profile, separate from both the
            // engine's queue and the user's normal settings and workspaces.
            var instance = Guid.NewGuid().ToString("N");
            var shell = Directory.CreateDirectory(Path.Combine(fixture is null ? stage : workspace, "explorer-" + instance)).FullName;
            shellPin = FileRevision.HoldCopyFolder(shell);
            var metadata = Path.Combine(shell, "metadata.db");
            database = File.Open(metadata, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            var identity = FileRevision.ReadIdentity(database);
            if (identity.Length == 0) throw new IOException("Cannot identify the Explorer database.");
            // Retain both handles across service reconnects. SQLite may change
            // the contents and timestamps, but neither name can be replaced.
            Environment.SetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_BINDING",
                LocalCopyScope.Identity(metadata) + ":" + identity);
            Environment.SetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_SESSION", instance);
            Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", shell);
            Environment.SetEnvironmentVariable("SIMPLEFILE_METADATA_DB", metadata);
            Environment.SetEnvironmentVariable("SIMPLEFILE_SERVICE_PATH", Path.Combine(stage, ServiceLocator.ExecutableName));
            var window = new MainWindow(engine) { Title = "SumaFile · Engine copy test" };
            window.Closed += (_, _) =>
            {
                window.ReleaseEngineFolders();
                database.Dispose();
                shellPin.Dispose();
                engine.Dispose();
            };
            return window;
        }
        catch { database?.Dispose(); shellPin?.Dispose(); engine.Dispose(); throw; }
    }

    private Task<TransferRunStatus> CopyWithEngineAsync(ExplorerEngineRoute engine, ExplorerWorkspace workspace,
        TransferManagerViewModel manager, string[] sources, string destination, bool move, TransferTarget? chosen, bool fresh) =>
        QueueEngineCopiesAsync(workspace, destination,
            review => engine.EnqueueAsync(manager, sources, destination, move, fresh, chosen, review));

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

    private async Task<bool> ReviewEngineConflictsAsync(EngineConflictReview review, Func<bool> stillCurrent)
    {
        void CheckPanes()
        {
            if (!stillCurrent())
                throw new InvalidOperationException("A pane or selection changed. Check both folders and try again.");
        }

        CheckPanes();
        var content = new StackPanel { Spacing = 12 };
        var remaining = review.NewFiles switch
        {
            0 => "No new files will be copied.",
            1 => "The other file will be copied separately.",
            var count => $"The other {count} files will be copied independently.",
        };
        content.Children.Add(new TextBlock
        {
            Text = $"Only the files listed below will be skipped. Existing files stay untouched. {remaining} " +
                "Skipped files have no Undo.",
            TextWrapping = TextWrapping.Wrap,
        });
        var paths = new TextBlock
        {
            Text = string.Join("\n\n", review.Existing),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 210,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = paths,
        });
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = review.Existing.Count == 1 ? "Skip this existing file?" : $"Skip {review.Existing.Count} existing files?",
            Content = content,
            PrimaryButtonText = review.NewFiles == 0 ? "Skip existing" : "Skip and copy others",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        var answer = await DialogHost.ShowIfFreeAsync(dialog);
        CheckPanes();
        return answer == ContentDialogResult.Primary;
    }

    private delegate Task<TransferOperationViewModel[]> EnqueueReviewedCopies(Func<EngineConflictReview, Task<bool>> review);

    private async Task<TransferRunStatus> QueueEngineCopiesAsync(ExplorerWorkspace workspace, string destination,
        EnqueueReviewedCopies enqueue)
    {
        if (!EngineFoldersReady(workspace)) return TransferRunStatus.NoOp;
        if (destination != workspace.Secondary.Path)
        {
            SetStatusText(EngineCommandUnavailable);
            return TransferRunStatus.NoOp;
        }
        TransferOperationViewModel[] rows;
        var stillCurrent = CaptureEngineReview(workspace);
        try { rows = await enqueue(review => ReviewEngineConflictsAsync(review, stillCurrent)); }
        catch (Exception) when (_engineBrowserClosed) { return TransferRunStatus.NoOp; }
        catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowMessage("Engine copy", $"No files queued. {error.Message}", InfoBarSeverity.Warning);
            return TransferRunStatus.NoOp;
        }

        if (_engineBrowserClosed) return TransferRunStatus.NoOp;
        if (rows.Length == 0)
        {
            SetStatusText("Copy cancelled. No files were queued.");
            return TransferRunStatus.Cancelled;
        }
        if (rows.Length > 1)
            SetStatusText($"Queued {rows.Length} items. Keep Explorer open until they start.");
#if SUMAFILE_PILOT_DESKTOP
        if (!_explorerSmoke)
#endif
            ShowTransferProgressWindow(activate: false);
        var outcomes = await Task.WhenAll(rows.Select(row => row.CompletionTask));
        if (_engineBrowserClosed || rows.Any(row => row.EndedByReset) || !ReferenceEquals(_workspace, workspace))
            return TransferRunStatus.NoOp;
        var completed = outcomes.Count(status => status == TransferOperationStatus.Completed);
        if (completed > 0)
        {
            // The user may already be browsing one of the populated subfolders.
            var affected = rows.Select(row => row.Destination).Append(destination).Distinct(StringComparer.OrdinalIgnoreCase);
            try { await workspace.RefreshAffectedPanesAsync(affected, CancellationToken.None); }
            catch (Exception error) { ShowMessage("Refresh the output folder", error.Message, InfoBarSeverity.Warning); }
        }
        if (completed == rows.Length)
        {
            var label = completed == 1 ? Path.GetFileName(rows[0].Sources[0]) : $"{completed} files";
            SetStatusText($"Copied {label}. Undo is available in the copy window.");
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
        if (rows.Length == 1 && failed == 1) ShowMessage("Engine copy", rows[0].ErrorMessage, InfoBarSeverity.Warning);
        else SetStatusText($"{completed} copied, {skipped} skipped, {cancelled} cancelled, {failed} failed or unconfirmed. Check Transfers for details.");
        return failed > 0 ? TransferRunStatus.Failed :
            cancelled > 0 ? TransferRunStatus.Cancelled : TransferRunStatus.Completed;
    }
}
