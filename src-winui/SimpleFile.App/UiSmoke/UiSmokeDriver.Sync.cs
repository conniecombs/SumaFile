#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSyncFoldersAsync(string root, List<object> results)
    {
        var service = _session.Workspace!.FileOps!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "sync-" + Guid.NewGuid().ToString("N"), "Photo library")).FullName;
        var left = Directory.CreateDirectory(Path.Combine(folder, "Studio")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(folder, "Backup")).FullName;
        var pair = new SyncPair { Name = "Photo archive", Left = left, Right = right, VerifyCopies = true };
        foreach (var file in new[] { "Cover.jpg", "Catalog.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(left, file), "left");
            await File.WriteAllTextAsync(Path.Combine(right, file), "right copy");
        }
        Directory.CreateDirectory(Path.Combine(left, "Trip"));
        await File.WriteAllTextAsync(Path.Combine(left, "Trip", "Photo.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(right, "Only here.txt"), "two");
        var dialog = new SyncDialog(_window.Content.XamlRoot, service, pair, _files.PickFolderAsync);
        var asking = DialogHost.ShowAsync(dialog);
        await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Sync folders");
        T Field<T>(string name) where T : class => (T)dialog.FindName(name);
        Button Primary() => SmokeDescendants<Button>(dialog).First(button => button.Name == "PrimaryButton");
        await SmokeWaitAsync(() => Field<TextBox>("PairName").Text == pair.Name && dialog.IsPrimaryButtonEnabled, "sync form");
        await Task.Delay(180);
        Field<ComboBox>("Comparison").SelectedIndex = 1;
        await Task.Delay(100);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-form.png"));
        SmokeInvoke(Primary());
        await SmokeWaitAsync(() => Field<ListView>("Rows").Items.Count == 5, "sync review rows");
        await Task.Delay(220);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-review.png"));
        var leftCaption = Field<TextBlock>("LeftRoot");
        var rightCaption = Field<TextBlock>("RightRoot");
        SmokeAssert(leftCaption.Text.EndsWith("Studio", StringComparison.Ordinal)
            && rightCaption.Text.EndsWith("Backup", StringComparison.Ordinal)
            && !leftCaption.IsTextTrimmed && !rightCaption.IsTextTrimmed
            && AutomationProperties.GetName(Field<Button>("RightSide")).EndsWith(right, StringComparison.Ordinal),
            $"Preview roots were unclear. Left {leftCaption.ActualWidth} '{leftCaption.Text}', right {rightCaption.ActualWidth} '{rightCaption.Text}'.");
        var list = Field<ListView>("Rows");
        list.SelectedItem = list.Items.OfType<SyncRow>().First(row => row.Action == SyncAction.Conflict);
        SmokeAssert(!dialog.IsPrimaryButtonEnabled, "The sync could run with unresolved conflicts.");
        SmokeInvoke(Field<Button>("CompareFiles"));
        await SmokeWaitAsync(() => Field<ContentControl>("Difference").Content is FileComparisonView, "sync file comparison");
        var comparison = (FileComparisonView)Field<ContentControl>("Difference").Content;
        var lines = (ListView)comparison.FindName("Lines");
        SmokeAssert(lines.SelectedItem is ComparisonLine { Left: "left", Right: "right copy", Changed: true },
            "A changed line needs both sides.");
        await Task.Delay(160);
        SmokeAssert(((TextBlock)comparison.FindName("LeftPath")).Text.Contains("Studio")
            && ((TextBlock)comparison.FindName("RightPath")).Text.Contains("Backup"),
            "Both comparison paths must show the distinguishing folders.");
        await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-compare.png"));
        SmokeInvoke(SmokeDescendants<Button>(dialog).First(button => button.Name == "SecondaryButton"));
        await SmokeWaitAsync(() => Field<ContentControl>("Difference").Content is null, "back to review");
        SmokeAssert(list.SelectedItem is SyncRow { Action: SyncAction.Conflict } && !dialog.IsPrimaryButtonEnabled,
            "Inspecting a conflict must preserve the decision.");
        results.Add(new { scenario = "sync-compare-contents" });
        Field<CheckBox>("AllRemaining").IsChecked = true;
        SmokeInvoke(Field<Button>("UseBoth"));
        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "all conflicts resolved");
        SmokeInvoke(Primary());
        await asking;
        using var accepted = dialog.Accepted ?? throw new InvalidOperationException("The sync plan was dropped.");
        SmokeAssert(accepted.Pair.CompareContents && accepted.Summary.HashedFiles == 6, "Content comparison was lost.");
        var report = await accepted.RunAsync(service, dialog.Approval);
        SmokeAssert(report.Failed == 0 && report.Completed == 5, report.Summary + " " + string.Join(" ", report.Problems.Select(p => p.Error)));
        SmokeAssert(File.ReadAllText(Path.Combine(right, "Trip", "Photo.txt")) == "one"
            && File.ReadAllText(Path.Combine(left, "Only here.txt")) == "two", "One direction did not copy.");
        SmokeAssert(Directory.GetFiles(right, "*conflict*").Length == 2 && Directory.GetFiles(left, "*conflict*").Length == 2,
            "Keep both did not preserve both names.");
        results.Add(new { scenario = "sync-verified-both-ways", accepted.Summary.HashedFiles, report.Completed, report.Failed, report.Bytes });
        await SmokeSyncResultsAsync(root, service, results);
        await SmokeOverlappingSyncAsync(root, service, results);
        await SmokeRetryKeepBothAsync(service, pair, results);
        await SmokeLateConflictAsync(root, service, pair, results);
        await SmokeSyncRecoveryAsync(root, service, pair, results);
        await SmokeLockedReplacementAsync(service, pair, results);
    }

    private static async Task SmokeLockedReplacementAsync(FileOperationService service, SyncPair pair, List<object> results)
    {
        // Both roots were just created under the marked smoke folder. Test an
        // approved replacement without sending anything to the user's bin.
        const string name = "Locked proof.jpg";
        var source = Path.Combine(pair.Left, name);
        var destination = Path.Combine(pair.Right, name);
        await File.WriteAllTextAsync(source, "new proof");
        await File.WriteAllTextAsync(destination, "original proof");
        var mirror = pair with
        {
            Id = Guid.NewGuid(), Mode = SyncMode.MirrorToRight, Permanent = true, Selection = [name],
        };
        var approval = new SyncApproval(AllowPermanent: true);
        using (var first = await SyncPlan.PreviewAsync(mirror, oneOff: true))
        using (File.OpenRead(destination))
        {
            var result = await first.RunAsync(service, approval);
            SmokeAssert(result.Failed == 1 && result.Completed == 0
                && File.ReadAllText(destination) == "original proof", "A locked destination was displaced.");
        }
        using var retry = await SyncPlan.PreviewAsync(mirror, oneOff: true);
        var done = await retry.RunAsync(service, approval);
        SmokeAssert(done is { Completed: 1, Failed: 0, Versioned: 0, Recycled: 0 }
            && File.ReadAllText(destination) == "new proof" && File.ReadAllText(source) == "new proof"
            && !Directory.EnumerateFiles(pair.Right, ".sumafile-sync-*").Any(),
            $"Replacement did not finish after releasing the lock. {done.Summary} {string.Join(" ", done.Problems.Select(p => p.Error))}");
        results.Add(new { scenario = "sync-locked-replacement", done.Completed, done.Bytes });
    }

    private async Task SmokeLateConflictAsync(string root, FileOperationService service, SyncPair pair, List<object> results)
    {
        var changing = pair with { Id = Guid.NewGuid(), Selection = ["Later.txt"], Name = "Shared notes" };
        var left = Path.Combine(pair.Left, "Later.txt");
        var right = Path.Combine(pair.Right, "Later.txt");
        await File.WriteAllTextAsync(left, "initial");
        using var plan = await SyncPlan.PreviewAsync(changing, oneOff: true);
        await File.WriteAllTextAsync(left, "updated here");
        await File.WriteAllTextAsync(right, "created on the right");
        var running = plan.RunAsync(service, new(AllowEmpty: true), _transfers.CreateSyncControl(plan.Pair));
        var prompt = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Sync conflict");
        var choices = (RadioButtons)prompt.FindName("ChoiceButtons");
        SmokeAssert(choices.Items.Count == 4 && choices.SelectedIndex == 1, "A new conflict did not default to Skip.");
        await Task.Delay(170);
        await SmokeCaptureAsync(prompt, Path.Combine(root, "sync-live-conflict.png"));
        choices.SelectedIndex = 2;
        SmokeInvoke(SmokeDescendants<Button>(prompt).First(button => button.Name == "PrimaryButton"));
        var report = await running;
        SmokeAssert(report.Failed == 0 && report.Completed == 1 && File.ReadAllText(right) == "updated here" &&
            new[] { pair.Left, pair.Right }.All(folder => File.ReadAllText(Directory.GetFiles(folder, "Later (conflict *").Single()) == "created on the right"),
            "A conflict appearing after preview lost one of the edits.");
        results.Add(new { scenario = "sync-live-conflict", report.Completed, report.Failed, report.Bytes });
    }

    private async Task SmokeSyncRecoveryAsync(string root, FileOperationService service, SyncPair pair, List<object> results)
    {
        // Retiring an empty folder always uses a local version and leaves the
        // Windows Recycle Bin alone, including on fixed-disk CI workers.
        var original = Directory.CreateDirectory(Path.Combine(pair.Right, "Old proofs")).FullName;
        var mirror = pair with
        {
            Id = Guid.NewGuid(), Name = "Retired proofs " + Guid.NewGuid().ToString("N")[..4],
            Mode = SyncMode.MirrorToRight, Selection = ["Trip", "Old proofs"],
        };
        using (var plan = await SyncPlan.PreviewAsync(mirror))
        {
            SmokeAssert(plan.Summary.Actions == 1 && plan.Summary.DeleteRight == 1, "The selection mirror touched other items.");
            var report = await plan.RunAsync(service, new(AllowManyDeletions: true));
            SmokeAssert(report.Versioned == 1 && !Directory.Exists(original), "A deleted folder was not kept in versions.");
        }
        var showing = _tools.ShowOperationHistoryAsync();
        var history = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Operation history");
        SmokeDescendants<TextBox>(history).First(t => t.PlaceholderText.Contains("Search files")).Text = mirror.Name;
        var matches = SmokeDescendants<ListView>(history).First(l => l.Items.OfType<OperationHistoryRow>().Any());
        await SmokeWaitAsync(() => matches.Items.Count == 1 && history.IsPrimaryButtonEnabled &&
            history.PrimaryButtonText.StartsWith("Recover versions", StringComparison.Ordinal), "recorded one-off sync");
        await Task.Delay(300);
        await SmokeCaptureAsync(history, Path.Combine(root, "history-sync.png"));
        SmokeInvoke(SmokeDescendants<Button>(history).First(button => button.Name == "PrimaryButton"));
        var restore = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Recover versions");
        var list = (ListView)restore.FindName("VersionList");
        await SmokeWaitAsync(() => list.Items.Count == 1 && list.IsEnabled, "recoverable folder");
        list.SelectedIndex = 0;
        await SmokeWaitAsync(() => restore.IsPrimaryButtonEnabled, "restore button");
        var filter = (TextBox)restore.FindName("Filter");
        var openFolder = (Button)restore.FindName("OpenVersionFolder");
        filter.Text = "not part of this run";
        await SmokeWaitWithinAsync(() => Task.FromResult(!list.IsEnabled && !restore.IsPrimaryButtonEnabled && !openFolder.IsEnabled),
            TimeSpan.FromSeconds(2), () => "Version actions must be disabled while filtering.");
        await SmokeWaitAsync(() => list.IsEnabled && list.Items.Count == 0, "filtered versions");
        SmokeAssert(!restore.IsPrimaryButtonEnabled && !openFolder.IsEnabled, "A hidden version could be restored.");
        filter.Text = "";
        await SmokeWaitAsync(() => list.IsEnabled && list.Items.Count == 1, "clearing the version filter");
        list.SelectedIndex = 0;
        await SmokeWaitAsync(() => restore.IsPrimaryButtonEnabled && openFolder.IsEnabled, "new version selection");
        var selectedVersion = (SyncVersion)list.SelectedItem;
        var selectedRun = selectedVersion.Stored.Split('\\')[0];
        await Task.Delay(320);
        await SmokeCaptureAsync(restore, Path.Combine(root, "sync-recovery.png"));
        var workspace = _session.Workspace!;
        var previous = workspace.Active.Path;
        SmokeInvoke(openFolder);
        await showing;
        var expected = Path.Combine(pair.Right, SyncPaths.Versions, selectedRun);
        SmokeAssert(PathRules.PathsEqual(workspace.Active.Path, expected), "Version folder opened outside the selected run.");
        await workspace.NavigatePaneAsync(workspace.ActivePane, previous);
        var retry = new SyncDialog(_window.Content.XamlRoot, service, mirror, _files.PickFolderAsync, recoverRun: selectedRun);
        showing = DialogHost.ShowAsync(retry);
        restore = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Recover versions");
        list = (ListView)restore.FindName("VersionList");
        await SmokeWaitAsync(() => list.Items.Count == 1 && list.IsEnabled, "reopening versions");
        list.SelectedIndex = 0;
        await SmokeWaitAsync(() => restore.IsPrimaryButtonEnabled, "final selection");
        SmokeInvoke(SmokeDescendants<Button>(restore).First(b => b.Name == "PrimaryButton"));
        await SmokeWaitAsync(() => list.Items.Count == 0 && Directory.Exists(original), "restored folder");
        restore.Hide();
        await showing;
        results.Add(new { scenario = "sync-history-restore", passed = true });
    }

    private async Task SmokeSaveReviewedPairAsync(string root, List<object> results)
    {
        var service = _session.Workspace!.FileOps!;
        var left = Directory.CreateDirectory(Path.Combine(root, "Review", "Studio")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(root, "Review", "Backup")).FullName;
        var pair = new SyncPair { Name = "Photographs", Left = left, Right = right, Mode = SyncMode.MirrorToRight };
        for (var i = 0; i < 221; i++)
        {
            var name = $"Sunset {i:D3}.jpg";
            await File.WriteAllTextAsync(Path.Combine(left, name), "picture");
            await File.WriteAllTextAsync(Path.Combine(right, name), "sameLen");
            File.SetLastWriteTimeUtc(Path.Combine(right, name), DateTime.UtcNow.AddDays(-2));
        }
        await File.WriteAllTextAsync(Path.Combine(left, "New photo.jpg"), "new");
        var dialog = new SyncDialog(_window.Content.XamlRoot, service, pair, _files.PickFolderAsync);
        var showing = DialogHost.ShowAsync(dialog);
        await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Sync folders");
        T Field<T>(string name) where T : class => (T)dialog.FindName(name);
        Button Action(string name) => SmokeDescendants<Button>(dialog).First(button => button.Name == name);
        var list = Field<ListView>("Rows");
        var group = Field<ComboBox>("Group");
        await SmokeWaitAsync(() => Field<TextBox>("PairName").Text == pair.Name && dialog.IsSecondaryButtonEnabled, "pair available");
        SmokeInvoke(Action("SecondaryButton"));
        await SmokeWaitAsync(() => list.Items.Count == 1 && list.IsEnabled && dialog.IsPrimaryButtonEnabled, "quick run opened review");
        SmokeAssert(group.SelectedIndex == (int)SyncGroup.Proposed && list.SelectedItem is SyncRow { Path: "New photo.jpg" }
            && !File.Exists(Path.Combine(right, "New photo.jpg")), "Time differences obscured a proposed copy or ran without review.");
        SmokeInvoke(Field<Button>("ToggleSkip"));
        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Done", "one-off with nothing to run");
        group.SelectedIndex = (int)SyncGroup.OtherTime;
        await SmokeWaitAsync(() => list.Items.Count == 100 && list.IsEnabled, "the separate timestamp group");
        await Task.Delay(200);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-time-differences.png"));
        await File.WriteAllTextAsync(Path.Combine(left, "Appeared later.jpg"), "late");
        SmokeInvoke(Field<Button>("SaveReviewedPair"));
        await SmokeWaitAsync(() => dialog.Saved && dialog.PrimaryButtonText == "Record matches" && dialog.IsPrimaryButtonEnabled,
            "saved preview with the original scan");
        SmokeInvoke(Action("PrimaryButton"));
        await showing;
        var accepted = dialog.Accepted ?? throw new InvalidOperationException("The retained plan was lost.");
        var saved = (await SyncPair.ReadAsync(service)).Single(p => p.Id == accepted.Pair.Id);
        using (accepted)
        {
            SmokeAssert(accepted.Summary is { SameSize: 221, Actions: 0, Skipped: 1 }, "Saving replaced the reviewed comparison.");
            var run = await accepted.RunAsync(service, dialog.Approval);
            SmokeAssert(run.Failed + run.Completed == 0 && run.Skipped == 1, "The first comparison changed files.");
        }
        using var next = await SyncPlan.PreviewAsync(saved);
        SmokeAssert(next.HasHistory && next.Summary is { SameSize: 0, Unchanged: 221, Actions: 2 }
            && File.ReadAllText(Path.Combine(right, "Sunset 000.jpg")) == "sameLen", "The recorded baseline did not survive a new scan.");
        results.Add(new { scenario = "sync-save-review", recorded = 221, remaining = 2 });
    }

    private async Task SmokeSyncPauseAsync(string root, List<object> results)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "pause-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var pair = new SyncPair
        {
            Name = "Large copy", VerifyCopies = true,
            Left = Directory.CreateDirectory(Path.Combine(source, "Collection")).FullName,
            Right = Directory.CreateDirectory(Path.Combine(source, "Backup")).FullName,
        };
        var data = new byte[12 * 1024 * 1024];
        Random.Shared.NextBytes(data);
        var target = Path.Combine(pair.Right, "Video.bin");
        await File.WriteAllBytesAsync(Path.Combine(pair.Left, "Video.bin"), data);
        foreach (var side in new[] { pair.Left, pair.Right })
            await File.WriteAllTextAsync(Path.Combine(side, "Notes.txt"), "same");
        var service = _session.Workspace!.FileOps!;
        var defaults = await TransferPolicyStore.LoadAsync(service);
        try
        {
            await TransferPolicyStore.SaveAsync(service, defaults with { BandwidthMib = 4, BufferSizeKib = 64 });
            var show = _transfers.ShowSyncAsync(pair, preview: true);
            var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, $"Review · {pair.Name}");
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "approved sync");
            SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton"));
            await show;
            var row = _transfers.Transfer!.Operations.First(op => op.Title == $"Sync {pair.Name}");
            await SmokeWaitAsync(() => row.CanPause && row.BytesWritten > 0 && row.BytesWritten < (ulong)data.Length,
                "real sync transfer activity");
            await _transfers.Transfer.TogglePauseAsync(row, service.PauseOperationAsync, service.ResumeOperationAsync);
            await Task.Delay(450);
            var held = row.BytesWritten;
            var percent = row.ProgressPercent;
            SmokeAssert(percent is > 0 and < 100,
                $"Expected partial progress after {held} bytes, saw {percent} percent. {row.SummaryText}");
            await Task.Delay(650);
            SmokeAssert(row.IsPaused && row.BytesWritten == held && !File.Exists(target),
                "The service kept writing or published a file during a pause.");
            await _transfers.Transfer.TogglePauseAsync(row, service.PauseOperationAsync, service.ResumeOperationAsync);
            await Task.Delay(900);
            await SmokeCaptureAsync((Microsoft.UI.Xaml.FrameworkElement)_transfers.TransferProgressWindow!.Content,
                Path.Combine(root, "sync-activity.png"));
            var finished = await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(15));
            SmokeAssert(finished == TransferOperationStatus.Completed &&
                (await File.ReadAllBytesAsync(target)).SequenceEqual(data), "Sync did not resume correctly. " + row.ErrorMessage);
            SmokeAssert(row.Drives is { Length: > 0 }, "The active drive was missing.");
            results.Add(new { scenario = "sync-pause", held, percent, row.BytesWritten, expected = data.Length, drives = row.Drives!.Length });
        }
        finally { await TransferPolicyStore.SaveAsync(service, defaults); }
    }

    private async Task SmokeSyncCompactAsync(string root, List<object> results)
    {
        var before = _window.AppWindow.Size;
        var scale = _window.Content.XamlRoot.RasterizationScale;
        var source = Directory.CreateDirectory(Path.Combine(root, "proof-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var left = Directory.CreateDirectory(Path.Combine(source, "Gallery")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(source, "Prints")).FullName;
        for (var i = 0; i < 241; i++)
        {
            var file = $"Details of the canyon at sunset {i:D3}.jpg";
            await File.WriteAllTextAsync(Path.Combine(left, file), "archive");
            await File.WriteAllTextAsync(Path.Combine(right, file), "print");
        }
        try
        {
            foreach (var (width, height, mirror) in new[] { (1000, 740, false), (720, 600, false), (690, 570, true) })
            {
                _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
                await Task.Delay(200);
                var pair = new SyncPair { Name = "Canyon photographs", Left = left, Right = right, Permanent = mirror,
                    Mode = mirror ? SyncMode.MirrorToRight : SyncMode.TwoWay };
                var dialog = new SyncDialog(_window.Content.XamlRoot, _session.Workspace!.FileOps!, pair, _files.PickFolderAsync);
                var showing = DialogHost.ShowAsync(dialog);
                await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Sync folders");
                T Field<T>(string name) where T : class => (T)dialog.FindName(name);
                await SmokeWaitAsync(() => Field<TextBox>("PairName").Text == pair.Name && dialog.IsPrimaryButtonEnabled, "compact sync form");
                if (mirror)
                {
                    await SmokeCaptureAsync(dialog, Path.Combine(root, "sync-editor-compact.png"));
                    var protection = Field<Expander>("Protection");
                    protection.IsExpanded = true;
                    await Task.Delay(450);
                    protection.IsExpanded = false;
                    await Task.Delay(350);
                }
                SmokeInvoke(SmokeDescendants<Button>(dialog).First(button => button.Name == "PrimaryButton"));
                var list = Field<ListView>("Rows");
                await SmokeWaitAsync(() => list.Items.Count == 100 && list.IsEnabled, "review page 1");
                var number = Field<TextBox>("PageNumber");
                number.Text = "3";
                if (width == 1000)
                {
                    var selections = 0;
                    void CountSelection(object _, SelectionChangedEventArgs e) => selections += e.AddedItems.Count;
                    list.SelectionChanged += CountSelection;
                    try
                    {
                        await SmokePressKeyAsync(number, SmokeVkEnter, "sync review page");
                        await SmokePressKeyAsync(number, SmokeVkEnter, "the same sync review page");
                        await SmokeWaitAsync(() => list.IsEnabled && list.Items.Count == 41, "review page after Enter twice");
                        SmokeAssert(selections == 1 && list.SelectedIndex == 0, $"Two Enter presses caused {selections} selections.");
                    }
                    finally { list.SelectionChanged -= CountSelection; }
                    number.Text = "4";
                    SmokeInvoke(Field<Button>("Go"));
                    await SmokeWaitAsync(() => number.Text == "3" && list.IsEnabled, "reject page past the end");
                    SmokeAssert(!Field<Button>("Next").IsEnabled && Field<Button>("Previous").IsEnabled,
                        "Bad paging buttons on the last partial page.");
                    SmokeInvoke(Field<Button>("Previous"));
                    await SmokeWaitAsync(() => list.IsEnabled && number.Text == "2" && list.Items.Count == 100, "previous review page");
                    SmokeInvoke(Field<Button>("Next"));
                }
                else SmokeInvoke(Field<Button>("Go"));
                await SmokeWaitAsync(() => list.IsEnabled && list.Items.Count == 41, "review page 3");
                SmokeAssert(!dialog.IsPrimaryButtonEnabled, "Unconfirmed changes enabled Run.");
                await Task.Delay(650);
                SmokeAssert(Field<TextBlock>("LeftRoot").Text.EndsWith("Gallery", StringComparison.Ordinal)
                    && Field<TextBlock>("RightRoot").Text.EndsWith("Prints", StringComparison.Ordinal),
                    "A compact preview lost its folder names.");
                await SmokeCaptureAsync(dialog, Path.Combine(root, $"sync-review-{width}.png"));
                SmokeAssert(list.ActualHeight >= 102, $"Only {list.ActualHeight} pixels for the review list at {width}.");
                if (!mirror)
                {
                    var filter = Field<TextBox>("Filter");
                    filter.Text = "sunset";
                    await SmokeWaitAsync(() => !list.IsEnabled, "a pending filter");
                    if (width == 1000)
                    {
                        filter.Text = "000.jpg";
                        Field<ComboBox>("Group").SelectedIndex = (int)SyncGroup.Conflicts;
                        await SmokeWaitAsync(() => list.IsEnabled && list.Items.Count == 1 &&
                            list.SelectedItem is SyncRow row && row.Path.EndsWith("000.jpg", StringComparison.Ordinal),
                            "latest filter and group");
                        var current = (SyncRow)list.SelectedItem;
                        await File.AppendAllTextAsync(Path.Combine(left, current.Path), " changed since preview");
                        SmokeInvoke(Field<Button>("UseLeft"));
                        await SmokeWaitAsync(() => Field<TextBlock>("Status").Text.Contains("Compare the folders again"),
                            "a fresh comparison after an edit");
                        SmokeAssert(!dialog.IsPrimaryButtonEnabled && !list.IsEnabled &&
                            File.ReadAllText(Path.Combine(right, current.Path)) == "print", "A stale decision was accepted.");
                    }
                }
                SmokeCloseDialog(dialog);
                await showing;
                SmokeAssert(dialog.Accepted is null, "Closing a preview scheduled a sync.");
            }
            results.Add(new { scenario = "sync-page-jump", total = 241, finalPage = 41 });
        }
        finally { _window.AppWindow.Resize(before); }
    }
}
#endif
