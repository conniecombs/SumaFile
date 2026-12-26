using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private ShortcutAcceleratorBinder? _accelerators;
    private ShortcutController? _shortcutController;

    private void ApplyKeyboardShortcuts()
    {
        _accelerators ??= new ShortcutAcceleratorBinder(RootGrid, _uiActions, ReadShortcutContext,
            id => ActiveProvider?.Shortcut(id) == true, (id, context) => RunKeyboardShortcutAsync(id, context),
            index => _workspace?.SwitchToTabAtAsync(index) ?? Task.CompletedTask);
        var assignments = KeyboardShortcutMap.EffectiveShortcuts(_workspace?.Settings.ShortcutOverrides);
        _accelerators.Apply(assignments, _workflows, _activeWorkflowShortcuts);
        RefreshClassicKeys(assignments);
        ApplyShortcutHints();
    }

    private ShortcutContext ReadShortcutContext() => new(
        DialogOpen: DialogHost.IsDialogOpen,
        PaletteOpen: _commandPaletteOpen,
        HomeOpen: HomeOpen,
        ProviderFocused: ProviderFocused(),
        EditingPath: IsEditingPath,
        TextInputFocused: IsTextInputFocused(),
        FileListFocused: IsFileListFocused(),
        DualPaneEnabled: _workspace?.DualPaneEnabled == true);

    private Task RunKeyboardShortcutAsync(string commandId, ShortcutContext? context = null)
    {
        if (_workspace is null) return Task.CompletedTask;
        if (_engineRoute is not null)
            return RunEngineCommandAsync(commandId == "file.open" ? "open-folder" :
                CommandShortcutMap.CommandIdFor(commandId) ?? "");
        _shortcutController ??= new ShortcutController(AppCommands, new Dictionary<string, Func<Task>>(StringComparer.Ordinal)
        {
            ["selection.all"] = () => RunSyncCommand(SelectAllActiveFileList),
            ["file.open"] = () => OpenSelectedFile(_workspace!.ActivePane),
            ["pane.focusPrimary"] = () => RunSyncCommand(() => _workspace!.ActivatePane(PaneId.Primary)),
            ["pane.focusSecondary"] = () => _workspace!.FocusSecondaryAsync(),
            ["tabs.new"] = () => _workspace!.OpenNewTabAsync(),
            ["tabs.close"] = () => _workspace!.Active.ActiveTabId is { } id
                ? _workspace.CloseTabAsync(id, _workspace.ActivePane) : Task.CompletedTask,
            ["tabs.next"] = () => _workspace!.SwitchTabByAsync(1),
            ["tabs.previous"] = () => _workspace!.SwitchTabByAsync(-1),
        }, TryHomeShortcut);
        return _shortcutController.ExecuteAsync(commandId, context ?? ReadShortcutContext());
    }

    private bool TryHomeShortcut(string commandId)
    {
        if (commandId == "search.everywhere" && HomeSurface.Content is HomeView home)
        {
            ChooseHomeAction(new("Search everywhere", "", "", () => FindEverywhereAsync(home.SearchText)));
            return true;
        }
        if (commandId != "commandPalette.open") return false;
        CloseHome();
        OpenCommandPalette();
        return true;
    }

    /// <summary>Toolbar tooltips and menu chords follow the effective map, including remaps.</summary>
    private void ApplyShortcutHints()
    {
        ToolTipService.SetToolTip(PrimaryPane.TabFinder, WithShortcutSuffix("Find open tab", "find-tab"));
        ToolTipService.SetToolTip(SecondaryPane.TabFinder, WithShortcutSuffix("Find open tab", "find-tab"));
        ToolTipService.SetToolTip(PrimarySettingsButton, WithShortcutSuffix("Settings", "settings"));
        ToolTipService.SetToolTip(DualPaneButton, WithShortcutSuffix("Open second pane", "dual-pane"));
        NewFolderMenuItem.KeyboardAcceleratorTextOverride = ShortcutLabelFor("new-folder") ?? "";
        NewTextMenuItem.KeyboardAcceleratorTextOverride = ShortcutLabelFor("new-file") ?? "";
    }

    private string WithShortcutSuffix(string label, string commandId) =>
        ShortcutLabelFor(commandId) is { Length: > 0 } keys ? $"{label} ({keys})" : label;

    /// <summary>
    /// The chord to display for a palette/toolbar/context-menu id, resolved through the alias
    /// table and the effective shortcut map. Null when the command has no shortcut binding.
    /// </summary>
    private string? ShortcutLabelFor(string commandOrMenuId)
    {
        var commandId = CommandAliasCatalog.Normalize(commandOrMenuId);
        var shortcutId = CommandShortcutMap.ShortcutIdFor(commandId);
        if (shortcutId is null)
        {
            return null;
        }

        var assignment = KeyboardShortcutMap.BindingFor(shortcutId, _workspace?.Settings.ShortcutOverrides);
        return assignment is { Shortcuts.Count: > 0 } ? assignment.Keys : "";
    }

    /// <summary>True when keyboard focus is inside one of the panes' file lists (details or list views).</summary>
    private bool IsFileListFocused()
    {
        if (Content?.XamlRoot is not { } root)
        {
            return false;
        }

        var lists = new DependencyObject[]
        {
            PrimaryDetailsFileList,
            SecondaryDetailsFileList,
            PrimaryFileList,
            SecondaryFileList,
        };
        for (var current = FocusManager.GetFocusedElement(root) as DependencyObject;
            current is not null;
            current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox or PasswordBox or RichEditBox)
            {
                return false;
            }

            foreach (var list in lists)
            {
                if (ReferenceEquals(current, list))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task TogglePreviewPaneAsync()
    {
        var workspace = _workspace;
        if (workspace is null)
        {
            return;
        }

        // The same rule as the preview button: turning the pane on opens it, even where the
        // responsive layout would otherwise fold it to its rail.
        workspace.Settings.PreviewVisible = !workspace.Settings.PreviewVisible;
        _previewManuallyExpanded = workspace.Settings.PreviewVisible;
        ApplyPreviewVisibility();
        await workspace.SaveUiSettingsAsync();
    }
}
