using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class WorkflowDialog : ContentDialog
{
    private readonly FileOperationService _settings;
    private readonly Func<string?, Task<string?>> _chooseFolder;
    private readonly Func<Task<string?>> _chooseProgram;
    private readonly Func<string?, Task<string?>> _chooseFile;
    private bool _importScript;
    private readonly IReadOnlyList<KeyboardShortcutAssignment> _assignments;
    private readonly WorkflowContext _context;
    private IReadOnlyList<Workflow> _library = [];
    private readonly List<WorkflowStep> _steps = [];
    private Guid _id;
    private int _index = -1;
    private bool _loading, _closed, _removing;
    private WorkflowPlan? _plan;
    private CancellationTokenSource? _work;
    private WorkflowAction CurrentAction => (WorkflowAction)Math.Max(0, Action.SelectedIndex);
    internal WorkflowPlan? Accepted { get; private set; }
    internal bool AllowsPrograms { get; private set; }

    internal WorkflowDialog(XamlRoot root, FileOperationService settings, WorkflowContext context,
        Func<string?, Task<string?>> chooseFolder, Func<Task<string?>> chooseProgram, Func<string?, Task<string?>> chooseFile, string? commandId,
        IReadOnlyList<KeyboardShortcutAssignment> assignments)
    {
        _settings = settings;
        _chooseFolder = chooseFolder;
        _chooseProgram = chooseProgram;
        _chooseFile = chooseFile;
        _assignments = assignments;
        _context = context;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 135, 356, 880);
        Body.Height = Math.Clamp(root.Size.Height - 220, 320, 620);
        if (Body.Width < 655)
        {
            Grid.SetColumn(StepEditor, 0);
            Grid.SetRow(StepEditor, 1);
            RightWidth.Width = new GridLength(0);
            StepsGrid.ColumnSpacing = 0;
        }
        Input.ItemsSource = new[] { "Selected items", "Files in this folder", "Current folder" };
        Action.ItemsSource = Enum.GetValues<WorkflowAction>().Select(kind => new WorkflowStep(kind, "").Verb).ToArray();
        Placeholders.Text = "Use {folder}, {other} or {parent} for folders. Use {path}, {name}, {stem}, {suffix}, {ext} or {index} for each item. " +
            "Use {modified}, {created}, {bytes}, {rating}, {note} and {sha256} for original file data. Reading a hash reads the full file. " +
            "Dates use {date}, {year} and {month}. Double a brace to keep it as text.";
        PreviewLines.SelectionChanged += (_, _) => Exact.Text = (PreviewLines.SelectedItem as WorkflowLine)?.Preview ?? "";
        Opened += async (_, _) => await WorkAsync(async token =>
        {
            await RefreshAsync(token);
            var saved = _library.FirstOrDefault(w => w.CommandId == commandId);
            Load(saved ?? _library.FirstOrDefault() ?? Example("copy"));
            if (commandId == null) return;
            if (saved == null) throw new InvalidDataException("This workflow is no longer available.");
            await PreviewAsync(token);
        });
        Closed += (_, _) => { _closed = true; _work?.Cancel(); };
    }

    private async Task WorkAsync(Func<CancellationToken, Task> action)
    {
        if (_closed || _work != null) return;
        using var work = new CancellationTokenSource();
        _work = work;
        Busy.Visibility = Visibility.Visible;
        Editor.IsEnabled = IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        CloseButtonText = "Stop";
        try { await action(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { Say("Stopped."); }
        catch (Exception ex) { Say(ex.Message); }
        finally
        {
            _work = null;
            if (!_closed)
            {
                Busy.Visibility = Visibility.Collapsed;
                Editor.IsEnabled = IsSecondaryButtonEnabled = true;
                CloseButtonText = "Close";
                EnableRun();
            }
        }
    }

    private void Say(string message)
    {
        Status.Text = message;
        ToolTipService.SetToolTip(Status, message);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        _library = await Workflow.LoadAsync(_settings, token);
        _loading = true;
        Library.ItemsSource = _library.Select(item => item.Name).ToArray();
        _loading = false;
    }

    private static Workflow Example(string key) => key switch
    {
        "folders" => new() { Name = "Create project folders", Input = WorkflowInput.CurrentFolder,
            Steps = [new(WorkflowAction.NewFolder, "Originals"), new(WorkflowAction.NewFolder, "Working"), new(WorkflowAction.NewFolder, "Exports")] },
        "year" => new() { Name = "Organize photos by year", Input = WorkflowInput.FolderFiles,
            Pattern = "*.jpg;*.jpeg;*.png;*.heic;*.webp",
            Steps = [new(WorkflowAction.Copy, @"Photos\{=date(modified, 'yyyy')}\{=date(modified, 'MM')}") { When = "size > 0" }] },
        "hash" => new() { Name = "Copy SHA-256 list",
            Steps = [new(WorkflowAction.Clipboard, "{sha256}  {name}") { When = "!isFolder" }] },
        "names" => new() { Name = "Copy filenames", Steps = [new(WorkflowAction.Clipboard, "{name}")] },
        "photos" => new() { Name = "Number selected photos", Pattern = "*.jpg;*.jpeg;*.png;*.heic;*.webp",
            Steps = [new(WorkflowAction.Rename, "{date}-{index}-{stem}{suffix}")] },
        "program" => new() { Name = "Open in a program", Steps = [new(WorkflowAction.RunProgram, "", "{paths}")] },
        "copy" => new() { Name = "Copy files by extension", Input = WorkflowInput.FolderFiles,
            Steps = [new(WorkflowAction.Copy, @"Sorted\{ext}")] },
        _ => new() { Name = "New workflow", Steps = [new(WorkflowAction.Copy, "{other}")] },
    };

    private void Load(Workflow workflow)
    {
        _loading = true;
        _id = workflow.Id;
        Library.SelectedIndex = _library.ToList().FindIndex(w => w.Id == _id);
        Remove.IsEnabled = Library.SelectedIndex >= 0;
        ResetDelete();
        WorkflowName.Text = workflow.Name;
        Input.SelectedIndex = (int)workflow.Input;
        Include.Text = workflow.Pattern;
        Exclude.Text = workflow.Exclude;
        Shortcut.Text = workflow.Shortcut;
        TriggerFolder.Text = workflow.TriggerFolder;
        Trigger.SelectedIndex = (int)workflow.Trigger;
        DescribeTrigger();
        _steps.Clear();
        _steps.AddRange(workflow.Steps);
        _loading = false;
        ShowSteps(0);
        InputDescription();
        Say(_context.Folder);
    }

    private void OnTrigger(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading && Trigger.SelectedIndex == (int)WorkflowTrigger.FolderOpened && string.IsNullOrWhiteSpace(TriggerFolder.Text))
            TriggerFolder.Text = _context.Folder;
        DescribeTrigger();
    }

    private void DescribeTrigger()
    {
        var mode = (WorkflowTrigger)Trigger.SelectedIndex;
        TriggerScope.Visibility = mode is WorkflowTrigger.FolderOpened or WorkflowTrigger.Selection or WorkflowTrigger.NewFile
            ? Visibility.Visible : Visibility.Collapsed;
        TriggerHelp.Text = mode switch
        {
            WorkflowTrigger.NewFile => "When a matching file arrives, Selection previews up to 1,000 arrivals. Folder files also includes earlier matches. Leaving clears the suggestion.",
            WorkflowTrigger.Selection => "A matching selected name shows this button. The include and exclude patterns above control which names match.",
            WorkflowTrigger.FolderOpened => "The button appears in this location and its subfolders. A shortcut works in any local pane.",
            _ => "Shortcuts and buttons open a preview. They never run a saved command without your review.",
        };
    }

    private void OnUseCurrent(object sender, RoutedEventArgs e) => TriggerFolder.Text = _context.Folder;

    private void OnTriggerBrowse(object sender, RoutedEventArgs e) => _ = WorkAsync(async token =>
    {
        var path = await _chooseFolder(TriggerFolder.Text);
        if (path is not null && !token.IsCancellationRequested) TriggerFolder.Text = path;
    });

    private void InputDescription()
    {
        if (Include is null || Exclude is null || InputHint is null) return;
        var input = (WorkflowInput)Input.SelectedIndex;
        Include.IsEnabled = Exclude.IsEnabled = input != WorkflowInput.CurrentFolder;
        InputHint.Text = input switch
        {
            WorkflowInput.FolderFiles => "Visible files directly in this folder. Separate patterns with a semicolon. Hidden and system files, links and subfolders are skipped.",
            WorkflowInput.CurrentFolder => "Use the open folder itself, for example to create a project structure or launch a program.",
            _ => $"{_context.Selected.Count:N0} selected. Separate filename patterns with a semicolon. Existing files are never overwritten by file steps.",
        };
    }

    private void ShowSteps(int index)
    {
        _loading = true;
        _index = index;
        StepList.Items.Clear();
        for (var i = 0; i < _steps.Count; i++)
            StepList.Items.Add(new TextBlock { Text = StepTitle(i), TextTrimming = TextTrimming.CharacterEllipsis });
        StepList.SelectedIndex = index;
        StepList.ScrollIntoView(StepList.Items[index]);
        _loading = false;
        ShowStep(index);
    }

    private string StepTitle(int index) => $"{index + 1}.   {_steps[index].Label}";

    private void SaveStep()
    {
        if (_loading || _index < 0 || _index >= _steps.Count) return;
        _steps[_index] = new(CurrentAction, StepValue.Text, Arguments.Text, Wait.IsChecked == true, Each.IsChecked == true)
            { When = Condition.Text.Trim() };
        if (StepList.Items[_index] is TextBlock label) label.Text = StepTitle(_index);
    }

    private void ShowStep(int index)
    {
        _loading = true;
        _index = index;
        var step = _steps[index];
        Action.SelectedIndex = (int)step.Action;
        StepValue.Text = step.Template;
        Arguments.Text = step.Arguments;
        Condition.Text = step.When;
        Wait.IsChecked = step.Wait;
        Each.IsChecked = step.Each;
        Up.IsEnabled = index > 0;
        Down.IsEnabled = index < _steps.Count - 1;
        Discard.IsEnabled = _steps.Count > 1;
        _loading = false;
        DescribeAction();
    }

    private void DescribeAction()
    {
        var kind = CurrentAction;
        var program = kind == WorkflowAction.RunProgram;
        StepValue.Header = kind switch
        {
            WorkflowAction.Rename => "New name including extension",
            WorkflowAction.Clipboard => "Text per item",
            WorkflowAction.RunProgram => "Executable",
            _ => "Destination folder",
        };
        ActionHint.Text = kind switch
        {
            WorkflowAction.Rename => "Use {stem}-{index}{suffix} to keep the extension. The next step uses the new name.",
            WorkflowAction.NewFolder => "Missing folders are created. Existing folders are kept. Relative paths start in the open folder.",
            WorkflowAction.Copy => "Missing folders are created. The next step uses the originals.",
            WorkflowAction.Move => "Missing folders are created. The next step uses the moved items.",
            WorkflowAction.Clipboard => "Each matching item adds a line to the clipboard. Use {path} for the full path.",
            _ => "Choose a local .exe. Use {paths} on a line by itself to pass all items as separate arguments. Do not save passwords here.",
        };
        ProgramOptions.Visibility = program ? Visibility.Visible : Visibility.Collapsed;
        Browse.Visibility = kind is WorkflowAction.Rename or WorkflowAction.Clipboard ? Visibility.Collapsed : Visibility.Visible;
    }

    private Workflow Read()
    {
        SaveStep();
        return new Workflow { Id = _id, Name = WorkflowName.Text, Input = (WorkflowInput)Input.SelectedIndex,
            Pattern = Include.Text, Exclude = Exclude.Text, Steps = [.. _steps],
            Shortcut = Shortcut.Text, Trigger = (WorkflowTrigger)Trigger.SelectedIndex,
            TriggerFolder = TriggerScope.Visibility == Visibility.Visible ? TriggerFolder.Text : "" }.Checked();
    }

    private void OnLibrary(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading && Library.SelectedIndex >= 0) Load(_library[Library.SelectedIndex]);
    }

    private void OnStep(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || StepList.SelectedIndex < 0) return;
        SaveStep();
        ShowStep(StepList.SelectedIndex);
    }

    private void OnAction(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || _index < 0) return;
        StepValue.Text = CurrentAction switch
        {
            WorkflowAction.Rename => "{stem}-{index}{suffix}",
            WorkflowAction.Clipboard => "{path}",
            WorkflowAction.RunProgram => "",
            WorkflowAction.NewFolder => "New folder",
            _ => "{other}",
        };
        Arguments.Text = CurrentAction == WorkflowAction.RunProgram ? "{paths}" : "";
        Each.IsChecked = Wait.IsChecked = false;
        SaveStep();
        DescribeAction();
    }

    private void OnEdited(object sender, RoutedEventArgs args) => SaveStep();
    private void OnInput(object sender, SelectionChangedEventArgs args) => InputDescription();
    private void OnNew(object sender, RoutedEventArgs args) => Load(Example("new"));
    private void OnExample(object sender, RoutedEventArgs args) => Load(Example((string)((MenuFlyoutItem)sender).Tag));
    private void OnDuplicate(object sender, RoutedEventArgs args)
    {
        SaveStep();
        Load(new Workflow { Name = WorkflowName.Text + " copy", Input = (WorkflowInput)Input.SelectedIndex,
            Pattern = Include.Text, Exclude = Exclude.Text, Steps = [.. _steps] });
    }

    private void OnAdd(object sender, RoutedEventArgs args)
    {
        if (_steps.Count >= 24) { Say("This workflow already has 24 steps."); return; }
        SaveStep();
        _steps.Add(new(WorkflowAction.Clipboard, "{path}"));
        ShowSteps(_steps.Count - 1);
    }

    private void OnUp(object sender, RoutedEventArgs args) => MoveStep(-1);
    private void OnDown(object sender, RoutedEventArgs args) => MoveStep(1);
    private void MoveStep(int direction)
    {
        SaveStep();
        var next = _index + direction;
        (_steps[_index], _steps[next]) = (_steps[next], _steps[_index]);
        ShowSteps(next);
    }

    private void OnDiscard(object sender, RoutedEventArgs args)
    {
        if (_steps.Count <= 1) return;
        _steps.RemoveAt(_index);
        ShowSteps(Math.Min(_steps.Count - 1, _index));
    }

    private async void OnBrowse(object sender, RoutedEventArgs args)
    {
        try
        {
            var path = CurrentAction == WorkflowAction.RunProgram ? await _chooseProgram() : await _chooseFolder(_context.Folder);
            if (!_closed && path != null) { StepValue.Text = path; SaveStep(); }
        }
        catch (Exception ex) { Say(ex.Message); }
    }

    private void ResetDelete() { _removing = false; Remove.Content = "Delete"; }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (Library.SelectedIndex < 0) return;
        if (!_removing)
        {
            _removing = true;
            Remove.Content = "Confirm delete";
            Say("Delete this saved workflow? Your files will be left in place.");
            return;
        }
        _ = WorkAsync(async token =>
        {
            await Workflow.SaveAsync(_settings, _library[Library.SelectedIndex], true, token);
            await RefreshAsync(token);
            Load(_library.FirstOrDefault() ?? Example("copy"));
            Say("Workflow removed.");
        });
    }

    private void DisplayScript(string text, bool importing)
    {
        _importScript = importing;
        ScriptText.Text = text;
        ScriptHint.Text = importing
            ? "Review the imported steps, paths and external programs. This opens as a new workflow with no shortcuts."
            : "Edit the fields and steps as JSON. Use the same conditions and formulas as in the editor.";
        Editor.Visibility = Visibility.Collapsed;
        ScriptPanel.Visibility = Visibility.Visible;
        PrimaryButtonText = "Use script";
        SecondaryButtonText = "Discard edits";
        Say(importing ? "Nothing has been saved or run." : "Edit this workflow");
        ScriptText.Focus(FocusState.Programmatic);
    }

    private void CloseScript()
    {
        ScriptPanel.Visibility = Visibility.Collapsed;
        ScriptText.Text = "";
        Editor.Visibility = Visibility.Visible;
        PrimaryButtonText = "Preview";
        SecondaryButtonText = "Save";
        Say(_context.Folder);
    }

    private void OnScript(object sender, RoutedEventArgs e) => EditWorkflowScript();

    internal void EditWorkflowScript()
    {
        try { DisplayScript(WorkflowScript.FormatText(Read()), false); }
        catch (Exception ex) { Say(ex.Message); }
    }

    private void OnImportScript(object sender, RoutedEventArgs e) => _ = WorkAsync(async token =>
    {
        if (await _chooseFile(null) is not { } path) return;
        var text = await Task.Run(() => WorkflowScript.Read(path, token), token);
        token.ThrowIfCancellationRequested();
        DisplayScript(text, true);
    });

    private void OnExportScript(object sender, RoutedEventArgs e) => _ = WorkAsync(async token =>
    {
        var definition = Read();
        Say("Choose a folder for the JSON script. It includes program paths and arguments.");
        if (await _chooseFolder(null) is not { } folder) return;
        var path = await Task.Run(() => WorkflowScript.Export(folder, definition, token), token);
        Say($"Exported {path}");
    });

    private async Task PreviewAsync(CancellationToken token)
    {
        var definition = Read();
        Say("Checking files and destinations…");
        var preview = await Task.Run(() => WorkflowPlan.Build(definition, _context, token), token);
        token.ThrowIfCancellationRequested();
        _plan = preview;
        var labels = preview.Steps.Select((step, i) => $"{i + 1}.  {step.Label}").ToList();
        if (preview.Launches > 0) labels.Insert(0, preview.Launches == 1
            ? "Review the program and its arguments" : $"Review {preview.Launches:N0} program launches and arguments");
        ReviewSteps.ItemsSource = labels;
        ReviewSteps.SelectedIndex = 0;
        Summary.Text = $"{preview.Name}  ·  {preview.Count:N0} input items  ·  {preview.Operations:N0} actions";
        Editor.Visibility = Visibility.Collapsed;
        Review.Visibility = Visibility.Visible;
        Approve.IsChecked = false;
        Approve.Visibility = preview.Launches > 0 ? Visibility.Visible : Visibility.Collapsed;
        Approve.Content = "I approve running the listed programs with these arguments.";
        Safety.Text = "File steps stop on a conflict. Undo is recorded in steps. Cancelling stops later steps." +
            (preview.Launches > 0 ? " Programs run under your account and can change files. Undo cannot reverse those changes." : "");
        PrimaryButtonText = "Run";
        SecondaryButtonText = "Edit";
        var programs = preview.Steps.Where(s => s.Step.Action == WorkflowAction.RunProgram)
            .Select(s => s.Lines[0].Source).Distinct();
        Say(preview.Launches > 0 ? string.Join("  ·  ", programs) : "Choose a step above to inspect its exact actions.");
    }

    private void OnReviewStep(object sender, SelectionChangedEventArgs args)
    {
        if (_plan == null || ReviewSteps.SelectedIndex < 0) return;
        var index = ReviewSteps.SelectedIndex - (_plan.Launches > 0 ? 1 : 0);
        PreviewLines.ItemsSource = index < 0
            ? _plan.Steps.Where(s => s.Step.Action == WorkflowAction.RunProgram).SelectMany(s => s.Lines).ToArray()
            : _plan.Steps[index].Lines;
        Approve.IsEnabled = index < 0 || Approve.IsChecked == true;
        PreviewLines.SelectedIndex = 0;
    }

    private void OnApproval(object sender, RoutedEventArgs args) => EnableRun();
    private void EnableRun() => IsPrimaryButtonEnabled = _work == null && (_plan is not { Launches: > 0 } || Approve.IsChecked == true);

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (ScriptPanel.Visibility == Visibility.Visible)
        {
            args.Cancel = true;
            try
            {
                var recipe = WorkflowScript.Parse(ScriptText.Text);
                if (!_importScript) recipe = recipe with { Id = _id, Shortcut = Shortcut.Text,
                    Trigger = (WorkflowTrigger)Trigger.SelectedIndex, TriggerFolder = TriggerFolder.Text };
                CloseScript();
                Load(recipe);
                Say(recipe.Steps.Any(step => step.Action == WorkflowAction.RunProgram)
                    ? "This workflow starts external programs. Check each path and argument before use."
                    : "Script loaded. Preview to check each action or save this workflow.");
            }
            catch (Exception ex) { Say(ex.Message); }
            return;
        }
        if (_plan != null && IsPrimaryButtonEnabled)
        {
            Accepted = _plan;
            AllowsPrograms = Approve.IsChecked == true;
            return;
        }
        args.Cancel = true;
        _ = WorkAsync(PreviewAsync);
    }

    private void OnSecondary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (ScriptPanel.Visibility == Visibility.Visible) { CloseScript(); return; }
        if (_plan != null)
        {
            _plan = null;
            Editor.Visibility = Visibility.Visible;
            Review.Visibility = Visibility.Collapsed;
            PreviewLines.ItemsSource = ReviewSteps.ItemsSource = null;
            PrimaryButtonText = "Preview";
            SecondaryButtonText = "Save";
            EnableRun();
            Say(_context.Folder);
            return;
        }
        _ = WorkAsync(async token =>
        {
            var recipe = Read();
            if (recipe.ShortcutConflict(_assignments) is { } command)
            {
                BindingsPanel.IsExpanded = true;
                throw new InvalidDataException($"{recipe.Shortcut} is already assigned to {command}.");
            }
            await Workflow.SaveAsync(_settings, recipe, token: token);
            await RefreshAsync(token);
            Load(recipe);
            Say("Saved. Run it from the command palette or a folder’s right-click menu.");
        });
    }

    private void OnClose(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_work == null) return;
        args.Cancel = true;
        _work.Cancel();
    }
}
