using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class WorkflowTests
{
    [Fact]
    public async Task LocalShortcutsMustBeUniqueAndNeverTravelWithSharedScripts()
    {
        var service = new FileOperationService(new ConfigurableIpc());
        var workflow = Make(new WorkflowStep(WorkflowAction.Clipboard, "{name}")) with
        {
            Shortcut = "alt+ctrl+j", Trigger = WorkflowTrigger.FolderOpened, TriggerFolder = _root,
        };
        await Workflow.SaveAsync(service, workflow);
        var saved = Assert.Single(await Workflow.LoadAsync(service));
        Assert.Equal("Ctrl+Alt+J", saved.Shortcut);
        Assert.Equal(WorkflowTrigger.FolderOpened, saved.Trigger);
        Assert.Equal(_root, saved.TriggerFolder);
        await Assert.ThrowsAsync<InvalidDataException>(() => Workflow.SaveAsync(service,
            workflow with { Shortcut = "Ctrl+Alt+J", Name = "Duplicate", Id = Guid.NewGuid() }));
        var copy = WorkflowScript.Parse(WorkflowScript.FormatText(saved));
        Assert.Equal(WorkflowTrigger.Manual, copy.Trigger);
        Assert.Empty(copy.TriggerFolder);
        Assert.Empty(copy.Shortcut);
    }

    [Theory]
    [InlineData("F5")]
    [InlineData("Ctrl+1")]
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Alt+F4")]
    [InlineData("Win+E")]
    [InlineData("Ctrl+bogus")]
    [InlineData("Ctrl+é")]
    public void WorkflowRejectsBareOrReservedKeys(string shortcut) =>
        Assert.Throws<InvalidDataException>(() =>
            (Make(new WorkflowStep(WorkflowAction.Clipboard, "text")) with { Shortcut = shortcut }).Checked());

    [Fact]
    public void DetectsBindingClashesWithRemappedCommands()
    {
        var workflow = (Make(new WorkflowStep(WorkflowAction.Clipboard, "text")) with { Shortcut = "Ctrl+Alt+J" }).Checked();
        var bindings = new[] { new KeyboardShortcutAssignment(new("example", "Alt+J", "Open example"), ["Ctrl+Alt+J"]) };
        Assert.Equal("Open example", workflow.ShortcutConflict(bindings));
    }

    [Fact]
    public async Task WorkflowShortcutsParticipateInHelpConflictDetectionAndNumpadAliases()
    {
        var service = new FileOperationService(new ConfigurableIpc());
        var workflow = (Make(new WorkflowStep(WorkflowAction.Clipboard, "{name}")) with { Shortcut = "Ctrl+Alt+/" }).Checked();
        await Workflow.SaveAsync(service, workflow);
        var recipes = await Workflow.LoadAsync(service);
        var assignments = Workflow.ShortcutEntries(recipes);
        var key = Assert.Single(assignments);
        Assert.False(key.IsEditable);
        Assert.Equal(workflow.Name, key.Label);
        Assert.Equal(workflow.CommandId, Assert.Single(new HelpCatalog(null, recipes).Shortcuts("Ctrl+Alt+Divide")).Id);
        Assert.Empty(new HelpCatalog(null, recipes).Shortcuts("Ctrl+Alt+Divide", modifiedOnly: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => Workflow.SaveAsync(service,
            workflow with { Shortcut = "Ctrl+Alt+Divide", Id = Guid.NewGuid(), Name = "Other recipe" }));
        var imported = new Dictionary<string, List<string>> { ["command.checksums"] = ["Ctrl+Alt+Divide"] };
        var issue = KeyboardShortcutMap.NewConflict(null, imported, assignments);
        Assert.Equal("command.checksums", issue?.CommandId);
        Assert.Contains(workflow.Name, issue!.Message);
        Assert.Null(KeyboardShortcutMap.NewConflict(imported, imported, assignments));
        Assert.Null(KeyboardShortcutMap.NewConflict(imported, null, assignments));
        Assert.Equal("Keyboard shortcuts", (workflow with { Shortcut = "Ctrl+Divide" })
            .ShortcutConflict(KeyboardShortcutMap.EffectiveShortcuts(null)));
    }

    [Fact]
    public void ArrivalRulesOnlyMatchVisibleDirectChangesInsideTheScope()
    {
        var trigger = new WorkflowBinding(Make(new WorkflowStep(WorkflowAction.Clipboard, "{path}")) with
        {
            Trigger = WorkflowTrigger.NewFile, TriggerFolder = _root, Pattern = "*.jpg;*.PNG", Exclude = "draft*",
        });
        var child = Path.Combine(_root, "album");
        bool Arrives(string dir, string kind, string file) => trigger.IsArrival(dir, new() { Path = Path.Combine(dir, file), Kind = kind });
        Assert.True(Arrives(child, "create", "Sunrise.JPG"));
        Assert.True(Arrives(_root, "rename", "blue.png"));
        Assert.False(Arrives(child, "modify", "Sunrise.JPG"));
        Assert.False(Arrives(child, "create", "draft.png"));
        Assert.False(Arrives(child, "remove", "blue.png"));
        Assert.False(Arrives(_root + "-other", "create", "blue.png"));
        Assert.False(Arrives(child, "create", @"other\blue.png"));
        Assert.False(Arrives(child, "create", ".sumafile-sync-temp.png"));
        Assert.False(trigger.Offer(child, [], false));
        Assert.True(trigger.Offer(child, [], true));
        Assert.False(trigger.Offer(_root + "suffix", [], true));
    }

    [Fact]
    public void ArrivalRulesIgnoreTransferRecoveryFilesEvenWithAnUnrestrictedPattern()
    {
        var trigger = new WorkflowBinding(Make(new WorkflowStep(WorkflowAction.Clipboard, "{path}")) with
        {
            Trigger = WorkflowTrigger.NewFile, TriggerFolder = _root, Pattern = "*",
        });
        bool Arrives(string name) => trigger.IsArrival(_root, new() { Path = Path.Combine(_root, name), Kind = "rename" });
        var prefix = $".sumafile-{Guid.NewGuid():N}";
        Assert.False(Arrives(prefix + ".READY"));
        Assert.False(Arrives(prefix + ".original"));
        Assert.False(Arrives(prefix + ".undo"));
        Assert.True(Arrives(prefix + ".undo.txt"));
    }

    [Fact]
    public void SelectionButtonsRespectIncludesAndExclusions()
    {
        var trigger = new WorkflowBinding(Make(new WorkflowStep(WorkflowAction.Clipboard, "{path}")) with
        {
            Trigger = WorkflowTrigger.Selection, Pattern = "*.txt", Exclude = "Draft*",
        });
        Assert.True(trigger.Offer(_root, [new() { Name = "OK.TXT" }, new() { Name = "other.jpg" }], false));
        Assert.False(trigger.Offer(_root, [new() { Name = "draft.txt" }], false));
        Assert.False(trigger.Offer(_root, [], true));
    }
}
