#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// "Compare with other pane…": the real file service compares a small album with a folder that holds part
    /// of it and writes nothing, the window's own result dialog is opened and closed, and its "Copy missing
    /// files" starts a copy that brings what was missing and leaves what is there.
    /// </summary>
    private async Task SmokeCompareToPaneAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("The workspace has no file service");
        var place = Path.Combine(root, "compare");
        var album = Path.Combine(place, "src", "album");
        var destination = Path.Combine(place, "out");
        var there = Path.Combine(destination, "album");
        Directory.CreateDirectory(Path.Combine(album, "new folder"));
        Directory.CreateDirectory(there);
        // One file that is the same (a copy keeps its time), one of another size, two that are missing (one of
        // them in a folder the destination does not have), and one only the destination has.
        await File.WriteAllBytesAsync(Path.Combine(album, "same.bin"), new byte[100]);
        File.Copy(Path.Combine(album, "same.bin"), Path.Combine(there, "same.bin"));
        await File.WriteAllBytesAsync(Path.Combine(album, "grown.bin"), new byte[200]);
        await File.WriteAllBytesAsync(Path.Combine(there, "grown.bin"), new byte[100]);
        await File.WriteAllBytesAsync(Path.Combine(album, "new.bin"), new byte[30]);
        await File.WriteAllBytesAsync(Path.Combine(album, "new folder", "inner.bin"), new byte[40]);
        await File.WriteAllBytesAsync(Path.Combine(there, "only.bin"), new byte[7]);
        string[] Everything() => [.. Directory.EnumerateFileSystemEntries(place, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
        var before = Everything();

        var found = await fileOps.CompareAsync([album], destination);
        var total = found.Total;
        SmokeAssert(
            found is { Files: 4, Folders: 2 }
                && total is { Missing.Files: 2, Missing.Bytes: 70, DifferentSize.Files: 1, OtherTime.Files: 0, Same.Files: 1 }
                && total is { InTheWay.Files: 0, OnlyThere.Files: 1, OnlyThere.Bytes: 7, FoldersOnlyThere: 0, Unreadable.Folders: 0 },
            $"The comparison read {found.Files} files in {found.Folders} folders: {total.Missing.Files} missing ({total.Missing.Bytes} bytes), "
            + $"{total.DifferentSize.Files} of another size, {total.OtherTime.Files} of another time, {total.Same.Files} the same, "
            + $"{total.OnlyThere.Files} only there, {total.Unreadable.Folders} unreadable");
        SmokeAssert(before.SequenceEqual(Everything()), "The comparison changed what it compared");

        // The window's own dialog for that result. Close is its default and starts nothing.
        var asking = ShowComparisonAsync(found, destination, CancellationToken.None);
        var dialog = await SmokeOpenDialogAsync(Content.XamlRoot!, TransferComparisonText.DialogTitle(destination));
        var shown = SmokeDescendants<TextBlock>(dialog).Select(text => text.Text).ToArray();
        SmokeAssert(shown.Contains(TransferComparisonText.Read(found)), "The dialog does not say what was read: " + string.Join(" | ", shown));
        SmokeAssert(
            TransferComparisonText.Rows(total).All(row => shown.Contains(row.Label) && shown.Contains(row.Count)),
            "The dialog does not show every class: " + string.Join(" | ", shown));
        SmokeAssert(shown.Contains(TransferComparisonText.Rule), "The dialog does not name the rule the classes go by");
        SmokeAssert(dialog.DefaultButton == ContentDialogButton.Close, "Close is not the dialog's default button");
        // Each of the three buttons shows its whole text. They share the dialog's width in thirds, and a third of a
        // dialog of the usual width cut "Copy missing and different files" off after "diffe".
        var buttons = 0;
        foreach (var button in SmokeDescendants<Button>(dialog).Where(candidate => candidate.Name is "PrimaryButton" or "SecondaryButton" or "CloseButton"))
        {
            if (button.Visibility != Visibility.Visible || button.Content is not string label) continue;
            var probe = new TextBlock { Text = label, FontSize = button.FontSize, FontFamily = button.FontFamily, FontWeight = button.FontWeight };
            probe.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var room = button.ActualWidth - button.Padding.Left - button.Padding.Right - button.BorderThickness.Left - button.BorderThickness.Right;
            SmokeAssert(probe.DesiredSize.Width <= room, $"The button \"{label}\" has {room:0} units for a text of {probe.DesiredSize.Width:0}");
            buttons++;
        }

        SmokeAssert(buttons == 3, $"The result of this comparison has {buttons} buttons with a text, not both copy buttons and Close");
        await SmokeCaptureAsync(dialog, Path.Combine(root, "compare-to-pane.png"));
        await SmokeGuideShotAsync("compare", dialog, SmokeDialogCard(dialog), 24);
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "CloseButton"));
        SmokeAssert(await asking is null, "Close started a copy");
        SmokeAssert(before.SequenceEqual(Everything()), "Closing the result changed something");

        // "Copy missing files" answers Skip for what is there. The copy it starts brings the two missing files
        // and leaves the file of another size as it is.
        asking = ShowComparisonAsync(found, destination, CancellationToken.None);
        dialog = await SmokeOpenDialogAsync(Content.XamlRoot!, TransferComparisonText.DialogTitle(destination));
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        var answer = await asking;
        SmokeAssert(answer == TransferComparisonText.ActionForMissing, $"\"Copy missing files\" answered {answer ?? "nothing"}");
        var status = await TransferWithConflictAsync([album], destination, move: false, decidedAction: answer);
        SmokeAssert(status == TransferRunStatus.Completed, $"The copy of the missing files ended as {status}");
        SmokeAssert(
            new FileInfo(Path.Combine(there, "new.bin")) is { Exists: true, Length: 30 }
                && new FileInfo(Path.Combine(there, "new folder", "inner.bin")) is { Exists: true, Length: 40 },
            "The copy did not bring what was missing");
        SmokeAssert(new FileInfo(Path.Combine(there, "grown.bin")).Length == 100, "The copy of the missing files replaced a file that was there");

        var after = (await fileOps.CompareAsync([album], destination)).Total;
        SmokeAssert(
            after is { Missing.Files: 0, DifferentSize.Files: 1, Same.Files: 3 },
            $"After the copy {after.Missing.Files} files are missing, {after.DifferentSize.Files} differ and {after.Same.Files} are the same");

        results.Add(new { scenario = "compare-to-pane", missing = total.Missing.Files, copied = 2, passed = true });
    }
}
#endif
