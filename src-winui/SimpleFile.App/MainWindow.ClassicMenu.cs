using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private ClassicMenuView? _classicMenu;

    private void InstallClassicMenu()
    {
        _classicMenu = new ClassicMenuView(ChromeStyle("SfGhostButtonStyle"), CaptureClassicMenu,
            InvokeClassicEntryAsync, DescribeClassicEntry, () =>
                _ = RunUiActionAsync("Commands", () => RunAppCommandAsync("command-palette")));
        ClassicMenuHost.Child = _classicMenu;
        RefreshClassicKeys(KeyboardShortcutMap.EffectiveShortcuts(_workspace?.Settings.ShortcutOverrides));
    }

    private void RefreshClassicKeys(IEnumerable<KeyboardShortcutAssignment> assignments) =>
        _classicMenu?.SetKeys(assignments.SelectMany(a => a.Shortcuts).Concat(
            _workflows.Where(w => _activeWorkflowShortcuts.Contains(w.Id)).Select(w => w.Shortcut ?? "")),
            ShortcutLabelFor("command-palette"));

    private string DescribeClassicEntry(ClassicMenuItem entry)
    {
        if (entry.Action == ClassicMenuAction.TogglePanel && _panelHost.PanelForCommand(entry.Id) is { } panel)
            return (entry.IsChecked ? "Hide " : "Show ") + panel.Title;
        if (entry.Id == "copy-to-pane" && _workspace?.DualPaneEnabled == false && ActiveProvider is { } provider)
            return $"Upload local selection to {provider.Session.Name}";
        if (!entry.Enabled) return CrossPaneUnavailableText(entry.Id) ?? $"{entry.Label} is unavailable here";
        return entry.Label;
    }

    private ClassicMenuSnapshot? CaptureClassicMenu()
    {
        if (_workspace is not { } workspace || _pluginIntegration.IsClosing || DialogHost.IsDialogOpen ||
            HomeOpen || _commandPaletteOpen) return null;
        var pane = workspace.Normalize(workspace.ActivePane);
        var active = workspace.Pane(pane);
        var other = workspace.DualPaneEnabled ? workspace.OtherPane() : null;
        var rows = SelectedRowsForPane(pane);
        var scope = BuildContextMenuRequest(rows, classicMenu: true);
        var target = new ClassicMenuTarget(active, rows.Select(row => row.Path), other,
            other is null ? null : SelectedRowsForPane(other.Id).Select(row => row.Path),
            ActiveProvider is { } remote
                ? new ClassicMenuProvider(remote.PluginId, remote.Epoch, remote.Session, remote.CurrentPath) : null);
        var plugins = _pluginIntegration.Manager?.EnabledPlugins.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var pins = new ClassicMenuPins(workspace.Settings.CommandSurface, ToolbarActionCatalog.All, _panelHost.Panels,
            _panelHost.IsPluginPanelShownForCommand, id => plugins?.GetValueOrDefault(id)?.Discovered.Manifest?.Name);
        var available = ClassicMenuAvailability.Create(scope, workspace.Undo.CanUndo, workspace.Undo.CanRedo);
        var epochs = new Dictionary<string, int>(StringComparer.Ordinal);
        bool CanRun(string id, ClassicMenuAction route)
        {
            if (PluginManager.TryParseHostCommandId(id, out var pluginId, out _))
            {
                var plugin = plugins?.GetValueOrDefault(pluginId);
                if (plugin is null) return false;
                epochs[id] = plugin.Epoch;
                return route == ClassicMenuAction.Dispatch || _panelHost.PanelForCommand(id) is not null;
            }
            return id switch
            {
                "sidebar-wider" or "sidebar-narrower" => workspace.Settings.SidebarVisible,
                "preview-wider" or "preview-narrower" => workspace.Settings.PreviewVisible,
                "panel-larger" or "panel-smaller" => _panelHost.HasDockedPanel,
                _ => available(id),
            };
        }
        var layout = ClassicMenuLayout.Project(PaletteCatalog(), scope, CanRun, pins, workspace.Settings.ShortcutOverrides);
        return new(layout.Menus, target, epochs);
    }

    internal MenuFlyoutItem? ClassicMenuEntry(string id, bool pinned = false) =>
        CaptureClassicMenu()?.Find(id, pinned) is { } invocation ? _classicMenu?.Create(invocation) : null;

    internal Task InvokeClassicEntryAsync(MenuFlyoutItem item) => RunUiActionAsync("Menu", async () =>
    {
        if (!item.IsEnabled || item.Tag is not ClassicMenuInvocation captured) return;
        var entry = captured.Item;
        if (!captured.CanDispatch(CaptureClassicMenu()?.Find(entry.Id, entry.IsPinned)))
        {
            ShowMessage("Menu changed", "Open the menu again to use the current selection.", InfoBarSeverity.Informational);
            return;
        }

        if (entry.Action == ClassicMenuAction.TogglePanel)
            await _panelHost.TogglePluginPanelAsync(entry.Id);
        else if (entry.Id == "selection.all")
            await RunKeyboardShortcutAsync(entry.Id);
        else if (entry.Id == "new:empty")
            await RunNewItemCommandAsync(entry.Id, ActiveUiPane);
        else if (entry.Id is "view-options" or "profiles")
        {
            // Let the menu dismiss before opening the original XAML flyout.
            var button = entry.Id == "view-options" ? PrimaryViewButton : WorkspaceProfileButton;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (captured.CanDispatch(CaptureClassicMenu()?.Find(entry.Id, false)))
                    button.Flyout?.ShowAt(ClassicMenuHost);
            });
        }
        else await RunAppCommandAsync(entry.Id);
    });
}
