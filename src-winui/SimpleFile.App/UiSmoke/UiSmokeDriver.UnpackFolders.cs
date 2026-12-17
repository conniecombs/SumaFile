#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// "Unpack folder here" for two folders that both hold <c>cover.txt</c>, through the window's own question and
    /// the real file service. The question is shown, its three answers and their names for a screen reader are
    /// checked, Unpack is pressed on the first answer, and then the unpack is undone and redone.
    /// </summary>
    private async Task SmokeUnpackFoldersAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        var place = Path.Combine(root, "unpack");
        var album1 = Path.Combine(place, "Album 1");
        var album2 = Path.Combine(place, "Album 2");
        Directory.CreateDirectory(album1);
        Directory.CreateDirectory(album2);
        await File.WriteAllTextAsync(Path.Combine(album1, "cover.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(album1, "a.txt"), "a");
        await File.WriteAllTextAsync(Path.Combine(album2, "cover.txt"), "two");
        string[] Names() => [.. Directory.EnumerateFileSystemEntries(place).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

        UnpackCollisions? asked = null;
        var unpacking = workspace.UnpackFoldersAsync(
            [album1, album2],
            collisions =>
            {
                asked = collisions;
                return PluginUiDispatch.RunAsync(_window.DispatcherQueue, () => _files.AskAboutUnpackCollisionsAsync(2, collisions));
            });
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot!, UnpackText.Title(2));
        var answers = SmokeDescendants<RadioButtons>(dialog).Single();
        SmokeAssert(answers.Items.Count == 3, $"The question has {answers.Items.Count} answers");
        SmokeAssert(answers.SelectedIndex == 0, "The folder's name in front is not the answer that is selected");
        SmokeAssert(asked is not null, "The question was shown before anything asked it");
        var spoken = answers.Items.OfType<RadioButton>().Select(option => AutomationProperties.GetName(option)).ToArray();
        var expected = Enum.GetValues<UnpackCollisionAnswer>().Select(answer => UnpackText.OptionSpoken(answer, asked!)).ToArray();
        SmokeAssert(spoken.SequenceEqual(expected), "The answers' names for a screen reader: " + string.Join(" | ", spoken));
        SmokeAssert(AutomationProperties.GetName(answers) == UnpackText.Question(asked!), "The group of answers has no name");
        await SmokeCaptureAsync(dialog, Path.Combine(root, "unpack-question.png"));
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        var outcome = await unpacking;

        SmokeAssert(
            Names().SequenceEqual(["Album 1 - cover.txt", "Album 2 - cover.txt", "a.txt"]),
            "After the unpack the folder holds " + string.Join(", ", Names()));
        SmokeAssert(outcome.Remaining.Count == 0 && outcome.Moved == 3 && UnpackText.Result(outcome) is null,
            $"The unpack reports {outcome}");
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(place, "Album 2 - cover.txt")) == "two", "A cover went to the wrong name");
        SmokeAssert(workspace.Undo.NextUndoDescription == UnpackText.Title(2), $"The Undo step is '{workspace.Undo.NextUndoDescription}'");

        await workspace.Undo.UndoAsync();
        SmokeAssert(Names().SequenceEqual(["Album 1", "Album 2"]), "After Undo the folder holds " + string.Join(", ", Names()));
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(album1, "cover.txt")) == "one"
            && await File.ReadAllTextAsync(Path.Combine(album2, "cover.txt")) == "two"
            && File.Exists(Path.Combine(album1, "a.txt")),
            "Undo did not put every file back into its folder under its own name");

        await workspace.Undo.RedoAsync();
        SmokeAssert(
            Names().SequenceEqual(["Album 1 - cover.txt", "Album 2 - cover.txt", "a.txt"]),
            "After Redo the folder holds " + string.Join(", ", Names()));

        results.Add(new { scenario = "unpack-folders", answers = spoken, passed = true });
    }
}
#endif
