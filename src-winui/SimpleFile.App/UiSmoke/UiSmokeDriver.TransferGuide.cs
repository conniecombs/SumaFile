#if DEBUG
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.Graphics.Imaging;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>The pictures taken for docs\TRANSFER_GUIDE.md in this run, by name.</summary>
    private readonly List<string> _smokeGuideShots = [];

    /// <summary>
    /// A picture for docs\TRANSFER_GUIDE.md: <paramref name="surface"/> as it is drawn now, or the part of it that
    /// <paramref name="part"/> takes with <paramref name="margin"/> around it, written to guide-<paramref name="name"/>.png
    /// in the run's folder. scripts\smoke-winui-ui.ps1 keeps those files when the run passes, and
    /// scripts\update-transfer-guide-screenshots.ps1 brings them into the guide's folder.
    /// <para>
    /// What is rendered is clear wherever nothing is drawn (around a dialog, behind the panes of the main window),
    /// and a clear picture is unreadable on a dark page: it is laid over the colour the app has behind it. A
    /// picture with nothing drawn in its upper or its lower third fails the run.
    /// </para>
    /// <para>
    /// With a <paramref name="scroller"/>, the surface is its content and the part may be longer than it shows at
    /// once. What is scrolled far out of view is not drawn when the content is rendered, so the part is
    /// scrolled through and taken a screenful at a time.
    /// </para>
    /// </summary>
    private async Task SmokeGuideShotAsync(
        string name,
        FrameworkElement surface,
        FrameworkElement? part = null,
        double margin = 0,
        bool onCard = false,
        ScrollViewer? scroller = null)
    {
        var root = UiSmokeRoot() ?? throw new InvalidOperationException("The UI smoke has no folder for its pictures");
        PixelRegion.Picture picture;
        if (scroller is not null && part is not null)
        {
            picture = await SmokeRenderScrolledAsync(name, surface, part, margin, onCard, scroller);
        }
        else
        {
            picture = await SmokeRenderFlatAsync(name, surface, onCard);
            if (part is not null && !ReferenceEquals(part, surface))
            {
                var box = part.TransformToVisual(surface).TransformBounds(new global::Windows.Foundation.Rect(0, 0, part.ActualWidth, part.ActualHeight));
                picture = PixelRegion.Crop(picture, box.X, box.Y, box.Width, box.Height, picture.Width / surface.ActualWidth, margin);
            }
        }

        var third = Math.Max(1, picture.Height / 3);
        var above = PixelRegion.Colours(picture, 0, third, 8);
        var below = PixelRegion.Colours(picture, picture.Height - third, picture.Height, 8);
        SmokeAssert(picture.Width >= 200 && picture.Height >= 60,
            $"The guide's picture {name} is {picture.Width} by {picture.Height} pixels");
        SmokeAssert(above >= 3 && below >= 3,
            $"The guide's picture {name} ({picture.Width} by {picture.Height}) has {above} colours in its upper third and {below} in its lower: part of it was not drawn");

        using (var output = File.Create(Path.Combine(root, $"guide-{name}.png")))
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output.AsRandomAccessStream());
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)picture.Width, (uint)picture.Height, 96, 96, picture.Pixels);
            await encoder.FlushAsync();
        }

        _smokeGuideShots.Add(name);
    }

    /// <summary>
    /// <paramref name="surface"/> as it is drawn now, over the colour the app has behind it: the window's own
    /// background, or a dialog's with <paramref name="onCard"/>, in the theme the app is shown in.
    /// </summary>
    private static async Task<PixelRegion.Picture> SmokeRenderFlatAsync(string name, FrameworkElement surface, bool onCard)
    {
        // A dialog that is still opening is not in the visual tree yet. RenderAsync refuses such an element with an
        // ArgumentException, and draws nothing for one without a size: wait until there is something to capture.
        var bitmap = new RenderTargetBitmap();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            surface.UpdateLayout();
            try
            {
                await bitmap.RenderAsync(surface);
                if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0) break;
            }
            catch (ArgumentException) when (timer.Elapsed < TimeSpan.FromSeconds(30))
            {
            }
            if (timer.Elapsed >= TimeSpan.FromSeconds(30))
                throw new TimeoutException($"UI smoke timed out: nothing to capture for the guide's picture {name}");
            await Task.Delay(50);
        }

        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var dark = surface.ActualTheme == ElementTheme.Dark;
        byte backing = dark ? (onCard ? (byte)43 : (byte)32) : (onCard ? (byte)243 : (byte)255);
        PixelRegion.Flatten(pixels, backing, backing, backing);
        return new PixelRegion.Picture(pixels, bitmap.PixelWidth, bitmap.PixelHeight);
    }

    /// <summary>
    /// The part of a scroller's <paramref name="content"/> that <paramref name="part"/> takes, however long it
    /// is: the scroller is moved a screenful at a time, the content is rendered each time, and the rows that
    /// are in view then are kept. The scroller is left at its top.
    /// </summary>
    private static async Task<PixelRegion.Picture> SmokeRenderScrolledAsync(
        string name,
        FrameworkElement content,
        FrameworkElement part,
        double margin,
        bool onCard,
        ScrollViewer scroller)
    {
        var whole = await SmokeRenderFlatAsync(name, content, onCard);
        var scale = whole.Width / content.ActualWidth;
        var box = part.TransformToVisual(content).TransformBounds(new global::Windows.Foundation.Rect(0, 0, part.ActualWidth, part.ActualHeight));
        // The part in whole pixels of the rendered content.
        var left = Math.Clamp((int)Math.Floor((box.X - margin) * scale), 0, whole.Width - 1);
        var right = Math.Clamp((int)Math.Ceiling((box.X + box.Width + margin) * scale), left + 1, whole.Width);
        var top = Math.Clamp((int)Math.Floor((box.Y - margin) * scale), 0, whole.Height - 1);
        var bottom = Math.Clamp((int)Math.Ceiling((box.Y + box.Height + margin) * scale), top + 1, whole.Height);
        // A screenful, less a few pixels at its edge.
        var screenful = (int)Math.Floor(scroller.ViewportHeight * scale) - 4;
        SmokeAssert(screenful >= 100, $"The scroller of the guide's picture {name} shows {scroller.ViewportHeight:0} units at once");

        // As few steps as the part needs, all of about one length: no step is a strip of a few rows.
        var steps = (bottom - top + screenful - 1) / screenful;
        var step = (bottom - top + steps - 1) / steps;
        var slices = new List<PixelRegion.Picture>();
        for (var row = top; row < bottom; row += step)
        {
            var rows = Math.Min(step, bottom - row);
            // At the end of the content the scroller cannot go as far: the rows are then in the lower part of what it shows.
            var offset = Math.Min(row / scale, scroller.ScrollableHeight);
            scroller.ChangeView(null, offset, null, true);
            await SmokeWaitAsync(() => Math.Abs(scroller.VerticalOffset - offset) < 1, $"the guide's picture {name} to be scrolled to {offset:0}");
            await Task.Delay(250);
            var shown = await SmokeRenderFlatAsync(name, content, onCard);
            SmokeAssert(shown.Width == whole.Width && shown.Height == whole.Height,
                $"The content of the guide's picture {name} changed its size while it was taken: {whole.Width} by {whole.Height}, then {shown.Width} by {shown.Height}");
            var slice = PixelRegion.Crop(shown, left, row, right - left, rows);
            SmokeAssert(PixelRegion.Colours(slice, 0, slice.Height, 8) >= 3,
                $"Nothing was drawn in rows {row} to {row + rows} of the guide's picture {name}, scrolled to {scroller.VerticalOffset:0} of {scroller.ScrollableHeight:0}");
            slices.Add(slice);
        }

        scroller.ChangeView(null, 0, null, true);
        await SmokeWaitAsync(() => scroller.VerticalOffset < 1, $"the scroller of the guide's picture {name} to be back at its top");
        return PixelRegion.Stack(slices);
    }

    /// <summary>
    /// The card of an open dialog (its title, content and buttons) within the dialog, which is as large as the
    /// window. The dialog itself when its template names no such part.
    /// </summary>
    private static FrameworkElement SmokeDialogCard(ContentDialog dialog) =>
        SmokeDescendants<Border>(dialog).FirstOrDefault(border => border.Name == "BackgroundElement") ?? (FrameworkElement)dialog;

    /// <summary>
    /// The pictures of docs\TRANSFER_GUIDE.md that no other scenario has the screen for: the main window with a
    /// folder in each pane, Settings > Behavior with its Transfers group, the transfer options dialog (as it
    /// opens, with Advanced open, with Engine tuning open, and in Custom mode), the same dialog for one task, the
    /// question about folders an earlier copy finished, and the question about failed files. Each is the app's
    /// own window or dialog, opened the way the app opens it and closed with Cancel: nothing is saved, started
    /// or copied. The other pictures of the guide are taken where their screens are already shown, in the
    /// scenarios before this one.
    /// </summary>
    private async Task SmokeTransferGuideAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("The workspace is not available");
        var backend = workspace.FileOps ?? throw new InvalidOperationException("The workspace has no file service");
        var policyBefore = await TransferPolicyStore.LoadAsync(backend);

        var place = Path.Combine(root, "guide");
        var photos = Path.Combine(place, "Photos");
        var backup = Path.Combine(place, "Backup");
        foreach (var folder in new[] { Path.Combine(photos, "2025 Lisbon"), Path.Combine(photos, "2026 Oslo"), Path.Combine(backup, "Documents") })
        {
            Directory.CreateDirectory(folder);
        }

        foreach (var (name, size) in new[] { ("harbour.jpg", 2_400_000), ("old town.jpg", 3_100_000), ("notes.txt", 900) })
        {
            await File.WriteAllBytesAsync(Path.Combine(photos, name), new byte[size]);
        }

        await File.WriteAllBytesAsync(Path.Combine(backup, "readme.txt"), new byte[300]);
        // What each pane lists: two folders and three files, and one folder and one file.
        const int inPhotos = 5;
        const int inBackup = 2;

        // The main window with the folder to copy from in one pane and the folder to copy into in the other.
        var wasDualPane = workspace.DualPaneEnabled;
        var primaryBefore = workspace.Primary.Path;
        workspace.SetFilterQuery(PaneId.Primary, "");
        await workspace.NavigatePaneAsync(PaneId.Primary, photos);
        if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        workspace.SetFilterQuery(PaneId.Secondary, "");
        await workspace.NavigatePaneAsync(PaneId.Secondary, backup);
        // The tutorial copies from the left pane to the right one.
        workspace.ActivatePane(PaneId.Primary);
        _layout.MessageBar.IsOpen = false;
        _layout.ApplyDualPaneLayout();
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(
            () => !workspace.Primary.ListingInProgress && !workspace.Secondary.ListingInProgress
                && _panes.PrimaryFiles.Count == inPhotos && _panes.SecondaryFiles.Count == inBackup
                && SmokeSameFolder(workspace.Primary.Path, photos) && SmokeSameFolder(workspace.Secondary.Path, backup),
            "a folder in each pane for the guide's picture of the main window");
        _selection.SelectRow(PaneId.Primary, Path.Combine(photos, "2026 Oslo"), replaceSelection: true);
        await SmokeWaitAsync(
            () => workspace.ActivePane == PaneId.Primary && !_layout.MessageBar.IsOpen
                && _commands.ClassicMenuEntry("copy-to-pane") is
                {
                    IsEnabled: true, Visibility: Visibility.Visible, Text: "Copy to right pane",
                    Tag: ClassicMenuInvocation { Item.Id: "copy-to-pane", Item.Label: "Copy to right pane", Item.Enabled: true },
                },
            "the Transfer menu offering Copy to right pane for the selected folder");
        await Task.Delay(400);
        await SmokeGuideShotAsync("main-window", _layout.RootGrid);
        if (!wasDualPane)
        {
            await workspace.ToggleDualPaneAsync();
            _layout.ApplyDualPaneLayout();
        }

        if (!string.IsNullOrWhiteSpace(primaryBefore)) await workspace.NavigatePaneAsync(PaneId.Primary, primaryBefore);
        _session.SyncFromWorkspace();

        // Settings > Transfers, with the same settings as the Transfer defaults dialog.
        var showing = _files.SettingsHost.ShowSettingsAsync("Transfers");
        try
        {
            SettingsWindow? settings = null;
            await SmokeWaitAsync(
                () => (settings = _files.SettingsHost.OpenSettingsWindow) is { IsShown: true }
                    && settings.Content is FrameworkElement { IsLoaded: true },
                "the Settings window on its Transfers page");
            var page = (FrameworkElement)settings!.Content;
            await SmokeWaitAsync(
                () => settings.SmokeTransferOptionsHost.Children.Count == 1
                    && settings.SmokeTransferOptionsHost.ActualHeight > 0,
                "the transfer options on the Transfers page of Settings");
            await Task.Delay(600);
            await SmokeGuideShotAsync("settings-transfers", page);
        }
        finally
        {
            _files.SettingsHost.CloseSettingsWindow();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The transfer options, as Transfer defaults.
        var xamlRoot = _window.Content.XamlRoot!;
        var options = TransferOptionsDialog.ShowAsync(xamlRoot, backend);
        var dialog = await SmokeOpenDialogAsync(xamlRoot, "Transfer defaults");
        await SmokeWaitAsync(
            () => SmokeDescendants<ComboBox>(dialog).Any(box => Equals(box.Header, "Transfer speed"))
                && SmokeDescendants<Button>(dialog).Any(button => Equals(button.Content, "Advanced options…")),
            "the controls of the transfer options");
        await Task.Delay(300);
        await SmokeGuideShotAsync("defaults", dialog, SmokeDialogCard(dialog), 24);

        // Advanced is longer than the dialog shows at once: its picture is cut out of the dialog's content, which
        // is scrolled through for it.
        var scroll = (ScrollViewer)dialog.Content;
        var content = (StackPanel)scroll.Content;
        var more = SmokeDescendants<Button>(dialog).Single(button => Equals(button.Content, "Advanced options…"));
        SmokeInvoke(more);
        await SmokeWaitAsync(() => SmokeDescendants<Button>(dialog).Any(button => Equals(button.Content, "Back") && button.ActualHeight > 0), "advanced page");
        var advanced = SmokeDescendants<StackPanel>(dialog).Single(panel => panel.Children.OfType<Button>().Any(button => Equals(button.Content, "Back")));
        var mode = SmokeDescendants<ComboBox>(dialog).Single(box => Equals(box.Header, "Mode"));
        Expander? tuning = null;
        await SmokeWaitAsync(
            () => (tuning = SmokeDescendants<Expander>(dialog).FirstOrDefault(section => Equals(section.Header, "Engine tuning"))) is { ActualHeight: > 0 },
            "the Engine tuning section under Advanced");
        await Task.Delay(500);
        await SmokeGuideShotAsync("defaults-advanced", content, advanced, 8, onCard: true, scroller: scroll);

        // In Custom, Engine tuning also has a number of folder scanners for each side.
        const string scannersAtSource = "Folder scanners at the source (0 = as Folder scanners)";
        mode.SelectedIndex = 3;
        tuning!.IsExpanded = true;
        await SmokeWaitAsync(
            () => SmokeDescendants<NumberBox>(dialog).Any(box => Equals(box.Header, scannersAtSource) && box.Visibility == Visibility.Visible && box.ActualHeight > 0),
            "the folder scanners of each side under Engine tuning");
        await Task.Delay(500);
        await SmokeGuideShotAsync("defaults-engine-tuning", content, tuning, 8, onCard: true, scroller: scroll);

        // And the dialog as it is in Custom, closed up again: "Files at once" is the field Custom adds.
        tuning.IsExpanded = false;
        await Task.Delay(500);
        scroll.ChangeView(null, 0, null, true);
        await SmokeWaitAsync(
            () => SmokeDescendants<NumberBox>(dialog).Any(box => Equals(box.Header, "Files at once") && box.Visibility == Visibility.Visible && box.ActualHeight > 0),
            "the Files at once field of Custom");
        await Task.Delay(300);
        await SmokeGuideShotAsync("defaults-custom", dialog, SmokeDialogCard(dialog), 24);
        SmokeCloseDialog(dialog);
        await options.WaitAsync(TimeSpan.FromSeconds(10));
        SmokeAssert(await TransferPolicyStore.LoadAsync(backend) == policyBefore, "The pictures of the transfer options changed the saved defaults");

        // The same dialog for one task: a row that waits until its picture is taken.
        var gate = new TaskCompletionSource();
        var row = _transfers.Transfer!.Enqueue([photos], backup, false, async (_, _) =>
        {
            await gate.Task;
            return TransferOperationStatus.Completed;
        });
        try
        {
            options = TransferOptionsDialog.ShowAsync(xamlRoot, backend, row);
            dialog = await SmokeOpenDialogAsync(xamlRoot, "Task transfer options");
            await SmokeWaitAsync(
                () => SmokeDescendants<ComboBox>(dialog).Any(box => Equals(box.Header, "Transfer speed"))
                    && SmokeDescendants<Button>(dialog).Any(button => button.Name == "SecondaryButton"),
                "the controls of a task's transfer options");
            await Task.Delay(300);
            await SmokeGuideShotAsync("task-options", dialog, SmokeDialogCard(dialog), 24);
            SmokeCloseDialog(dialog);
            await options.WaitAsync(TimeSpan.FromSeconds(10));
            SmokeAssert(row.PolicyOverride is null, "Cancel gave the task settings of its own");
        }
        finally
        {
            gate.TrySetResult();
        }

        await SmokeWaitAsync(() => row.IsTerminal, "the row the task's options were shown for");
        _transfers.Transfer.ClearCompleted();

        // The question before a copy whose folders an earlier copy finished. Cancel starts nothing.
        var saved = new SavedScans
        {
            Answer = "error",
            Selected = 300,
            Whole = 212,
            Folders = 4180,
            Since = (ulong)DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
        };
        var askingAboutScan = _prompts.AskAboutSavedScanAsync(saved, 300, CancellationToken.None);
        dialog = await SmokeOpenDialogAsync(xamlRoot, SavedScanText.Title);
        await Task.Delay(300);
        await SmokeGuideShotAsync("saved-scan", dialog, SmokeDialogCard(dialog), 24);
        SmokeCloseDialog(dialog);
        SmokeAssert(await askingAboutScan is null, "Cancel answered the question about a saved scan");

        // The question about files that failed: one that another program holds and that can be continued, and
        // one that may not be read. Cancel is not an answer that starts anything.
        var film = Path.Combine(photos, "2026 Oslo", "midsummer.mkv");
        var letter = Path.Combine(photos, "notes.txt");
        TransferFailure[] failures =
        [
            new()
            {
                Source = film,
                Destination = Path.Combine(backup, "Photos", "2026 Oslo", "midsummer.mkv"),
                Kind = "error",
                Error = "The process cannot access the file because it is being used by another process. (os error 32)",
            },
            new()
            {
                Source = letter,
                Destination = Path.Combine(backup, "Photos", "notes.txt"),
                Kind = "error",
                Error = "Access is denied. (os error 5)",
            },
        ];
        TransferKept[] kept =
        [
            new() { Source = film, Destination = Path.Combine(backup, "Photos", "2026 Oslo", "midsummer.mkv"), Bytes = 3UL * 1024 * 1024 * 1024 },
        ];
        var askingAboutFailures = _prompts.PromptRetryFailedTransfersAsync(failures, false, 0, kept, CancellationToken.None);
        dialog = await SmokeOpenDialogAsync(xamlRoot, "2 items could not be copied");
        await Task.Delay(300);
        await SmokeGuideShotAsync("retry", dialog, SmokeDialogCard(dialog), 24);
        SmokeCloseDialog(dialog);
        SmokeAssert(await askingAboutFailures is null, "Cancel answered the question about failed files");

        SmokeAssert(_smokeGuideShots.Distinct(StringComparer.Ordinal).Count() == _smokeGuideShots.Count,
            "A picture of the transfer guide was taken twice: " + string.Join(", ", _smokeGuideShots));
        results.Add(new { scenario = "transfer-guide", pictures = _smokeGuideShots.ToArray(), passed = true });
    }
}
#endif
