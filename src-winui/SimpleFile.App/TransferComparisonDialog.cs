using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed class TransferComparisonDialog(FrameworkElement owner, Func<string?, Task<string?>> pickFolder)
{
    private Brush Brush(string key) => ThemeResourceLookup.Brush(owner, key);

    /// <summary>
    /// The result of a comparison: what was read, a row for each class, the rule the classes go by, and what a
    /// copy would do. Returns the answer for files that are there when a copy button was chosen (Skip for the
    /// missing files, the rule for the missing and different ones), and null for Close, which is the default.
    /// </summary>
    internal async Task<string?> ShowAsync(TransferComparison found, string destination, CancellationToken cancellationToken)
    {
        // Both copy buttons and Close share the dialog's width in thirds, and a third of the usual dialog cuts
        // "Copy missing and different files" off: the dialog is then wider, where the window has the room.
        var twoCopyButtons = TransferComparisonText.CanCopyMissing(found.Total) && TransferComparisonText.CanCopyDifferent(found.Total);
        var width = TransferComparisonText.ContentWidth(twoCopyButtons, owner.XamlRoot?.Size.Width ?? 0);
        var content = new StackPanel { Spacing = 12, MinWidth = width, MaxWidth = Math.Max(width, 640) };
        content.Children.Add(new TextBlock { Text = TransferComparisonText.Read(found), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(ComparisonTable(TransferComparisonText.Rows(found.Total)));
        if (TransferComparisonText.CanCopyDifferent(found.Total))
            content.Children.Add(ComparisonSpacePanel(found));
        if (found.Items.Length > 1)
            content.Children.Add(ComparisonItems(found.Items));

        content.Children.Add(Note(TransferComparisonText.Rule));
        if (TransferComparisonText.TimesNote(found.Total) is { } times)
        {
            content.Children.Add(Note(times));
        }

        if (TransferComparisonText.NothingToCopy(found.Total) is { } nothing)
        {
            content.Children.Add(new TextBlock { Text = nothing, TextWrapping = TextWrapping.Wrap });
        }

        var dialog = new ContentDialog
        {
            Title = TransferComparisonText.DialogTitle(destination),
            Content = new ScrollViewer
            {
                Content = content,
                Padding = new Thickness(0, 0, 12, 0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            CloseButtonText = TransferComparisonText.Close,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = owner.XamlRoot,
        };
        if (width > TransferComparisonText.UsualContentWidth)
        {
            // A dialog is 548 wide at most unless it is told otherwise: the content and the padding around it.
            dialog.Resources["ContentDialogMaxWidth"] = width + 64;
        }

        // A copy button is there only when it has something to copy.
        if (TransferComparisonText.CanCopyMissing(found.Total))
        {
            dialog.PrimaryButtonText = TransferComparisonText.CopyMissing;
        }

        if (TransferComparisonText.CanCopyDifferent(found.Total))
        {
            dialog.SecondaryButtonText = TransferComparisonText.CopyMissingAndDifferent;
        }

        bool mirror = false;
        var mirrorButton = new Button { Content = "Mirror to the other pane…" };
        mirrorButton.Click += (_, _) => { mirror = true; dialog.Hide(); };
        using var save = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var export = new Button { Name = "SaveComparisonReport", Content = "Save report…" };
        ToolTipService.SetToolTip(export, "Save a JSON report with paths, counts, space estimates and up to 100 examples per group.");
        var status = Note("");
        status.Name = "ComparisonSaveStatus";
        status.IsTextSelectionEnabled = true;
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var token = save.Token;
        dialog.Closing += (_, _) => save.Cancel();
        export.Click += async (_, _) =>
        {
            if (!export.IsEnabled || token.IsCancellationRequested) return;
            export.IsEnabled = mirrorButton.IsEnabled = dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            try
            {
                if (await pickFolder(null) is not { Length: > 0 } folder || token.IsCancellationRequested)
                    return;
                status.Text = "Saving report…";
                status.Visibility = Visibility.Visible;
                var file = await ComparisonReport.ExportAsync(folder, destination, found, token);
                if (!token.IsCancellationRequested) status.Text = $"Saved to {file}";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                status.Text = $"Could not save the report. {error.Message}";
                status.Visibility = Visibility.Visible;
            }
            finally
            {
                if (!token.IsCancellationRequested)
                    export.IsEnabled = mirrorButton.IsEnabled = dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = true;
            }
        };
        buttons.Children.Add(mirrorButton);
        buttons.Children.Add(export);
        content.Children.Add(buttons);
        content.Children.Add(status);
        content.Children.Add(Note("Review copies and removals inside the selected items only. Other items in the destination stay in place."));

        var answer = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
        cancellationToken.ThrowIfCancellationRequested();
        if (mirror) return "mirror-selection";
        return answer switch
        {
            ContentDialogResult.Primary => TransferComparisonText.ActionForMissing,
            ContentDialogResult.Secondary => TransferComparisonText.ActionForMissingAndDifferent,
            _ => null,
        };

        TextBlock Note(string text) => new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Brush("SfTextMutedBrush"),
        };
    }

    /// <summary>
    /// The classes as a table: a label, how many, how large. A class that has examples shows them on request,
    /// in a closed section below its row, with a line that counts those it does not name.
    /// </summary>
    private Grid ComparisonTable(IReadOnlyList<TransferComparisonText.Row> rows)
    {
        var table = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        void Place(FrameworkElement element, int column, int span = 1)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(element, table.RowDefinitions.Count - 1);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            table.Children.Add(element);
        }

        foreach (var row in rows)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 26 });
            Place(new TextBlock { Text = row.Label, TextWrapping = TextWrapping.Wrap }, 0);
            Place(new TextBlock { Text = row.Count, HorizontalAlignment = HorizontalAlignment.Right }, 1);
            Place(
                new TextBlock
                {
                    Text = row.Size,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = Brush("SfTextMutedBrush"),
                },
                2);
            if (row.Examples.Count == 0)
            {
                continue;
            }

            var details = new StackPanel
            {
                Spacing = 3, Padding = new Thickness(10, 6, 10, 8), Visibility = Visibility.Collapsed,
                Background = Brush("SfBgTertiaryBrush"), CornerRadius = new CornerRadius(4),
            };
            var paths = new Button
            {
                Content = $"Paths ({row.Examples.Count:N0})", FontSize = 12, Tag = row.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 2, 8, 3),
            };
            AutomationProperties.SetName(paths, $"Show paths for {row.Label}");
            paths.Click += (_, _) =>
            {
                var open = details.Visibility == Visibility.Collapsed;
                details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                paths.Content = open ? "Hide paths" : $"Paths ({row.Examples.Count:N0})";
                AutomationProperties.SetName(paths, $"{(open ? "Hide" : "Show")} paths for {row.Label}");
                if (details.Children.Count > 0) return;
                foreach (var example in row.Examples)
                {
                    var path = new TextBlock
                    {
                        Text = example, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                        IsTextSelectionEnabled = true,
                    };
                    ToolTipService.SetToolTip(path, example);
                    details.Children.Add(path);
                }
                if (row.More is { } more)
                    details.Children.Add(new TextBlock { Text = more, FontSize = 12, Foreground = Brush("SfTextMutedBrush") });
            };
            Place(paths, 3);
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(details, 0, span: 4);
        }

        return table;
    }

    private Grid ComparisonSpacePanel(TransferComparison found)
    {
        var grid = new Grid
        {
            Background = Brush("SfBgTertiaryBrush"), Padding = new Thickness(12, 10, 12, 10),
            ColumnSpacing = 14, RowSpacing = 4, CornerRadius = new CornerRadius(6),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        void Place(TextBlock element, int column)
        {
            Grid.SetRow(element, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
        void Add(string label, TransferSpace space)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(new TextBlock { Text = label, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, 0);
            Place(new TextBlock
            {
                Text = space.Summary(), FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush(space.Tight ? "SystemFillColorCriticalBrush" : "SfTextPrimaryBrush"),
            }, 1);
        }
        if (TransferComparisonText.CanCopyMissing(found.Total)) Add("Missing only", TransferSpace.Compare(found, false));
        if (found.Total.DifferentSize.Files != 0 || found.Total.OtherTime.Files != 0)
            Add("With differences", TransferSpace.Compare(found, true));
        var hint = found.FreeBytes is { } free ? $"{TransferProgressFormatter.FormatBytes(free)} free" : "Free space unknown";
        if (found.AllocationUnit is { } unit) hint += $" · {TransferProgressFormatter.FormatBytes(unit)} allocation units";
        ToolTipService.SetToolTip(grid, hint + "\nIncludes temporary room for replacements. Compression and file metadata can change actual use.");
        return grid;
    }

    // A large selection gets one virtualized item picker and one set of
    // details. Never create a complete XAML table for every comparison.
    private Expander ComparisonItems(ComparedItem[] items)
    {
        var body = new StackPanel { Spacing = 8 };
        var card = new Expander
        {
            Name = "ItemComparison", Header = $"Inspect selected items ({items.Length:N0})", Content = body,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        card.Expanding += (_, _) =>
        {
            if (body.Children.Count != 0) return;
            var list = new ComboBox
            {
                Name = "ComparedItems", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = items, DisplayMemberPath = nameof(ComparedItem.Source),
            };
            AutomationProperties.SetName(list, "Compared source");
            var table = new ContentControl { Name = "ComparedDetails", HorizontalContentAlignment = HorizontalAlignment.Stretch };
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedItem is not ComparedItem item) return;
                ToolTipService.SetToolTip(list, item.Source + "\n" + item.Destination);
                table.Content = ComparisonTable(TransferComparisonText.Rows(item.Counts));
            };
            body.Children.Add(list);
            body.Children.Add(table);
            list.SelectedIndex = 0;
        };
        return card;
    }
}
