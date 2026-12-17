using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly HashSet<Guid> _activeWorkflowShortcuts = [];
    private readonly Dictionary<Guid, HashSet<string>> _workflowArrivals = [];
    private readonly Queue<FileChangeEvent> _arrivalChecks = [];
    private bool _checkingArrivals;
    private WorkflowBinding[] _workflowBindings = [];
    private Guid[]? _shownWorkflowButtons;
    private string? _workflowFolder;

    private void NoticeWorkflowArrival(FileChangeEvent change)
    {
        if (_workflowBindings.Length == 0 || _workspace == null || _workflowFolder == null
            || !PathRules.PathsEqual(_workflowFolder, _workspace.Active.Path)) return;
        // The service reports both names for a rename. Check the surviving
        // file asynchronously before offering a shortcut. Limit the queue to
        // keep rapid changes from flooding the service with metadata calls.
        if (change.Kind is not ("create" or "rename") || _arrivalChecks.Count >= 512
            || !_workflowBindings.Any(b => b.IsArrival(_workflowFolder, change))) return;
        _arrivalChecks.Enqueue(change);
        if (!_checkingArrivals) _ = CheckWorkflowArrivalsAsync();
    }

    private async Task CheckWorkflowArrivalsAsync()
    {
        _checkingArrivals = true;
        try
        {
            while (_arrivalChecks.TryDequeue(out var change) && _workspace?.FileOps is { } service && _workflowFolder != null)
            {
                var folder = _workflowFolder;
                var version = _workflowsVersion;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var entry = await service.GetEntryInfoAsync(change.Path, timeout.Token);
                    if (entry.IsDir || _workspace?.FileOps != service || version != _workflowsVersion
                        || folder != _workflowFolder || !PathRules.PathsEqual(folder, _workspace.Active.Path)) continue;
                }
                catch (Exception) { continue; } // Removed, renamed away, or no longer accessible.
                var refresh = false;
                foreach (var binding in _workflowBindings)
                {
                    if (!binding.IsArrival(folder, change)) continue;
                    if (!_workflowArrivals.TryGetValue(binding.Recipe.Id, out var files))
                    {
                        _workflowArrivals[binding.Recipe.Id] = files = new(StringComparer.Ordinal);
                        refresh = true;
                    }
                    if (files.Count < 1000) files.Add(change.Path);
                }
                if (refresh) UpdateSelectionStatus();
            }
        }
        catch (Exception error) { App.LogCrash("File arrival suggestions", error); }
        finally { _checkingArrivals = false; }
    }

    private void RefreshWorkflowButtons(IReadOnlyList<FileEntry> selected)
    {
        if (_workspace == null || _workflowBindings.Length == 0 && _shownWorkflowButtons is { Length: 0 }) return;
        var folder = _workspace.Active.Path;
        if (!string.Equals(_workflowFolder, folder, StringComparison.OrdinalIgnoreCase))
        {
            _workflowArrivals.Clear();
            _arrivalChecks.Clear();
            _workflowFolder = folder;
        }
        var offered = _workflowBindings.Where(b => b.Offer(folder, selected, _workflowArrivals.ContainsKey(b.Recipe.Id)))
            .Select(b => b.Recipe).ToArray();
        if (_shownWorkflowButtons != null && _shownWorkflowButtons.SequenceEqual(offered.Select(w => w.Id))) return;
        _shownWorkflowButtons = offered.Select(w => w.Id).ToArray();
        WorkflowButtons.Children.Clear();
        WorkflowBar.Visibility = offered.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in offered)
        {
            var arrival = item.Trigger == WorkflowTrigger.NewFile;
            var button = new Button
            {
                Content = new TextBlock { Text = (arrival ? "New · " : "") + item.Name, MaxWidth = 240,
                    TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 },
                Tag = item.CommandId,
                MinHeight = 26, Padding = new Thickness(10, 2, 10, 2),
            };
            var hint = "Preview " + item.Name + (_activeWorkflowShortcuts.Contains(item.Id) ? $" ({item.Shortcut})" : "");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, hint);
            ToolTipService.SetToolTip(button, hint);
            button.Click += OnPreviewWorkflow;
            WorkflowButtons.Children.Add(button);
        }
    }

    private async void OnPreviewWorkflow(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && !DialogHost.IsDialogOpen)
            await RunUiActionAsync("Workflow", () => EditWorkflowsAsync(id));
    }

    private async void OnManageWorkflows(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Workflows", ShowWorkflowsAsync);
}
