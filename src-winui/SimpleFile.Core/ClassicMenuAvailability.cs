namespace SimpleFile.Core;

/// <summary>
/// Capture the built-in action rules once per menu projection. The user's
/// right-click layout and the placement of an item on it have no effect here.
/// </summary>
internal static class ClassicMenuAvailability
{
    internal static Func<string, bool> Create(ContextMenuRequest scope, bool canUndo, bool canRedo)
    {
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        Collect(ContextMenuBuilder.BuildAll(scope));

        // The context submenu shows at most 24 workflows. Use the full set
        // here, including new-file offers that can supply their own selection.
        var workflows = scope.Workflows.Where(workflow => !scope.InRecycleBin &&
                (workflow.Input != WorkflowInput.Selection || scope.SelectionCount > 0 ||
                    workflow.Trigger == WorkflowTrigger.NewFile))
            .Select(workflow => workflow.CommandId).ToHashSet(StringComparer.Ordinal);

        return id => id switch
        {
            "undo" => canUndo,
            "redo" => canRedo,
            "pane-divider-left" or "pane-divider-right" => scope.DualPaneEnabled,
            "new-file" or "new-folder" or "new-shortcut" or "create-link" => !scope.InRecycleBin,
            "bookmark-selected-folder" or "windows-menu" => enabled.Contains(id),
            "go-to-link-target" when scope.SelectedLinkState == "broken" => false,
            "view-file" when scope.SelectedLinkKind is not null => false,
            "export-file-list" => !scope.InRecycleBin && !scope.SelectionInsideArchive,
            "view-file" or "paste-as-file" or "transfer-to" or "edit-metadata" or
                "rate-files" or "color-label" or "checksums" when scope.SelectionInsideArchive => false,
            _ when AppCommandCatalog.ActsOnSelection(id) => enabled.Contains(id),
            _ when id.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal) => workflows.Contains(id),
            // Global dialogs, presets and plugin dispatch retain their existing
            // handlers. ClassicMenuCatalog also checks pane and provider targets.
            _ => true,
        };

        void Collect(IReadOnlyList<ContextMenuEntry> entries)
        {
            foreach (var item in entries)
            {
                if (item.Kind != ContextMenuKind.Item || item.Hidden || item.Disabled ||
                    item.UnavailableReason is not null || item.Id.StartsWith("ctx-plugin-menu:", StringComparison.Ordinal))
                    continue;
                if (item.Children.Count > 0) Collect(item.Children);
                // RunContextCommandAsync handles Compare directly, outside the alias catalog.
                else if (item.Id == "ctx-compare") enabled.Add("compare-files");
                else if (item.Id.StartsWith("ctx-", StringComparison.Ordinal))
                    enabled.Add(CommandAliasCatalog.Normalize(item.Id));
            }
        }
    }
}
