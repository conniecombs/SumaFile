#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private sealed record QueuedSmokeTransfer(TransferOperationViewModel Row, Task<TransferOperationStatus?> Waiting,
        string Source, string Target);

    private async Task<List<QueuedSmokeTransfer>> SmokeQueueBeforeDisconnectAsync()
    {
        var queue = _transfers.Transfer!;
        var root = Directory.CreateDirectory(Path.Combine(UiSmokeRoot()!, "retry-after-restart")).FullName;
        var pending = new List<QueuedSmokeTransfer>();
        var resolve = queue.DriveResolver;
        var hold = new TaskCompletionSource<TransferDrive[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // Hold each new row before the drive lookup can start it. The normal
            // restart below must leave these jobs available for explicit review.
            queue.DriveResolver = (_, _, _) => hold.Task;
            foreach (var name in new[] { "resume", "move", "copy" })
            {
                var source = Path.Combine(root, name + ".txt");
                var destination = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                var target = Path.Combine(destination, name + " (2).txt");
                await File.WriteAllTextAsync(source, name);
                var waiting = _transfers.TransferWithConflictAsync([source], destination, name == "move",
                    [new TransferItemRequest { Source = source, Destination = target }]);
                var row = queue.Operations.Single(op => op.Destination == destination);
                queue.SetPaused(row, true);
                row.PolicyOverride = new TransferPolicy { VerifyContents = true };
                pending.Add(new(row, waiting, source, target));
            }
        }
        finally
        {
            queue.DriveResolver = resolve;
            hold.SetResult([]);
        }
        await SmokeWaitAsync(() => !_transfers.SavingQueue, "saving the held transfers before disconnect");
        SmokeAssert(pending.All(job => job.Row.IsPaused && job.Row.Status == TransferOperationStatus.Queued),
            "A held transfer started before the disconnect.");
        return pending;
    }

    private async Task SmokeRetryAfterDisconnectAsync(List<QueuedSmokeTransfer> pending)
    {
        var queue = _transfers.Transfer!;
        foreach (var test in pending.AsEnumerable().Reverse())
        {
            var row = test.Row;
            SmokeAssert(await test.Waiting.WaitAsync(TimeSpan.FromSeconds(10)) == TransferOperationStatus.Failed
                && row.CanRetry && !File.Exists(test.Target), "A waiting row did not stop for the restart.");
            var saved = row.SavedRetry ?? throw new InvalidOperationException("Retry lost the saved transfer.");
            if (test == pending[^1])
            {
                var view = _transfers.TransferProgressWindow!.Content;
                Button? Retry() => SmokeDescendants<Button>(view).FirstOrDefault(button =>
                    ReferenceEquals(button.Tag, row) && AutomationProperties.GetName(button) == row.RetryLabel);
                await SmokeWaitAsync(() => Retry()?.IsEnabled == true, "Retry on the interrupted row");
                SmokeInvoke(Retry()!);
            }
            else if (row.Move)
            {
                _transfers.OnTransferRetryRequested(row);
                _transfers.OnTransferRetryRequested(row);
            }
            else
                await _transfers.ResumeSavedTransferAsync(saved.Id, reviewed: saved);

            await SmokeWaitAsync(() => !queue.Operations.Contains(row), "replacement of the interrupted row");
            _transfers.OnTransferRetryRequested(row); // A stale click after either recovery route.
            var replacement = queue.Operations.Single(op => op.Destination == row.Destination);
            await SmokeWaitAsync(() => replacement.IsTerminal && !replacement.RetryPending, "completion of the saved retry");
            SmokeAssert(replacement.Status == TransferOperationStatus.Completed && replacement.PolicyOverride?.VerifiesContents == true
                && Directory.GetFiles(row.Destination).Single() == test.Target
                && await File.ReadAllTextAsync(test.Target) == Path.GetFileNameWithoutExtension(test.Source)
                && File.Exists(test.Source) != row.Move, "Retry changed the target, contents, operation or policy.");
            SmokeAssert(!_transfers.SavedTransfers.Available().Any(job => job.Id == saved.Id || job.Destination == row.Destination),
                "A completed retry is still offered in Unfinished transfers.");
        }
    }

    private async Task SmokeRestartQueueAsync(string root, List<object> results)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "destination")).FullName;
        var album = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
        var queued = Directory.CreateDirectory(Path.Combine(root, "queued")).FullName;
        var video = Path.Combine(source, "clip.bin");
        var notes = Path.Combine(source, "notes.txt");
        var manuscript = Path.Combine(source, "book.txt");
        var heldTarget = Directory.CreateDirectory(Path.Combine(root, "held")).FullName;
        var movedBook = Path.Combine(heldTarget, "book.txt");
        var photos = Enumerable.Range(1, 266).Select(i => Path.Combine(album, $"p{i}.txt")).ToArray();
        var service = _session.Workspace!.FileOps!;
        if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_QUEUE") == "start")
        {
            var data = new byte[16 * 1024 * 1024];
            Random.Shared.NextBytes(data);
            await File.WriteAllBytesAsync(video, data);
            await File.WriteAllTextAsync(notes, "source");
            await File.WriteAllTextAsync(manuscript, "draft");
            foreach (var file in photos) await File.WriteAllTextAsync(file, Path.GetFileName(file));
            var defaults = await TransferPolicyStore.LoadAsync(service);
            await TransferPolicyStore.SaveAsync(service, defaults with { BandwidthMib = 4, BufferSizeKib = 64 });
            _ = _transfers.TransferWithConflictAsync([video, notes], destination, false);
            await SmokeWaitAsync(() => _transfers.Transfer!.Operations.Any(o => o.CanPause && o.ProgressPercent is > 0 and < 100),
                "the first copy making progress");
            var row = _transfers.Transfer!.Operations.First();
            await _transfers.Transfer.TogglePauseAsync(row, service.PauseOperationAsync, service.ResumeOperationAsync);
            await SmokeWaitAsync(() => row.IsPaused, "copy paused");
            var block = new TaskCompletionSource<TransferDrive[]>();
            _transfers.Transfer.DriveResolver = (_, _, _) => block.Task;
            _ = _transfers.TransferWithConflictAsync(photos, queued, false);
            await SmokeWaitAsync(() => _transfers.Transfer.QueuedCount > 0, "second item in queue");
            _ = _transfers.TransferWithConflictAsync([manuscript], heldTarget, true);
            await SmokeWaitAsync(() => _transfers.Transfer.QueuedCount == 2, "queued move");
            var hold = _transfers.Transfer.Operations.Single(op => op.Destination == heldTarget);
            await _transfers.Transfer.TogglePauseAsync(hold, service.PauseOperationAsync, service.ResumeOperationAsync);
            await SmokeWaitAsync(() => hold.IsPaused && !_transfers.SavingQueue, "saved hold before drive lookup");
            SmokeAssert(_transfers.Transfer.HeldCount == 1 && !File.Exists(movedBook), "Held move ran before consent.");
            await Task.Delay(650);
            SmokeAssert(_transfers.SavedTransfers.Available().Count == 0, "A live entry appeared for recovery.");
            await TransferPolicyStore.SaveAsync(service, defaults);
            await SmokeCaptureAsync((Microsoft.UI.Xaml.FrameworkElement)_transfers.TransferProgressWindow!.Content, Path.Combine(root, "queue-active.png"));
            results.Add(new { scenario = "queue-before-close", paused = row.IsPaused, queued = _transfers.Transfer.QueuedCount,
                held = _transfers.Transfer.HeldCount, row.ProgressPercent });
            service.StopTransfersOnClose();
            _transfers.Transfer.Reset();
            return;
        }
        var saved = await Task.Run(_transfers.SavedTransfers.Available);
        SmokeAssert(saved.Count == 3, $"Expected three queue entries after restart. Found {saved.Count}.");
        var paused = saved.Single(j => j.State == SavedTransferState.Paused);
        var waiting = saved.Single(j => j.State == SavedTransferState.Queued);
        var heldMove = saved.Single(j => j.State == SavedTransferState.Held);
        SmokeAssert(!heldMove.Started && heldMove.Move && File.Exists(manuscript) && !File.Exists(movedBook),
            "A held move was treated as an interrupted transfer.");
        SmokeAssert(waiting.Count == 266 && paused.Count == 2, "Source counts changed.");
        var recovery = await service.RecoverInterruptedTransfersAsync(CancellationToken.None);
        var continuations = InterruptedTransfersText.Continuations(recovery);
        foreach (var part in continuations)
            SmokeAssert(_transfers.SavedTransfers.Match(part, saved) == paused.Id, "Duplicate continuation after recovery.");
        var pausedTarget = Path.Combine(destination, Path.GetFileName(video));
        SmokeAssert(!File.Exists(pausedTarget) && Directory.GetFiles(queued).Length == 0, "Transfers resumed without consent.");
        await _tools.ShowHomeAsync();
        var view = (HomeView)_tools.HomeSurface.Content;
        var target = SmokeDescendants<Button>(view).Single(button =>
            AutomationProperties.GetName(button).Contains(waiting.Label, StringComparison.Ordinal));
        SmokeInvoke(target);
        var dialog = (SavedTransfersDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Unfinished transfers");
        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "first page of saved transfer");
        SmokeAssert(dialog.Chosen?.Id == waiting.Id, "Home selected a different transfer from the job requested.");
        var jobs = (ListView)dialog.FindName("Jobs");
        var paths = (ListView)dialog.FindName("Paths");
        var full = (CheckBox)dialog.FindName("FullPaths");
        var next = (Button)dialog.FindName("Next");
        var previous = (Button)dialog.FindName("Previous");
        await Task.Delay(250);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "queue-review.png"));
        var before = _window.AppWindow.Size;
        var scale = _window.Content.XamlRoot.RasterizationScale;
        try
        {
            _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(690 * scale), (int)(570 * scale)));
            await SmokeWaitAsync(() => ((Grid)dialog.FindName("Body")).ActualWidth < 590, "compact queue review");
            for (var page = 1; page < 6; page++)
            {
                SmokeInvoke(next);
                var first = photos[page * 50];
                await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && paths.Items.Count > 0 &&
                    ((SavedTransferPath)paths.Items[0]).Source == first, "queue page " + (page + 1));
            }
            var row = (SavedTransferPath)paths.Items[0];
            SmokeAssert(paths.Items.Count == 16 && previous.IsEnabled && !next.IsEnabled
                && row.SourceLabel.EndsWith(@"photos\p251.txt") && row.TargetLabel.EndsWith(@"queued\p251.txt"),
                $"The last page lost a filename or the differing folder. {row.SourceLabel} → {row.TargetLabel}");
            await Task.Delay(400);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "queue-compact.png"));
            full.IsChecked = true;
            await SmokeWaitAsync(() => ((SavedTransferPath)paths.Items[0]).Full, "selectable paths");
            row = (SavedTransferPath)paths.Items[0];
            SmokeAssert(row.SourceLabel == photos[250] && row.TargetLabel == Path.Combine(queued, "p251.txt"),
                "Full paths lost the exact source or destination");
            await Task.Delay(350);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "queue-full.png"));
            SmokeInvoke(previous);
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && paths.Items.Count == 50 &&
                ((SavedTransferPath)paths.Items[0]).SourceLabel == photos[200], "previous page with complete paths");
            var jump = (TextBox)dialog.FindName("PageNumber");
            var go = (Button)dialog.FindName("Go");
            jump.Text = "7";
            SmokeInvoke(go);
            SmokeAssert(jump.Text == "5", "The queue accepted an out-of-range page.");
            jump.Text = "2";
            SmokeInvoke(go);
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && paths.Items.Count == 50 &&
                ((SavedTransferPath)paths.Items[0]).Source == photos[50], "jump to the second queue page");
            jobs.SelectedItem = saved.Single(job => job.Id == heldMove.Id);
            jobs.SelectedItem = saved.Single(job => job.Id == paused.Id);
            jobs.SelectedItem = saved.Single(job => job.Id == heldMove.Id);
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && paths.Items.Count == 1, "the paused move");
            SmokeAssert(((SavedTransferPath)paths.Items[0]).SourceLabel == manuscript &&
                ((TextBlock)dialog.FindName("Hint")).Text.Contains("removes the source"), "The move warning was missing.");
            results.Add(new { scenario = "queue-path-review", pages = 6, last = 16, pageJump = true, fromHome = true, fullPaths = true });
        }
        finally
        {
            dialog.Hide();
            _window.AppWindow.Resize(before);
        }
        await SmokeWaitAsync(() => !DialogHost.IsDialogOpen, "closed queue review");
        await _transfers.ResumeSavedTransferAsync(waiting.Id);
        SmokeAssert(Directory.GetFiles(queued).Length == photos.Length &&
            photos.All(f => File.ReadAllText(Path.Combine(queued, Path.GetFileName(f))) == Path.GetFileName(f)),
            "Resume missed part of the large selection.");
        await SmokeTransferResultsAsync(root, queued, photos.Length, results);
        SmokeAssert(!File.Exists(movedBook), "Resuming a different job ran a held move.");
        await _transfers.ResumeSavedTransferAsync(heldMove.Id);
        SmokeAssert(!File.Exists(manuscript) && await File.ReadAllTextAsync(movedBook) == "draft", "Held move did not resume.");
        var moved = _transfers.Transfer!.Operations.Single(row => row.Destination == heldTarget);
        SmokeAssert(moved.CanReviewResults && moved.Evidence is { } receipt
            && (await receipt.Review(true).FindAsync()).Rows.Single().Path == movedBook, "The move report lost its destination.");
        var changed = Path.Combine(destination, Path.GetFileName(notes));
        await File.WriteAllTextAsync(changed, "created after the app closed");
        var resume = _transfers.ResumeSavedTransferAsync(paused.Id);
        var conflict = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy conflict");
        SmokeAssert(((RadioButtons)conflict.FindName("ChoiceButtons")).SelectedIndex == 1, "Replace was selected on resume.");
        SmokeInvoke(SmokeDescendants<Button>(conflict).First(b => b.Name == "PrimaryButton"));
        await resume;
        var originalBytes = await File.ReadAllBytesAsync(video);
        SmokeAssert((await File.ReadAllBytesAsync(pausedTarget)).SequenceEqual(originalBytes),
            "The resumed copy did not match the source.");
        SmokeAssert(await File.ReadAllTextAsync(changed) == "created after the app closed"
            && _transfers.SavedTransfers.Available().Count == 0, "Resume overwrote the replacement or retained a completed job.");
        results.Add(new { scenario = "restart-queue", selection = photos.Length, resumed = 3, heldMove = true, collision = "preserved" });
    }
}
#endif
