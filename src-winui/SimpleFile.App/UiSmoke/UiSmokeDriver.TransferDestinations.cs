#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeTransferDestinationsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "destinations"));
        var source = folder.CreateSubdirectory("Incoming").FullName;
        var a = folder.CreateSubdirectory("Archive").FullName;
        var b = folder.CreateSubdirectory("Review").FullName;
        const string name = "December report.txt";
        static string Document(string directory) => Path.Combine(directory, name);
        const string body = "Review   ·   Week 48";
        await File.WriteAllTextAsync(Document(source), body);
        await workspace.NavigatePaneAsync(PaneId.Primary, source);
        workspace.SetFileListView(PaneId.Primary, "details");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == Document(source), "source for multiple copies");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        var opening = _commands.RunAppCommandAsync("transfer-to");
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy or move to");
        T Part<T>(string id) where T : FrameworkElement => (T)dialog.FindName(id);
        void Submit() => SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        Task WaitAsync(Func<bool> ready, string label) => SmokeWaitWithinAsync(
            () => Task.FromResult(ready()), TimeSpan.FromSeconds(10), () => $"{label}. {Part<TextBlock>("Message").Text}");
        async Task AddAsync(string place, string expected)
        {
            Part<TextBox>("Address").Text = place;
            await WaitAsync(() => Part<Button>("Add").IsEnabled, "enable Add");
            SmokeInvoke(Part<Button>("Add"));
            await WaitAsync(() => Part<TextBlock>("Heading").Text == expected && dialog.IsPrimaryButtonEnabled, expected);
        }
        await AddAsync(a, "1 destination");
        await AddAsync(b, "2 destinations");
        SmokeAssert(!Part<RadioButton>("Move").IsEnabled, "Multiple destinations allowed a move");
        SmokeInvoke(Part<Button>("ShowLists"));
        await WaitAsync(() => Part<TextBox>("ListName").IsEnabled && Part<Border>("LibraryPanel").Visibility == Visibility.Visible,
            "open destination lists");
        Part<TextBox>("ListName").Text = "Monthly delivery";
        await WaitAsync(() => Part<Button>("SaveList").IsEnabled, "save destinations");
        SmokeInvoke(Part<Button>("SaveList"));
        await WaitAsync(() => Part<ComboBox>("Saved").Items.Count == 1 && Part<Button>("ShowLists").IsEnabled,
            "persist a list of two folders");
        SmokeAssert(!dialog.IsPrimaryButtonEnabled && !File.Exists(Document(a)) && !File.Exists(Document(b)), "Saving copied files");
        dialog.Hide();
        await opening;
        opening = _commands.RunAppCommandAsync("transfer-to");
        dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy or move to");
        SmokeInvoke(Part<Button>("ShowLists"));
        await WaitAsync(() => Part<Button>("UseList").IsEnabled && Part<Border>("LibraryPanel").Visibility == Visibility.Visible,
            "reload saved destinations");
        SmokeAssert(Part<TextBlock>("ListPaths").Text == a + "\n" + b, "List preview dropped a destination");
        await Task.Delay(260);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "destination-lists.png"));
        SmokeInvoke(Part<Button>("UseList"));
        await WaitAsync(() => dialog.IsPrimaryButtonEnabled && Part<TextBlock>("Heading").Text == "2 destinations",
            "add saved destinations");
        SmokeAssert(!File.Exists(Document(a)) && !File.Exists(Document(b)), "Adding a list started a transfer before review");
        SmokeInvoke(Part<Button>("Estimate"));
        await WaitAsync(() => Part<TextBlock>("Message").Text.Contains("combined", StringComparison.Ordinal)
            && dialog.IsPrimaryButtonEnabled, "free space for both copies");
        var cards = Part<StackPanel>("Targets");
        SmokeAssert(!SmokeDescendants<TextBlock>(cards).Any(text => text.Text.Contains("Could not estimate")), "Copy estimates failed");
        await Task.Delay(260);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "transfer-destinations.png"));

        // The second folder is replaced while the prompt is open. No job may start.
        Directory.Move(b, Path.Combine(folder.FullName, "Old review"));
        Directory.CreateDirectory(b);
        Submit();
        await WaitAsync(() => Part<TextBlock>("Message").Text.Contains("destination changed"), "replaced destination");
        SmokeAssert(!File.Exists(Document(a)) && !File.Exists(Document(b)), "Partial submission after replacement");
        SmokeInvoke(SmokeDescendants<Button>(cards).Last());
        await WaitAsync(() => cards.Children.Count == 1, "remove replaced folder");
        await AddAsync(b, "2 destinations");
        Submit();
        await opening.WaitAsync(TimeSpan.FromSeconds(18));
        foreach (var place in new[] { source, a, b })
            SmokeAssert(await File.ReadAllTextAsync(Document(place)) == body, "Copy differs at " + place);

        await workspace.Undo.UndoAsync();
        SmokeAssert(File.Exists(Document(a)) != File.Exists(Document(b)), "Undo affected more than one job");
        await workspace.Undo.UndoAsync();
        SmokeAssert(File.Exists(Document(source)) && !File.Exists(Document(a)) && !File.Exists(Document(b)),
            "The two copy Undo steps did not restore the original layout");

        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Path == Document(source), "source for move");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.ToHashSet());
        opening = _commands.RunAppCommandAsync("transfer-to");
        dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Copy or move to");
        SmokeInvoke(Part<Button>("ShowLists"));
        await WaitAsync(() => Part<Button>("UseList").IsEnabled && Part<Border>("LibraryPanel").Visibility == Visibility.Visible,
            "review before removing list");
        SmokeInvoke(Part<Button>("UseList"));
        await WaitAsync(() => Part<TextBlock>("ListStatus").Text.Contains("destination changed"), "block stale saved destination");
        SmokeAssert(Part<StackPanel>("Targets").Children.Count == 0, "A partially valid list was added");
        SmokeInvoke(Part<Button>("DeleteList"));
        await WaitAsync(() => Part<Grid>("Removal").Visibility == Visibility.Visible, "confirm list removal");
        SmokeInvoke(Part<Button>("RemoveList"));
        await WaitAsync(() => Part<ComboBox>("Saved").Items.Count == 0 && Part<Button>("ShowLists").IsEnabled, "remove saved list");
        SmokeAssert(Directory.Exists(a) && Directory.Exists(b), "Removing a list changed the folders");
        SmokeInvoke(Part<Button>("ShowLists"));
        await WaitAsync(() => Part<TextBox>("Address").IsEnabled && Part<Border>("LibraryPanel").Visibility == Visibility.Collapsed,
            "return to places");
        Part<RadioButton>("Move").IsChecked = true;
        await AddAsync(a, "1 destination");
        SmokeAssert(!Part<TextBox>("Address").IsEnabled && dialog.PrimaryButtonText == "Move here", "Move allowed additional folders");
        Submit();
        await opening.WaitAsync(TimeSpan.FromSeconds(18));
        SmokeAssert(!File.Exists(Document(source)) && await File.ReadAllTextAsync(Document(a)) == body, "Move failed");
        await workspace.Undo.UndoAsync();
        SmokeAssert(!File.Exists(Document(a)) && await File.ReadAllTextAsync(Document(source)) == body, "Move Undo failed");
        results.Add(new { scenario = "transfer-destinations", copies = 2, estimates = 2, savedList = true, staleListRejected = true, replacedFolderBlocked = true, moves = 1, undo = 3 });
    }
}
#endif
