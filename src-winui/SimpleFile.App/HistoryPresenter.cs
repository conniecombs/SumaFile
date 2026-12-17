using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed class ClipboardHistoryRow
{
    public ClipboardHistoryRow(ClipboardHistoryEntry entry)
    {
        Entry = entry;
    }

    public ClipboardHistoryEntry Entry { get; }

    public override string ToString()
    {
        var names = string.Join(", ", Entry.Paths.Select(PathRules.Basename));
        return $"{Entry.Operation} · {Entry.Paths.Length} item(s) · {names}";
    }
}

public sealed record OperationHistoryRow(OperationHistoryItem Item)
{
    public OperationRecord Record => Item.Record;
    public string Location => Record.Destination.Length > 0 ? Record.Destination : Record.Sources.FirstOrDefault() ?? Record.Description;
    public override string ToString() => $"{Item.Title}\n{Location}";
}

internal readonly record struct HistoryChoice(OperationHistoryItem? Selected = null, UndoEntry? Undo = null);

/// <summary>Returns a choice to the owning window. Replaying a file operation stays outside the dialog.</summary>
internal sealed class HistoryPresenter(Grid root, Func<ExplorerWorkspace?> current, UiActionRunner actions)
{
    internal async Task<ClipboardHistoryEntry?> ChooseClipboardAsync(IEnumerable<ClipboardHistoryEntry> entries)
    {
        var list = new ListView
        {
            MinWidth = 420,
            MaxHeight = 320,
            SelectionMode = ListViewSelectionMode.Single,
        };
        foreach (var entry in entries)
        {
            list.Items.Add(new ClipboardHistoryRow(entry));
        }

        list.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            Title = "Clipboard history",
            Content = list,
            PrimaryButtonText = "Paste this",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || list.SelectedItem is not ClipboardHistoryRow row)
        {
            return null;
        }

        return row.Entry;
    }

    internal async Task<HistoryChoice> ShowOperationHistoryAsync(ExplorerWorkspace workspace)
    {
        var recent = workspace.OperationLog.ToArray();
        var records = await Task.Run(() => OperationHistory.Load(workspace.FileOps?.Journal, recent));
        if (!ReferenceEquals(workspace, current()) || root.XamlRoot is null) return default;
        var width = Math.Clamp(root.XamlRoot.Size.Width - 144, 370, 720);
        var list = new ListView
        {
            MaxHeight = Math.Clamp(root.XamlRoot.Size.Height - 470, 110, 288),
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = (DataTemplate)root.Resources["HistoryRowTemplate"],
            ItemContainerStyle = (Style)root.Resources["HistoryRowStyle"],
        };
        var find = new TextBox { PlaceholderText = "Search files, folders, actions or errors", MinWidth = 200 };
        var status = new ComboBox { ItemsSource = new[] { "All results", "Completed", "Failed", "Cancelled", "Skipped", "Unfinished", "This session" }, SelectedIndex = 0 };
        string?[] states = [null, "completed", "failed", "cancelled", "skipped", "started", "session"];
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(find, "Search operation history");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(status, "Filter operation status");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "Matching operations");
        var query = new Grid { ColumnSpacing = 8 };
        query.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        query.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(status, 1);
        query.Children.Add(find);
        query.Children.Add(status);
        var count = new TextBlock { Opacity = .85 };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var content = new StackPanel
        {
            Spacing = 9, Width = width,
            Children = { query, count, list, new ScrollViewer { Content = details, MaxHeight = Math.Clamp(root.XamlRoot.Size.Height - 520, 72, 145) } },
        };

        // Save the exact entry the button describes. A transfer can finish while this is open.
        var offered = workspace.Undo.NextUndo;
        var dialog = new ContentDialog
        {
            Title = "Operation history",
            Content = content,
            PrimaryButtonText = OperationHistoryFormatter.RetrySelectedLabel,
            SecondaryButtonText = offered is not null
                ? (offered.Description is { Length: > 0 } nextUndo ? $"Undo: {nextUndo}" : "Undo last")
                : "",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root.XamlRoot,
        };
        dialog.Resources["ContentDialogMaxWidth"] = width + 64;
        void Details()
        {
            var entry = (list.SelectedItem as OperationHistoryRow)?.Item;
            var recoverable = entry?.VersionsPair is not null && workspace.FileOps is not null;
            dialog.PrimaryButtonText = recoverable ? "Recover versions…" : OperationHistoryFormatter.RetrySelectedLabel;
            dialog.IsPrimaryButtonEnabled = recoverable || entry?.Retryable == true;
            if (entry is null) { details.Text = ""; return; }
            var record = entry.Record;
            var sources = string.Join("\n", record.Sources.Take(12));
            if (record.Sources.Length > 12) sources += $"\n… and {record.Sources.Length - 12:N0} more";
            details.Text = string.Join("\n", new[] { entry.Summary, sources, record.Destination.Length != 0 ? "→ " + record.Destination : "",
                entry.Problems }.Where(t => t.Length > 0));
        }

        CancellationTokenSource? pending = null;
        async Task SearchAsync(bool debounce)
        {
            pending?.Cancel();
            using var task = pending = new CancellationTokenSource();
            var text = find.Text;
            var state = states[Math.Max(0, status.SelectedIndex)];
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                if (debounce) await Task.Delay(140, task.Token);
                var found = await Task.Run(() => OperationHistory.Filter(records, text, state, task.Token), task.Token);
                task.Token.ThrowIfCancellationRequested();
                list.ItemsSource = found.Select(row => new OperationHistoryRow(row)).ToArray();
                count.Text = found.Count == 0 ? "No matching operations." : $"{found.Count:N0} of {records.Count:N0} operations";
                list.SelectedIndex = found.Count == 0 ? -1 : 0;
                Details();
            }
            catch (OperationCanceledException) when (task.IsCancellationRequested) { }
            finally { if (pending == task) pending = null; }
        }

        find.TextChanged += (_, _) => _ = actions.RunAsync("Search history", () => SearchAsync(true));
        status.SelectionChanged += (_, _) => _ = actions.RunAsync("Filter history", () => SearchAsync(false));
        list.SelectionChanged += (_, _) => Details();
        dialog.Closed += (_, _) => pending?.Cancel();
        try
        {
            await SearchAsync(false);
            if (!ReferenceEquals(workspace, current())) return default;
            var result = await DialogHost.ShowAsync(dialog);
            return result switch
            {
                ContentDialogResult.Primary when list.SelectedItem is OperationHistoryRow row => new(Selected: row.Item),
                ContentDialogResult.Secondary => new(Undo: offered),
                _ => default,
            };
        }
        finally { pending?.Cancel(); }
    }
}
