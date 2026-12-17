using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class CommandBindingsTests
{
    [Fact]
    public void EveryBuiltInHasItsOwnEditableEntryAndOnlyKnownCommandsCanBeDispatched()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in AppCommandCatalog.BuiltIn)
        {
            var id = CommandShortcutMap.ShortcutIdFor(command.Id);
            Assert.NotNull(id);
            Assert.True(seen.Add(id), id);
            var binding = KeyboardShortcutMap.BindingFor(id, null);
            Assert.NotNull(binding);
            Assert.True(binding.IsEditable);
            if (!id.StartsWith("command.", StringComparison.Ordinal))
            {
                Assert.Null(CommandShortcutMap.AdditionalCommand(id));
                continue;
            }
            Assert.Equal(command.Id, CommandShortcutMap.AdditionalCommand(id)?.Id);
            Assert.True(KeyboardShortcutMap.IsSuppressedWhileEditingText(id));
            Assert.Empty(binding.Shortcuts);
            Assert.Equal(command.Label, binding.Label);
        }

        Assert.Null(CommandShortcutMap.ShortcutIdFor("plugin.remote.test"));
        Assert.Null(CommandShortcutMap.AdditionalCommand("command.plugin.remote.test"));
        Assert.Null(CommandShortcutMap.AdditionalCommand("command.delete"));
        Assert.Null(KeyboardShortcutMap.NewConflict(null, null));
        Assert.DoesNotContain(KeyboardShortcutMap.ValidateOverrides(null), i => i.Severity == KeyboardShortcutIssueSeverity.Error);
    }

    [Theory]
    [InlineData("file-parts")]
    [InlineData("sync-folders")]
    [InlineData("advanced-rename")]
    [InlineData("checksums")]
    public void AdditionalCommandKeysSurviveExportAndAppearInPaletteAndHelp(string command)
    {
        var id = "command." + command;
        var bindings = new Dictionary<string, List<string>>
        {
            [id] = ["alt+ctrl+y", "Ctrl+Alt+Y"],
            ["command.plugin.unknown"] = ["F5"]
        };
        var imported = KeyboardShortcutExportDocument.FromJson(KeyboardShortcutExportDocument.ToJson(bindings));
        Assert.Equal(id, Assert.Single(imported).Key);
        Assert.Equal("Ctrl+Alt+Y", KeyboardShortcutMap.BindingFor(id, imported)?.Keys);
        Assert.Equal(id, Assert.Single(new HelpCatalog(imported).Shortcuts("ctrl + alt + y")).Id);
        var palette = AppCommandCatalog.WithEffectiveShortcuts(AppCommandCatalog.BuiltIn, imported);
        Assert.Equal("Ctrl+Alt+Y", palette.Single(c => c.Id == command).Shortcut);
        Assert.Null(KeyboardShortcutMap.NewConflict(null, imported));
        Assert.Empty(KeyboardShortcutMap.BindingFor(id, null)!.Shortcuts);
    }

    [Theory]
    [InlineData("Ctrl+1", "tabs.jump")]
    [InlineData("Ctrl+9", "tabs.jump")]
    [InlineData("Esc", "escape")]
    [InlineData("Ctrl+Divide", "help.keyboard")]
    public void FixedKeysAndSharedNumpadKeysAreDetectedBeforeSaving(string key, string owner)
    {
        var help = new HelpCatalog(null);
        Assert.Contains(help.Shortcuts(key), b => b.Id == owner);
        var changed = new Dictionary<string, List<string>> { ["command.file-parts"] = [key] };
        var conflicts = KeyboardShortcutMap.ValidateOverrides(changed);
        Assert.Contains(conflicts, i => i.Severity == KeyboardShortcutIssueSeverity.Error && i.CommandId == "command.file-parts");
        Assert.NotNull(KeyboardShortcutMap.NewConflict(null, changed));
        Assert.Null(KeyboardShortcutMap.NewConflict(changed, changed));
        Assert.Null(KeyboardShortcutMap.NewConflict(changed, null));
    }

    [Fact]
    public void MovingOneKeyPreservesOtherKeysAndResetCannotCreateAConflict()
    {
        var moved = new Dictionary<string, List<string>> { ["path.focus"] = ["Alt+D"], ["command.file-parts"] = ["Ctrl+L"] };
        Assert.Null(KeyboardShortcutMap.NewConflict(null, moved));
        Assert.Equal("Alt+D", KeyboardShortcutMap.BindingFor("path.focus", moved)?.Keys);
        var reset = new Dictionary<string, List<string>>(moved);
        reset.Remove("path.focus");
        Assert.Equal("Ctrl+L", KeyboardShortcutMap.NewConflict(moved, reset)?.Shortcut);
        Assert.Null(KeyboardShortcutMap.NewConflict(reset, moved));
        Assert.NotNull(KeyboardShortcutMap.NewConflict(reset, new Dictionary<string, List<string>>(reset)
        {
            ["command.checksums"] = ["Ctrl+L"]
        }));
    }

    [Fact]
    public void CachedDefaultsAndEffectiveValuesCannotBeChangedByACaller()
    {
        var defaults = KeyboardShortcutMap.EffectiveShortcuts(null);
        var focus = defaults.Single(binding => binding.Id == "path.focus");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)focus.Shortcuts).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)focus.DefaultShortcuts).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<KeyboardShortcutAssignment>)defaults).Clear());
        var changed = new Dictionary<string, List<string>> { ["path.focus"] = ["Alt+D"] };
        var snapshot = KeyboardShortcutMap.BindingFor("path.focus", changed);
        changed["path.focus"].Clear();
        Assert.Equal("Alt+D", snapshot?.Keys);
        Assert.Same(focus, KeyboardShortcutMap.BindingFor("path.focus", null));
        Assert.Equal("Ctrl+L, Alt+D", focus.Keys);
    }
}
