#if DEBUG
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeWorkflowsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var service = workspace.FileOps!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Studio-" + Guid.NewGuid().ToString("N"))).FullName;
        var probe = Path.GetFullPath(Path.Combine(root, @"..\arg-probe\bin\Debug\net10.0\ArgProbe.exe"));
        SmokeAssert(File.Exists(probe), "Build the local argument probe before running the workflow test.");
        var proof = Path.Combine(folder, "invocation.json");
        foreach (var file in new[] { "Ocean & {folder}.JPG", "Sample.png", "Draft.png" })
            await File.WriteAllTextAsync(Path.Combine(folder, file), file);
        workspace.ActivatePane(PaneId.Primary);
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        var workflow = new Workflow
        {
            Name = "Arrange photos",
            Input = WorkflowInput.FolderFiles,
            Pattern = "*.jpg;*.png",
            Exclude = "Draft*",
            Steps = [new(WorkflowAction.Copy, @"Sorted\{ext}"), new(WorkflowAction.Rename, "{index}-{stem}{suffix}"),
                new(WorkflowAction.RunProgram, probe, "--option=A & B\n{paths}", true)],
        };
        try
        {
            await Workflow.SaveAsync(service, workflow);
            const string title = "Custom commands and workflows";
            var editing = _tools.ShowWorkflowsAsync();
            var editor = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            static Button Control(ContentDialog dialog, string name) => SmokeDescendants<Button>(dialog).First(b => b.Name == name);
            var name = (TextBox)editor.FindName("WorkflowName");
            await SmokeWaitAsync(() => name.Text == workflow.Name && editor.IsSecondaryButtonEnabled, "workflow editor");
            ((WorkflowDialog)editor).EditWorkflowScript();
            var script = (TextBox)editor.FindName("ScriptText");
            SmokeAssert(script.Text.Contains("sumafile.workflow.v1"), "The workflow script failed to open.");
            script.Text = WorkflowScript.FormatText(workflow with
            {
                Name = "Organize photos",
                Steps = [workflow.Steps[0] with { When = "size > 0 && !isFolder" },
                    workflow.Steps[1] with { Template = "{=pad(index,3)}-{stem}{suffix}" }, workflow.Steps[2]],
            });
            await Task.Delay(130);
            await SmokeCaptureAsync(editor, Path.Combine(root, "workflow-script.png"));
            SmokeInvoke(Control(editor, "PrimaryButton"));
            await SmokeWaitAsync(() => name.Text == "Organize photos" && editor.PrimaryButtonText == "Preview", "edit workflow script");
            SmokeAssert(((TextBox)editor.FindName("Condition")).Text == "size > 0 && !isFolder" && !File.Exists(proof),
                "Editing a script must preserve the conditions and never launch a program.");
            results.Add(new { scenario = "workflow-script" });
            await Task.Delay(180);
            await SmokeCaptureAsync(editor, Path.Combine(root, "workflows.png"));
            SmokeInvoke(Control(editor, "SecondaryButton"));
            await SmokeWaitAsync(() => ((TextBlock)editor.FindName("Status")).Text.StartsWith("Saved.", StringComparison.Ordinal), "workflow save");
            SmokeCloseDialog(editor);
            await editing;
            SmokeAssert(_tools.Workflows.Any(item => item.Name == name.Text && item.Id == workflow.Id), "Saved workflow missing.");
            var running = _commands.RunAppCommandAsync(workflow.CommandId);
            var review = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            await SmokeWaitAsync(() => review.PrimaryButtonText == "Run", "workflow preview");
            var approval = (CheckBox)review.FindName("Approve");
            SmokeAssert(!review.IsPrimaryButtonEnabled && !File.Exists(proof)
                && !Directory.Exists(Path.Combine(folder, "Sorted")), "The preview approved or ran the workflow.");
            SmokeAssert(((TextBlock)review.FindName("Exact")).Text.Contains("--option=A & B", StringComparison.Ordinal),
                "The review does not show the external program's arguments.");
            await Task.Delay(180);
            await SmokeCaptureAsync(review, Path.Combine(root, "workflows-review.png"));
            approval.IsChecked = true;
            SmokeAssert(review.IsPrimaryButtonEnabled, "Approving the program did not enable Run.");
            SmokeInvoke(Control(review, "PrimaryButton"));
            await running;
            var operation = _transfers.Transfer!.Operations.First(o => o.Title.Contains("Organize photos", StringComparison.Ordinal));
            var status = await operation.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));
            SmokeAssert(status == TransferOperationStatus.Completed, $"Workflow {status}. {operation.ErrorMessage}");
            var arguments = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(proof))!;
            var first = Path.Combine(folder, "001-Ocean & {folder}.JPG");
            var second = Path.Combine(folder, "002-Sample.png");
            SmokeAssert(arguments.SequenceEqual(["--option=A & B", first, second]), "Argument boundaries changed.");
            SmokeAssert(File.ReadAllText(first) == "Ocean & {folder}.JPG" && File.ReadAllText(second) == "Sample.png"
                && File.ReadAllText(Path.Combine(folder, "Draft.png")) == "Draft.png"
                && File.ReadAllText(Path.Combine(folder, @"Sorted\png\Sample.png")) == "Sample.png"
                && File.ReadAllText(Path.Combine(folder, @"Sorted\jpg\Ocean & {folder}.JPG")) == "Ocean & {folder}.JPG",
                "Workflow results did not match preview.");
            results.Add(new { scenario = "workflow-review-approval", steps = 3, arguments = arguments.Length, status = status.ToString() });
        }
        finally { await Workflow.SaveAsync(service, workflow, true); await _tools.ReloadWorkflowsAsync(service); }
    }

    private async Task SmokeWorkflowTriggersAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var service = workspace.FileOps!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Working documents")).FullName;
        var path = Path.Combine(folder, "January.txt");
        await File.WriteAllTextAsync(path, "contract");
        var pinned = new Workflow
        {
            Name = "Create project folders", Trigger = WorkflowTrigger.FolderOpened, TriggerFolder = folder,
            Shortcut = "Ctrl+Alt+J", Input = WorkflowInput.CurrentFolder,
            Steps = [new(WorkflowAction.NewFolder, "Working")],
        };
        var selected = new Workflow
        {
            Name = "Number documents", Trigger = WorkflowTrigger.Selection, Pattern = "*.txt",
            Steps = [new(WorkflowAction.Rename, "{index}-{name}")],
        };
        var arrival = new Workflow
        {
            Name = "Sort incoming documents", Trigger = WorkflowTrigger.NewFile, TriggerFolder = folder,
            Input = WorkflowInput.Selection, Pattern = "*.txt", Steps = [new(WorkflowAction.Copy, "Reviewed")],
        };
        var recipes = new[] { pinned, selected, arrival };
        try
        {
            foreach (var recipe in recipes) await Workflow.SaveAsync(service, recipe);
            await _tools.ReloadWorkflowsAsync(service);
            SmokeAssert(_tools.ActiveWorkflowShortcuts.Contains(pinned.Id), "A saved workflow shortcut was not registered.");
            var editing = _files.FileOperationDialogs.ShowSettingsAsync("Shortcuts");
            await SmokeWaitAsync(() => _files.FileOperationDialogs.OpenSettingsWindow is { IsShown: true }, "show workflow keys");
            var settings = (FrameworkElement)_files.FileOperationDialogs.OpenSettingsWindow!.Content;
            var shortcuts = (ListView)settings.FindName("ShortcutsList");
            var pinnedRow = shortcuts.Items.OfType<ShortcutEditorRow>().Single(item => item.Id == pinned.CommandId);
            SmokeAssert(pinnedRow.ShortcutText == pinned.Shortcut && !pinnedRow.IsEditable, "Workflow key was not visible.");
            shortcuts.SelectedItem = shortcuts.Items.OfType<ShortcutEditorRow>().Single(item => item.Id == "file.rename");
            ((TextBox)settings.FindName("ShortcutRecorderBox")).Text = pinned.Shortcut;
            await SmokeWaitAsync(() => !((Button)settings.FindName("ShortcutAddButton")).IsEnabled
                && ((TextBlock)settings.FindName("ShortcutRecorderStatusText")).Text.Contains(pinned.Name),
                "protect the workflow shortcut from reassignment");
            _files.FileOperationDialogs.CloseSettingsWindow();
            await editing;
            await workspace.NavigatePaneAsync(PaneId.Primary, folder);
            bool Offered(Workflow workflow) => _tools.WorkflowButtons.Children.OfType<Button>()
                .Any(button => button.Tag is string id && id == workflow.CommandId);
            await SmokeWaitAsync(() => Offered(pinned), "folder command");
            workspace.SelectPath(path, PaneId.Primary);
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => Offered(selected), "selection command");
            await SmokeWaitAsync(() => PathRules.PathsEqual(_session.WatchedPath ?? "", folder), "active workflow watch");
            await File.WriteAllTextAsync(Path.Combine(folder, "February.txt"), "updated");
            await SmokeWaitAsync(() => Offered(arrival), "arrival command");
            SmokeAssert(_tools.Arrivals(arrival.Id).SetEquals([Path.Combine(folder, "February.txt")]),
                "The suggested workflow included files other than the arrival.");
            await Task.Delay(150);
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "workflow-buttons.png"));
            var button = _tools.WorkflowButtons.Children.OfType<Button>().Single(b => (string)b.Tag == arrival.CommandId);
            SmokeInvoke(button);
            var preview = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Custom commands and workflows");
            await SmokeWaitAsync(() => preview.PrimaryButtonText == "Run", "workflow button preview");
            SmokeCloseDialog(preview);
            await SmokeWaitAsync(() => !DialogHost.IsDialogOpen, "close workflow button preview");
            SmokeAssert(!Directory.Exists(Path.Combine(folder, "Working")) && !Directory.Exists(Path.Combine(folder, "Reviewed"))
                && File.Exists(path), "A trigger modified files without approval.");
            await workspace.NavigatePaneAsync(PaneId.Primary, Path.Combine(root, "empty"));
            await SmokeWaitAsync(() => !Offered(pinned) && !Offered(arrival) && !Offered(selected), "workflow scope");
            results.Add(new { scenario = "workflow-triggers", offered = 3, unauthorizedChanges = 0 });
        }
        finally
        {
            foreach (var recipe in recipes) await Workflow.SaveAsync(service, recipe, true);
            await _tools.ReloadWorkflowsAsync(service);
        }
    }
}
#endif
