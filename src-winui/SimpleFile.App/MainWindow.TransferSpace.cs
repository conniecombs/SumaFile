using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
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
