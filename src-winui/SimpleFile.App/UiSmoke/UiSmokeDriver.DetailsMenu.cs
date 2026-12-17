#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeDetailsMenuAsync(string folder, List<object> results)
    {
        var workspace = _session.Workspace!;
        var old = workspace.CaptureLayout();
        var details = _panes.PrimaryDetailsFileList;
        var requests = new List<DetailsFileRowContextEventArgs>();
        void Requested(object? sender, DetailsFileRowContextEventArgs args) => requests.Add(args);
        details.RowContextRequested += Requested;
        try
        {
            workspace.ActivatePane(PaneId.Primary);
            await workspace.NavigatePaneAsync(PaneId.Primary, folder);
            workspace.SetFileListView(PaneId.Primary, "details");
            _session.SyncFromWorkspace();
            var list = await SmokeDetailsListAsync(details);
            await SmokeRemoteWaitAsync(() => list.Items.Count == 2 && list.ContainerFromIndex(0) is ListViewItem { IsLoaded: true },
                () => $"two Details rows in {folder}");
            var first = (ListViewItem)list.ContainerFromIndex(0);
            list.SelectedIndex = 0;
            await SmokePressKeyAsync(first, SmokeVkApps, "Details file row");
            var root = _window.Content.XamlRoot;
            await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length > 0, () => "Details menu opened with the keyboard");
            SmokeAssert(requests.Count == 1 && requests[0].Row == first.Content as FileRow, "The menu request targeted the wrong row.");
            await Task.Delay(260);
            var menu = SmokeOpenMenuItems(root).First(item => item.IsEnabled);
            var receivedEscape = false;
            menu.PreviewKeyDown += (_, key) => receivedEscape |= key.Key == global::Windows.System.VirtualKey.Escape;
            await SmokePressKeyAsync(menu, SmokeVkEscape, "Details file menu");
            await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length == 0 && _selection.IsFileListFocused(),
                () => $"focus back inside Details, currently {FocusManager.GetFocusedElement(root)?.GetType().Name}, " +
                    $"open items {SmokeOpenMenuItems(root).Length}, selected {list.SelectedIndex}, Esc received {receivedEscape}");
            SmokeAssert(list.SelectedIndex == 0, "Dismissing a menu changed the selection.");
            var target = (Control)FocusManager.GetFocusedElement(root);
            await SmokePressKeyAsync(target, SmokeVkDown, "Details after closing the menu");
            await SmokeRemoteWaitAsync(() => list.SelectedIndex == 1, () => $"next Details file, current index {list.SelectedIndex}");
            results.Add(new { scenario = "details-menu", menus = requests.Count, arrowSelection = list.SelectedIndex });
            if (SmokePointerInput)
            {
                var cursor = SmokeMousePosition();
                try
                {
                    await SmokeClickAsync(first, SmokeMouseButton.Right, acrossFraction: 0.15);
                    await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length > 0,
                        () => $"right-click menu for a row. Requests {requests.Count}, selected {list.SelectedIndex}");
                    await Task.Delay(220);
                    SmokeAssert(requests.Count == 2 && requests[^1].Position is not null && list.SelectedIndex == 0,
                        $"Expected one pointer request. Requests {requests.Count}, index {list.SelectedIndex}.");
                    await SmokePressKeyAsync(SmokeOpenMenuItems(root).First(item => item.IsEnabled), SmokeVkEscape, "right-click menu");
                    await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length == 0 && _selection.IsFileListFocused(),
                        () => "right-click menu to return focus");
                    await SmokeClickAsync(list, SmokeMouseButton.Right, downFraction: 0.8);
                    await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length > 0, () => "Details background menu");
                    SmokeAssert(requests.Count == 2 && list.SelectedIndex == -1 && details.SelectedRow is null,
                        "Right-click on blank space used the previous selection.");
                    await SmokePressKeyAsync(SmokeOpenMenuItems(root).First(item => item.IsEnabled), SmokeVkEscape, "background menu");
                    await SmokeRemoteWaitAsync(() => SmokeOpenMenuItems(root).Length == 0, () => "background menu to close");
                    results.Add(new { scenario = "details-pointer", rowMenus = requests.Count - 1, cleared = true });
                }
                finally { SmokeMouseMove(cursor.X, cursor.Y); }
            }
        }
        finally
        {
            details.RowContextRequested -= Requested;
            await workspace.ApplyLayoutAsync(old);
        }
    }

    private async Task SmokeStalledConflictAsync(string root, List<object> results)
    {
        // Block both probes for one share without contacting a real network.
        // The UI must continue serving the local pane and wake up on time
        // even though the pending probes ignore cancellation.
        const string share = @"\\offline.invalid\Sample";
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int readers = 0;
        Task<int> Hold(CancellationToken _)
        {
            if (Interlocked.Increment(ref readers) == 2) occupied.TrySetResult();
            return release.Task;
        }
        var first = PathProbe.Shared.RunAsync(share, Hold, TimeSpan.FromSeconds(20));
        var second = PathProbe.Shared.RunAsync(share, Hold, TimeSpan.FromSeconds(20));
        try
        {
            await occupied.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var prompt = _prompts.PromptConflictActionAsync(share, ["Sample A.txt"], false,
                [Path.Combine(root, "shell-menu", "Sample A.txt")], new(), CancellationToken.None);
            var local = await PathProbe.Shared.ReadAsync(root, () => Directory.Exists(root), TimeSpan.FromSeconds(1));
            var localMs = timer.Elapsed.TotalMilliseconds;
            var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy conflict");
            var dialogMs = timer.Elapsed.TotalMilliseconds;
            SmokeAssert(local && !release.Task.IsCompleted, "A blocked provider delayed a local probe.");
            SmokeAssert(((RadioButtons)dialog.FindName("ChoiceButtons")).SelectedIndex == 1 &&
                !((RadioButton)dialog.FindName("ReplaceChoice")).IsEnabled &&
                ((TextBlock)dialog.FindName("ChoiceHint")).Text.Contains("too long"),
                "The timed out comparison allowed replacement.");
            await Task.Delay(180);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "comparison-timeout.png"));
            SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton"));
            SmokeAssert(await prompt == TransferConflictActions.Skip, "Default after timeout was not Skip.");
            // Reverse the direction. A source on the blocked share must wait
            // on that share's own slots without occupying the local drive.
            var destination = Path.Combine(root, "shell-menu");
            var missing = _prompts.PromptConflictActionAsync(destination, ["Sample A.txt"], false,
                [Path.Combine(share, "Sample A.txt")], new(), CancellationToken.None);
            var reverse = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy conflict");
            SmokeAssert(!((RadioButton)reverse.FindName("ReplaceChoice")).IsEnabled
                && ((TextBlock)reverse.FindName("ChoiceHint")).Text.Contains("too long"),
                "A blocked source bypassed its drive's limit.");
            SmokeInvoke(SmokeDescendants<Button>(reverse).First(b => b.Name == "PrimaryButton"));
            SmokeAssert(await missing == TransferConflictActions.Skip, "Unexpected default for a slow source.");
            var unreadable = _prompts.PromptConflictActionAsync(destination, ["Sample A.txt"], false,
                [Path.Combine(root, "missing-source", "Sample A.txt")], new(), CancellationToken.None);
            var unavailable = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy conflict");
            SmokeAssert(!((RadioButton)unavailable.FindName("ReplaceChoice")).IsEnabled
                && ((TextBlock)unavailable.FindName("ChoiceHint")).Text.Contains("could not read"),
                "An unreadable source allowed a replacement.");
            SmokeInvoke(SmokeDescendants<Button>(unavailable).First(b => b.Name == "PrimaryButton"));
            SmokeAssert(await unreadable == TransferConflictActions.Skip, "Unexpected default with incomplete metadata.");
            results.Add(new { scenario = "slow-conflict", localMs, dialogMs, replacement = false,
                blockedSource = true, unreadableSource = true });
        }
        finally
        {
            release.TrySetResult(1);
            await Task.WhenAll(first, second);
        }
    }
}
#endif
