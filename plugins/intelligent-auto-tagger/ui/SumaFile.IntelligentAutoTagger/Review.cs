using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

internal static class Review
{
    private static TextBlock Text(string value) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    internal static async Task<Selection[]?> ShowAsync(IPluginDialogs dialogs, Batch batch, bool canApply, CancellationToken ct, string? groupStatus = null)
    {
        var checks = new List<(CheckBox Box, Selection Choice)>();
        var body = new StackPanel { Spacing = 12, MaxWidth = 460, Padding = new Thickness(0, 0, 12, 0) };
        if (groupStatus != null) body.Children.Add(Text(groupStatus));
        body.Children.Add(Text(canApply
            ? "Check the labels to add. Existing labels stay in place."
            : "Preview only. This build cannot write labels here. Use SumaFile’s label picker to add them manually."));
        body.Children.Add(Text($"{batch.Model}   ·   Higher scores mean closer matches."));
        if (canApply && batch.Images.Any(item => item.Matches.Any(match => !match.Label.Id.HasValue)))
            body.Children.Add(Text("Create missing labels in Manage labels, then run the command again."));
        var dialog = new ContentDialog
        {
            Title = "Review image labels", CloseButtonText = canApply ? "Cancel" : "Close",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false,
            Content = new ScrollViewer
            {
                Content = body, MaxHeight = 420, HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }
        };
        // Keep the file name next to the thumbnail. Disambiguate names across folders in the review itself.
        var names = batch.Images.ToLookup(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var item in batch.Images.OrderBy(item => item.Error != null))
        {
            ct.ThrowIfCancellationRequested();
            var group = new StackPanel { Spacing = 4 };
            string fileName = Path.GetFileName(item.Path);
            string heading = names[fileName].Skip(1).Any() ? item.Path : fileName;
            var title = Text(heading);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ToolTipService.SetToolTip(title, item.Path);
            AutomationProperties.SetName(title, item.Path);
            group.Children.Add(title);
            if (item.Error != null)
                group.Children.Add(Text(item.Error));
            else
            {
                var row = new Grid { ColumnSpacing = 14 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                int side = (int)Math.Sqrt(item.Pixels!.Length / 4);
                var bitmap = new WriteableBitmap(side, side);
                using (var target = bitmap.PixelBuffer.AsStream()) target.Write(item.Pixels!);
                bitmap.Invalidate();
                var thumb = new Image { Source = bitmap, Width = 88, Height = 88, VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetName(thumb, "Model input for " + heading);
                row.Children.Add(thumb);
                var choices = new StackPanel { Spacing = 3 };
                Grid.SetColumn(choices, 1);
                row.Children.Add(choices);
                if (item.Matches.Length == 0) choices.Children.Add(Text("No label met the minimum score."));
                foreach (var match in item.Matches)
                {
                    string label = $"{match.Label.Name}  ·  {match.Similarity:G3}";
                    if (canApply && match.Label.Id.HasValue)
                    {
                        var box = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, IsChecked = false };
                        AutomationProperties.SetName(box, $"{heading}, {label}");
                        checks.Add((box, new Selection(item, match)));
                        box.Checked += (_, _) => Update();
                        box.Unchecked += (_, _) => Update();
                        choices.Children.Add(box);
                    }
                    else choices.Children.Add(Text(canApply ? label + "  (no matching label)" : label));
                }
                group.Children.Add(row);
            }
            body.Children.Add(group);
        }

        void Update()
        {
            int count = checks.Count(pair => pair.Box.IsChecked == true);
            dialog.IsPrimaryButtonEnabled = count > 0;
            dialog.PrimaryButtonText = count > 0 ? $"Add checked ({count})" : "Add checked";
        }

        if (checks.Count > 0) Update();
        else dialog.CloseButtonText = "Close";
        if (groupStatus != null)
        {
            dialog.CloseButtonText = "Pause";
            dialog.SecondaryButtonText = "Skip group";
        }
        var result = await dialogs.ShowDialogAsync(dialog, ct);
        if (result == PluginDialogResult.None) return null;
        return result == PluginDialogResult.Primary
            ? checks.Where(pair => pair.Box.IsChecked == true).Select(pair => pair.Choice).ToArray()
            : [];
    }
}
