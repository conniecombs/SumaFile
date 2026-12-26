#if SUMAFILE_PILOT_DESKTOP
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private bool _explorerSmoke;

    // Keep the real browser startup and pane controls, but stay offscreen.
    internal void RunEngineExplorerSmoke()
    {
        _explorerSmoke = true;
        Activated -= OnActivated;
        Closed -= OnClosed;
        AppWindow.Closing -= FinishQueueOnClosing;
        AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        RootGrid.Loaded += CheckEngineExplorer;
        AppWindow.Show(false);
    }

    private async void CheckEngineExplorer(object sender, RoutedEventArgs args)
    {
        RootGrid.Loaded -= CheckEngineExplorer;
        var engine = _engineRoute!;
        var layout = engine.InitialLayout;
        var report = Path.Combine(Path.GetDirectoryName(layout.Primary.Path)!, "explorer-result.json");
        string? failure = null;
        string? operationId = null;
        string[] operationIds = [];
        var denials = 0;
        try
        {
            var observer = Environment.GetEnvironmentVariable("SUMAFILE_EXPLORER_OBSERVER");
            var nonce = observer is null ? null : Guid.ParseExact(observer, "N").ToString("N");
            if (nonce is not null)
                report = Path.Combine(Path.GetDirectoryName(layout.Primary.Path)!, $"explorer-result-{nonce}.json");
            await StartEngineBrowserAsync(engine);
            var workspace = _workspace ?? throw new IOException("No browser workspace.");
            var backend = _backend ?? throw new IOException("No browser session.");
            if (nonce is not null)
            {
                operationId = await ObserveExistingEngineCopyAsync(nonce);
                return;
            }
            RefreshGeneratedThemeResources();
            if (_classicMenu is not null || _pluginIntegration.Manager is not null ||
                PrimaryFileList.AllowDrop || SecondaryDetailsFileList.MarqueeList.CanDragItems ||
                PrimaryPane.BreadcrumbHost.Children.Count != 1 || PrimaryPane.BreadcrumbHost.Children[0] is not TextBlock ||
                SecondaryPane.BreadcrumbHost.Children.Count != 1 || SecondaryPane.BreadcrumbHost.Children[0] is not TextBlock ||
                PrimaryTabHost.Children.Count != 0 || SecondaryTabHost.Children.Count != 0 ||
                PrimaryToolbarPanel.Visibility != Visibility.Collapsed || StatusCenterButton.Visibility != Visibility.Collapsed)
                throw new IOException("An ordinary writer or unreviewed command surface was attached.");
            async Task RejectAsync(Func<Task> execute)
            {
                StatusText.Text = "";
                await execute();
                if (StatusText.Text != EngineCommandUnavailable || _commandDispatcher is not null)
                    throw new IOException("A restricted action reached the ordinary command dispatcher.");
                denials++;
            }
            foreach (var id in new[] { "sync-folders", "workflows", "workflow:probe", "plugin-marketplace",
                "export-file-list", "edit-metadata", "terminal", "new-window", "unfinished-transfers", "settings",
                "move-to-pane", "profile-save", "command-palette", "unregistered" })
                await RejectAsync(() => RunAppCommandAsync(id));
            await RejectAsync(() => RunContextCommandAsync("ctx-paste-as-file", engine.Output));
            await RejectAsync(() => RunKeyboardShortcutAsync("file.delete.permanent"));
            await RejectAsync(() => NavigateEngineFolderAsync(PaneId.Primary, engine.Output));
            await RejectAsync(() => NavigateEngineFolderAsync(PaneId.Secondary, Path.Combine(engine.Output, "..")));
            if (workspace.Primary.Path != engine.Input || workspace.Secondary.Path != engine.Output)
                throw new IOException("Explorer left the staged roots.");

            var input = Path.Combine(engine.Input, "source");
            var output = Path.Combine(engine.Output, "target");
            var source = Path.Combine(input, "explorer-smoke.bin");
            var selection = Environment.GetEnvironmentVariable("SUMAFILE_EXPLORER_SELECTION_TEST");
            var folderCopy = selection is "folder" or "folder-skip";
            var move = selection is "move" or "move-many" or "move-partial";
            var cancelSecond = selection == "move-partial";
            var expected = selection is "one" or "skip-all" or "move" ? 1 : 2;
            var conflict = selection is "skip" or "skip-all" or "folder-skip"
                ? Path.Combine(folderCopy ? Path.Combine(output, "source") : output, Path.GetFileName(source))
                : null;
            SelectRow(PaneId.Primary, input);
            if (move)
            {
                await RunAppCommandAsync(EngineMoveCommand);
                if (_transfer!.Operations.Count != 0) throw new IOException("Move accepted a folder.");
            }
            if (folderCopy)
            {
                await RunAppCommandAsync("copy");
                await RunAppCommandAsync("copy-to-pane");
                if (workspace.Clipboard.HasItems || _transfer!.Operations.Count != 0)
                    throw new IOException("An ordinary file command accepted a folder.");
            }
            else
            {
                await RunKeyboardShortcutAsync("file.open");
                if (workspace.Primary.Path != input) throw new IOException("Could not enter the input subfolder.");
                SelectRow(PaneId.Primary, source);
                if (expected > 1) SelectAllActiveFileList();
                await RunAppCommandAsync("copy");
                if (workspace.Clipboard.IsSystemSynced || workspace.Clipboard.SourcePaths.Length != expected ||
                    !workspace.Clipboard.SourcePaths.Contains(source))
                    throw new IOException("Copy did not keep the selected source private to Explorer.");
            }
            workspace.ActivatePane(PaneId.Secondary);
            SelectRow(PaneId.Secondary, output);
            await OpenSelectedFile(PaneId.Secondary);
            if (workspace.Secondary.Path != output) throw new IOException("Could not enter the output subfolder.");
            if (folderCopy)
            {
                await RunAppCommandAsync(EngineFolderCommand);
                if (_transfer!.Operations.Count != 0) throw new IOException("Treated an output folder as a source.");
                workspace.ActivatePane(PaneId.Primary);
                SelectRow(PaneId.Primary, input);
            }
            if (move)
            {
                await RunAppCommandAsync(EngineMoveCommand);
                if (_transfer!.Operations.Count != 0) throw new IOException("Move accepted an output selection.");
                workspace.ActivatePane(PaneId.Primary);
                SelectRow(PaneId.Primary, source);
                if (expected > 1) SelectAllActiveFileList();
            }
            workspace.Secondary.RefreshError = "simulated stale listing";
            if (move) await RunAppCommandAsync(EngineMoveCommand);
            else if (folderCopy) await RunAppCommandAsync(EngineFolderCommand);
            else await RunKeyboardShortcutAsync("file.paste");
            if (_transfer!.Operations.Count != 0) throw new IOException("Accepted a copy into an unverified folder.");
            workspace.Secondary.RefreshError = null;
            if (move)
            {
                if (ClassicMenuHost.Child is not ScrollViewer { Content: StackPanel toolbar } ||
                    !toolbar.Children.OfType<Button>().Any(button => Equals(button.Content, "Move to other pane")))
                    throw new IOException("The explicit move command is missing.");
                var paths = ActiveSelectedRows.Select(row => $"From {row.Path}\nTo {Path.Combine(output, Path.GetFileName(row.Path))}").ToArray();
                if (paths.Length != expected) throw new IOException("The move selection was incomplete.");
                foreach (var (confirm, stale) in new[] { (false, false), (true, true), (true, false) })
                {
                    // Hold a local slot to exercise cancellation before the
                    // second independent move can be sent to the real engine.
                    var hold = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                    TransferOperationViewModel? blocker = null;
                    if (cancelSecond && confirm && !stale)
                    {
                        _transfer.MaxConcurrentTransfers = 1;
                        blocker = _transfer.EnqueueEngineCopy(Path.Combine(input, "slot"), output, (_, _) => hold.Task);
                    }
                    var request = RunAppCommandAsync(EngineMoveCommand);
                    await AnswerEngineDialogAsync(request, confirm, null, stale, paths);
                    if (blocker is not null)
                    {
                        var deadline = Environment.TickCount64 + 10000;
                        while (_transfer.QueuedCount != expected && !request.IsCompleted && Environment.TickCount64 < deadline)
                            await Task.Delay(25);
                        var second = _transfer.Operations.Single(row => row.Move && row.Sources.Single() != source);
                        _transfer.Cancel(second);
                        hold.SetResult(TransferOperationStatus.Completed);
                        await blocker.CompletionTask;
                        if (!_transfer.Remove(blocker) || second.Status != TransferOperationStatus.Cancelled ||
                            second.OperationId is not null)
                            throw new IOException("Could not withdraw a queued move.");
                    }
                    await request.WaitAsync(TimeSpan.FromSeconds(20));
                    if ((!confirm || stale) && (_transfer.Operations.Count != 0 || !File.Exists(source)))
                        throw new IOException("Move submitted without current consent.");
                }
                var summary = cancelSecond ? "1 moved, 1 cancelled, 0 failed" :
                    expected == 1 ? "Moved explorer-smoke.bin" : "Moved 2 files";
                if (workspace.Clipboard.HasItems || !StatusText.Text.Contains(summary) ||
                    workspace.Primary.Entries.Any(entry => entry.Path == source) ||
                    !workspace.Secondary.Entries.Any(entry => entry.Name == Path.GetFileName(source)))
                    throw new IOException($"Move left stale panes, clipboard contents or status. {StatusText.Text}");
                workspace.ActivatePane(PaneId.Secondary);
            }
            else if (folderCopy || conflict is not null)
            {
                await ExerciseEngineReviewAsync(folderCopy, conflict, confirm: false);
                if (_transfer.Operations.Count != 0) throw new IOException("Cancelling the review submitted a copy.");
                if (selection == "skip")
                {
                    await ExerciseEngineReviewAsync(false, conflict, confirm: true, invalidate: true);
                    if (_transfer.Operations.Count != 0) throw new IOException("A stale review submitted a copy.");
                }
                await ExerciseEngineReviewAsync(folderCopy, conflict, confirm: true);
                if (conflict is not null && (StatusText.Text.Contains("Undo") ||
                    !StatusText.Text.Contains(expected == 1 ? "Skipped one existing file" : "1 copied, 1 skipped")))
                    throw new IOException($"Incorrect skip summary. {StatusText.Text}");
                workspace.ActivatePane(PaneId.Secondary);
            }
            else if (selection == "pane")
            {
                workspace.ActivatePane(PaneId.Primary);
                SelectAllActiveFileList();
                await RunAppCommandAsync("copy-to-pane");
                workspace.ActivatePane(PaneId.Secondary);
            }
            else await RunKeyboardShortcutAsync("file.paste");
            if (_transfer.Operations.Count != expected) throw new IOException($"Expected {expected} copies. {StatusText.Text}");
            foreach (var row in _transfer.Operations)
            {
                if (cancelSecond && row.Status == TransferOperationStatus.Cancelled) continue;
                var skipped = conflict is not null && row.Sources.Single() == source;
                if (!row.EngineCopy || row.Move != move || row.CanRetry || row.CanChangeOptions ||
                    row.Status != (skipped ? TransferOperationStatus.Skipped : TransferOperationStatus.Completed) ||
                    !Guid.TryParseExact(row.OperationId, "N", out _))
                    throw new IOException($"Explorer copy returned {row.Status}. {row.ErrorMessage}");
            }
            operationIds = _transfer.Operations.Select(row => row.OperationId).OfType<string>().ToArray();
            operationId = _transfer.Operations.Single(row => row.Sources.Single() == source).OperationId;
            await RunAppCommandAsync("go-up");
            if (workspace.Secondary.Path != engine.Output) throw new IOException("Could not return to output.");

            // Explicit replacement must retain the restricted browser role.
            await backend.ReconnectAsync();
            var client = backend.Client ?? throw new IOException("No browser service.");
            var listing = await client.ListDirectoryAsync(layout.Primary.Path);
            if (listing.Entries.Single().Name != "source")
                throw new IOException("Cannot browse the input folder.");
            try
            {
                await client.CreateDirectoryAsync(layout.Secondary.Path, "forbidden");
                throw new IOException("The browser service accepted a file mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            try
            {
                await client.InvokeAsync(Protocol.CreateDirectoryMethod, new { path = layout.Secondary.Path, name = "raw" });
                throw new IOException("The browser service accepted a raw mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            if ((await client.ListDirectoryAsync(layout.Secondary.Path)).Entries.Count() != 2)
                throw new IOException("Unexpected write through the browser service.");
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            try { await CleanupSessionAsync(saveWorkspace: false, unwatchDirectory: false); }
            catch (Exception error) { failure ??= error.ToString(); }
            using var file = File.Open(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new { operationId, operationIds, failure, denials });
            file.Flush(true);
            Close();
        }
    }

    private async Task ExerciseEngineReviewAsync(bool folderCopy, string? conflict, bool confirm, bool invalidate = false)
    {
        if (folderCopy && (ClassicMenuHost.Child is not ScrollViewer { Content: StackPanel toolbar } ||
            !toolbar.Children.OfType<Button>().Any(button => Equals(button.Content, "Copy folder contents"))))
            throw new IOException("The folder command is missing from the restricted toolbar.");
        var request = folderCopy ? RunAppCommandAsync(EngineFolderCommand) : RunKeyboardShortcutAsync("file.paste");
        if (folderCopy) await AnswerEngineDialogAsync(request, conflict is not null || confirm, null, false);
        if (conflict is not null) await AnswerEngineDialogAsync(request, confirm, conflict, invalidate);
        await request.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private async Task AnswerEngineDialogAsync(Task request, bool confirm, string? conflict, bool invalidate, string[]? movePaths = null)
    {
        var buttonName = confirm ? "PrimaryButton" : "CloseButton";
        var timeout = Environment.TickCount64 + 10000;
        while (Environment.TickCount64 < timeout && !request.IsCompleted)
        {
            var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot)
                .Select(popup => popup.Child).OfType<ContentDialog>().FirstOrDefault(item =>
                    item.IsLoaded && (conflict is null && movePaths is null ? item.Content is string : item.Content is StackPanel));
            if (dialog is not null && FindButton(dialog) is { IsEnabled: true } button)
            {
                if (dialog.DefaultButton != ContentDialogButton.Close) throw new IOException("Review must default to Cancel.");
                if (conflict is not null)
                {
                    if (dialog.Content is not StackPanel panel ||
                        panel.Children.OfType<ScrollViewer>().Single().Content is not TextBlock paths || paths.Text != conflict)
                        throw new IOException("The review did not identify the exact occupied path.");
                }
                else if (movePaths is not null)
                {
                    if (dialog.PrimaryButtonText != (movePaths.Length == 1 ? "Move file" : $"Move {movePaths.Length} files") ||
                        dialog.Content is not StackPanel movePanel ||
                        movePanel.Children.OfType<ScrollViewer>().Single().Content is not TextBlock listed ||
                        listed.Text != string.Join("\n\n", movePaths) ||
                        movePanel.Children.OfType<TextBlock>().Single().Text is not { } warning ||
                        movePaths.Length > 1 && !warning.Contains("Some may move even if others fail") ||
                        !warning.Contains("removes the file from input") || !warning.Contains("No existing file will be replaced"))
                        throw new IOException("The move dialog omitted its exact paths or removal warning.");
                }
                else if (dialog.Content is not string text || !text.Contains("hidden files") ||
                    !text.Contains(@"input\source") || !text.Contains(@"output\target\source"))
                    throw new IOException("The review omitted the selected folders or the hidden file warning.");
                if (invalidate) _workspace!.Secondary.BumpContentVersion();
                var peer = new ButtonAutomationPeer(button);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                return;
            }
            await Task.Delay(25);
        }
        if (request.IsCompleted) await request;
        throw new IOException($"The copy review did not open. {StatusText.Text}");

        Button? FindButton(DependencyObject root)
        {
            if (root is Button child && child.Name == buttonName &&
                VisualTreeHelper.GetParent(child) is Grid { Name: "CommandSpace" }) return child;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (FindButton(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
            return null;
        }
    }

    private async Task<string> ObserveExistingEngineCopyAsync(string nonce)
    {
        var expected = Guid.ParseExact(Environment.GetEnvironmentVariable("SUMAFILE_EXPLORER_OPERATION")!, "N").ToString("N");
        var manager = _transfer ?? throw new IOException("No transfer queue.");
        var observed = manager.Operations.Single();
        if (!observed.EngineCopy || observed.OperationId != expected || observed.Status != TransferOperationStatus.Running ||
            observed.CompletionTask.IsCompleted || observed.CanCancel || observed.CanPause ||
            observed.CanRetry || observed.CanChangeOptions)
            throw new IOException("The restored transfer does not match the live, engine-owned copy.");

        // The harness kills the first window at this point and resumes the
        // original runner only after a fresh process has restored its row.
        using var ready = EventWaitHandle.OpenExisting(@"Local\SumaFile.ExplorerReady." + nonce);
        ready.Set();
        var result = await observed.CompletionTask.WaitAsync(TimeSpan.FromSeconds(40));
        if (result != TransferOperationStatus.Completed || observed.Status != result || observed.OperationId != expected ||
            !ReferenceEquals(manager.Operations.Single(), observed) || observed.CanRetry)
            throw new IOException($"The restored copy returned {result}. {observed.ErrorMessage}");
        return expected;
    }
}
#endif
