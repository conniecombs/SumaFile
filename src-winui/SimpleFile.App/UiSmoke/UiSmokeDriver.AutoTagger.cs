#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeAutoTaggerAsync(string root, string id, List<object> results)
    {
        var workspace = _session.Workspace!;
        var command = $"plugin:{id}:suggest";
        Task Notice(string text) => SmokeWaitAsync(() => SmokeDescendants<InfoBar>(_window.Content)
            .Any(bar => bar.IsOpen && bar.Message?.Contains(text, StringComparison.Ordinal) == true), text);
        await _commands.RunAppCommandAsync(command);
        await Notice("Choose a SigLIP 2 folder");
        results.Add(new { scenario = "tagger-unconfigured", passed = true });
        if (Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_TAGGER_MODEL") is not { Length: > 0 } model) return;

        var folder = Path.Combine(root, "Photos");
        var cat = Path.Combine(folder, "chelsea.png");
        var dog = Path.Combine(folder, "dog.jpg");
        var bad = Path.Combine(folder, "unreadable.png");
        var original = await File.ReadAllBytesAsync(cat);
        var other = await File.ReadAllBytesAsync(dog);
        Task Setting(string key, string value) =>
            _pluginUi.Plugins!.WriteSettingAsync(id, $"plugin.{id}.{key}", value, default);
        var incomplete = Directory.CreateDirectory(Path.Combine(root, "IncompletePack")).FullName;
        await File.WriteAllTextAsync(Path.Combine(incomplete, "model_quantized.onnx"), "truncated");
        await Setting("model", incomplete);
        await _commands.RunAppCommandAsync(command);
        await Notice("Unknown SigLIP 2 model size");
        await Setting("model", model);
        await workspace.CreateLabelAsync("Cat", "#008060");
        await workspace.CreateLabelAsync("Dog", "#804010");
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 3, "three photo fixtures");
        var important = workspace.AllTags.Single(t => t.Name == "Important").Id;
        await workspace.EditLabelsAsync([cat], [important], "replace");
        _session.SyncFromWorkspace();
        bool Has(string file, params string[] names) =>
            (workspace.FileTags.GetValueOrDefault(file) ?? []).Select(t => t.Name).Order().SequenceEqual(names.Order());
        bool Before() => Has(cat, "Important") && Has(dog) && Has(bad);
        bool After() => Has(cat, "Important", "Cat") && Has(dog, "Dog") && Has(bad);

        async Task Review(string action)
        {
            _selection.SelectAllActiveFileList();
            await SmokeWaitAsync(() => _selection.SelectedPaths is { Length: 3 }, "photo selection");
            var running = _commands.RunAppCommandAsync(command);
            var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Review image labels", timeoutSeconds: 45);
            try
            {
                await Task.Delay(550);
                var boxes = SmokeDescendants<CheckBox>(dialog).ToArray();
                SmokeAssert(!dialog.IsPrimaryButtonEnabled && boxes.All(b => b.IsChecked == false), "Review must start unchecked.");
                var text = SmokeDescendants<TextBlock>(dialog).Select(t => t.Text).ToArray();
                SmokeAssert(text.Contains("Could not open or decode this image."), "Missing the corrupt image warning.");
                if (action == "unknown")
                {
                    SmokeAssert(boxes.Length == 0 && text.Any(t => t.Contains("(no matching label)", StringComparison.Ordinal)),
                        "A suggestion without a library match became writable.");
                    SmokeCloseDialog(dialog);
                }
                else if (action == "threshold")
                {
                    SmokeAssert(boxes.Length == 0 && text.Count(t => t == "No label met the minimum score.") == 2,
                        "The score floor was ignored.");
                    SmokeCloseDialog(dialog);
                }
                else
                {
                    CheckBox Choice(string prefix) => boxes.Single(b => AutomationProperties.GetName(b).StartsWith(prefix, StringComparison.Ordinal));
                    Choice("chelsea.png, Cat ").IsChecked = true;
                    Choice("dog.jpg, Dog ").IsChecked = true;
                    SmokeAssert(dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Add checked (2)", "Wrong review count.");
                    if (action == "cancel") SmokeCloseDialog(dialog);
                    else
                    {
                        if (action == "changed") await File.WriteAllBytesAsync(cat, other);
                        if (action == "apply")
                        {
                            await Task.Delay(300);
                            await SmokeCaptureAsync(dialog, Path.Combine(root, "marketplace-suggest-result.png"));
                        }
                        SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
                    }
                }
                await running;
            }
            finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        }

        await Setting("labels", "Feline=Cat, Canine=Dog");
        await Setting("floor", "0");
        await Review("unknown");
        SmokeAssert(workspace.AllTags.All(t => t.Name is not ("Feline" or "Canine")) && Before(), "Review created unknown labels.");
        await Setting("labels", "Cat, Dog, Bird, Flower, Beach, Mountain, Forest, Sunset, Car, Building, Food, Coffee, Portrait, Snow, Boat, Bicycle");
        await Setting("floor", "1000");
        await Review("threshold");
        await Setting("floor", "1");
        await Review("cancel");
        SmokeAssert(Before(), "Cancel changed labels.");
        try
        {
            await Review("changed");
            await Notice("A selected image changed");
            SmokeAssert(Before(), "A stale photo review wrote labels.");
        }
        finally { await File.WriteAllBytesAsync(cat, original); }
        await Review("apply");
        await Notice("Updated labels on 2 file");
        SmokeAssert(After(), "The checked labels did not match the files.");
        var source = workspace.CaptureSelectionSource(PaneId.Primary);
        var preview = await source.PreviewAsync(new("*", When: "hasLabel('Cat') && hasLabel('Important')"), IndexRanges.Empty);
        SmokeAssert(preview.Paths.SequenceEqual([cat]), "Native label search could not find the tagged photo.");
        await Review("repeat");
        await Notice("already present");
        await _files.UndoLastAsync();
        SmokeAssert(Before(), "One Undo did not restore both original label sets.");
        await _files.RedoLastAsync();
        SmokeAssert(After(), "Redo did not restore both reviewed label sets.");
        // Stay within the disposable fixture. Exercise the local path only, never the network.
        var manage = _commands.RunAppCommandAsync($"plugin:{id}:models");
        var manager = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Manage image models");
        await Task.Delay(520);
        SmokeAssert(manager.IsPrimaryButtonEnabled && manager.PrimaryButtonText == "Verify and use", "Wrong default model action.");
        await SmokeCaptureAsync(manager, Path.Combine(root, "marketplace-models.png"));
        SmokeInvoke(SmokeDialogButton(manager, "PrimaryButton"));
        await manage;
        await Notice("verified and selected");

        await _files.UndoLastAsync();
        SmokeAssert(Before(), "The original state was not restored for folder testing.");
        await _commands.RunAppCommandAsync($"plugin:{id}:auto-folder");
        await Notice("Enable automatic tagging commands");
        async Task FolderRun(string name, bool allow, bool pause = false)
        {
            var request = _commands.RunAppCommandAsync($"plugin:{id}:{name}");
            var consent = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Allow folder labeling?");
            await Task.Delay(520);
            if (!allow) SmokeCloseDialog(consent);
            else
            {
                SmokeInvoke(SmokeDialogButton(consent, "PrimaryButton"));
                if (name != "auto-folder")
                {
                    var review = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Review image labels", timeoutSeconds: 45);
                    await Task.Delay(520);
                    SmokeAssert(review.CloseButtonText == "Pause" && review.SecondaryButtonText == "Skip group",
                        "Missing folder controls.");
                    if (pause) SmokeCloseDialog(review);
                    else SmokeInvoke(SmokeDialogButton(review, "SecondaryButton"));
                }
            }
            await request;
        }
        await FolderRun("folder", false);
        await FolderRun("folder", true, true);
        await Notice("Paused after");
        await FolderRun("resume", true);
        await Notice("Updated 0, unreadable 1");
        SmokeAssert(Before(), "Decline, pause or skip edited labels.");
        await Setting("automatic", "true");
        await Setting("autoFloor", "1");
        await Setting("margin", "0");
        await Setting("labels", "Cat=cat|kitten, Dog=dog|puppy");
        await FolderRun("auto-folder", true);
        await Notice("Updated 2, unreadable 1");
        SmokeAssert(After(), "Automatic mode changed an unrelated label.");
        await _files.UndoLastAsync();
        SmokeAssert(Before(), "Folder labeling was not undoable.");
        await _files.RedoLastAsync();
        SmokeAssert(After(), "Folder labeling was not redoable.");
        results.Add(new { scenario = "tagger-folder", localModel = true, automatic = true, decline = true,
            pause = true, resume = true, skip = true, undo = true, redo = true, passed = true });

        // The Pet aliases deliberately give a second label the same strong match.
        // A multi-label run must still apply the score floor to each candidate.
        await workspace.CreateLabelAsync("Pet", "#405080");
        await Setting("labels", "Cat=cat|kitten, Dog=dog|puppy, Pet=cat|kitten|dog|puppy");
        await Setting("autoLimit", "2");
        await Setting("autoFloor", "1000");
        await FolderRun("auto-folder", true);
        SmokeAssert(After(), "A label below the automatic threshold was added.");
        await Setting("autoFloor", "1");
        await FolderRun("auto-folder", true);
        await Notice("Updated 2, unreadable 1");
        SmokeAssert(Has(cat, "Important", "Cat", "Pet") && Has(dog, "Dog", "Pet") && Has(bad),
            "Multiple automatic labels did not preserve existing labels.");
        await _files.UndoLastAsync();
        SmokeAssert(After(), "Undo removed an existing label.");
        results.Add(new { scenario = "tagger-multiple-labels", limit = 2, threshold = true, undo = true, passed = true });
        var finalCat = await File.ReadAllBytesAsync(cat);
        var finalDog = await File.ReadAllBytesAsync(dog);
        SmokeAssert(original.SequenceEqual(finalCat) && other.SequenceEqual(finalDog),
            "An image was modified.");
        results.Add(new { scenario = "tagger-photo-review", images = 2, corrupt = 1,
            invalidPack = true, missingLabels = true, threshold = true,
            cancel = true, stale = true, search = true, repeat = true, undo = true, redo = true, originals = true, passed = true });
    }
}
#endif
