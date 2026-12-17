using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

public enum ConflictResolution
{
    Cancel,
    Skip,
    Replace,
    KeepBoth,
    /// <summary>A rule: replace an existing file when the incoming one is newer, else skip it.</summary>
    ReplaceIfNewer,
    /// <summary>A rule: replace an existing file unless the two are the same, then skip it.</summary>
    ReplaceIfDifferent,
}

public sealed partial class ConflictDialog : ContentDialog
{
    private const int ReplaceIndex = 0;
    private const int SkipIndex = 1;
    private const int KeepBothIndex = 2;
    private const int ReplaceIfNewerIndex = 3;
    private const int ReplaceIfDifferentIndex = 4;

    public ConflictResolution Result { get; private set; } = ConflictResolution.Cancel;
    public bool ApplyToAllChecked => ApplyToAll.IsChecked == true;

    /// <summary>
    /// Reads a small picture of a file for its card; null when it has none. The window sets it, as it has the file
    /// service. Without it the cards are text only.
    /// </summary>
    public Func<string, CancellationToken, Task<ImageSource?>>? ThumbnailLoader { get; set; }

    /// <summary>How many cards show a picture so far; the pictures arrive after the cards.</summary>
    internal int ShownThumbnails { get; private set; }

    // Ends the picture reads of the comparisons shown before, when new ones are set or the dialog closes.
    private CancellationTokenSource? _thumbnails;

    private readonly RadioButton[] _conditionalRules;

    public ConflictDialog()
    {
        InitializeComponent();
        _conditionalRules = [ReplaceIfNewerChoice, ReplaceIfDifferentChoice];
        ShowConditionalRules(false);
        // Enter = Continue with the selected choice; Close / Escape stops the transfer.
        PrimaryButtonClick += (_, _) => Result = ChoiceButtons.SelectedIndex switch
        {
            ReplaceIndex or ReplaceIfNewerIndex or ReplaceIfDifferentIndex when !ReplaceChoice.IsEnabled => ConflictResolution.Skip,
            ReplaceIndex => ConflictResolution.Replace,
            KeepBothIndex => ConflictResolution.KeepBoth,
            ReplaceIfNewerIndex => ConflictResolution.ReplaceIfNewer,
            ReplaceIfDifferentIndex => ConflictResolution.ReplaceIfDifferent,
            _ => ConflictResolution.Skip,
        };
        CloseButtonClick += (_, _) => Result = ConflictResolution.Cancel;
        Closed += (_, _) => _thumbnails?.Cancel();
    }

    public void SetConflict(string destination, IReadOnlyList<string> conflicts)
    {
        SetConflict(new TransferConflictPromptContext(
            Move: false,
            SourceCount: Math.Max(conflicts.Count, 1),
            Destination: destination,
            TargetPane: null,
            Conflicts: conflicts));
    }

    /// <summary>
    /// Fills the dialog for one prompt. The same instance is reused for each conflict in a
    /// batch, so the choice resets to Skip and the result to Cancel every time.
    /// </summary>
    public void SetConflict(TransferConflictPromptContext context)
    {
        ApplyToAll.IsChecked = false;
        ReplaceIfNewerLabel.Text = context.Move ? "Replace if the file being moved is newer" : "Replace if the copied file is newer";
        AutomationProperties.SetName(ReplaceIfNewerChoice, ReplaceIfNewerLabel.Text);
        ReplaceConsequence.Text = TransferConflictPromptFormatter.ReplaceConsequence(context.Destination);
        AutomationProperties.SetHelpText(ReplaceChoice, ReplaceConsequence.Text);
        var text = TransferConflictPromptFormatter.Format(context);
        Title = text.Title;
        // Paste as makes links, not a transfer.
        CloseButtonText = context.Links ? "Stop" : "Stop transfer";
        OperationSummary.Text = text.OperationSummary;
        DestinationSummary.Text = text.DestinationSummary;
        ConflictMessage.Text = text.ConflictSummary;
        ChoiceHint.Text = "";
        ChoiceHint.Visibility = Visibility.Collapsed;
        KeepBothOption.Text = TransferConflictPromptFormatter.KeepBothLabel(null);
        ComparisonCards.Children.Clear();
        ReplaceChoice.IsEnabled = true;
        ReplaceIfNewerChoice.IsEnabled = ReplaceChoice.IsEnabled;
        ReplaceIfDifferentChoice.IsEnabled = ReplaceChoice.IsEnabled;
        ShowConditionalRules(false);
        ChoiceButtons.SelectedIndex = SkipIndex;
        Result = ConflictResolution.Cancel;
    }

    // A dedicated dialog instance uses the regular comparison cards, with
    // two explicit directions in place of the one-way transfer rules.
    internal void SetSyncConflict(SyncPair pair, SyncRow row)
    {
        Title = "Sync conflict";
        CloseButtonText = "Stop sync";
        OperationSummary.Text = $"{pair.Name} · {row.Path}";
        DestinationSummary.Text = "Both files changed after the preview. Check the current versions before continuing.";
        ConflictMessage.Visibility = Visibility.Collapsed;
        ChoiceHint.Visibility = Visibility.Collapsed;
        MoreRules.Visibility = Visibility.Collapsed;
        static ConflictFileSnapshot Current(string root, string relative, SyncStamp stamp) =>
            new(Path.Combine(root, relative), "File", stamp.Size, new DateTime(stamp.Modified, DateTimeKind.Utc));
        SetComparisons([new(Current(pair.Left, row.Path, row.Left), Current(pair.Right, row.Path, row.Right),
            "A replaced copy goes to the Recycle Bin or Versions.", "")], incomingTitle: "Left", existingTitle: "Right");
        ChoiceButtons.Items.Clear();
        foreach (var choice in new[] { "Keep left and replace the right file", "Skip this file",
            "Keep both versions on both sides", "Keep right and replace the left file" })
            ChoiceButtons.Items.Add(new TextBlock { Text = choice, TextWrapping = TextWrapping.Wrap });
        ChoiceButtons.SelectedIndex = SkipIndex;
        ApplyToAll.Content = "Do this for all remaining conflicts in this sync";
        ApplyToAll.IsChecked = false;
    }

    internal SyncConflictDecision SyncDecision => new(ChoiceButtons.SelectedIndex switch
    {
        ReplaceIndex => SyncAction.CopyRight,
        KeepBothIndex => SyncAction.KeepBoth,
        3 => SyncAction.CopyLeft,
        _ => SyncAction.Skip,
    }, ApplyToAllChecked);

    private void MoreRules_Click(object sender, RoutedEventArgs args)
    {
        var show = ChoiceButtons.Items.Count == ReplaceIfNewerIndex;
        ShowConditionalRules(show);
        // Only the user's click is announced; a prompt set up again is not.
        FrameworkElementAutomationPeer.FromElement(MoreRules)?.RaiseNotificationEvent(
            show ? AutomationNotificationKind.ItemAdded : AutomationNotificationKind.ItemRemoved,
            AutomationNotificationProcessing.ImportantMostRecent,
            show
                ? $"Two more choices are shown. {ReplaceIfNewerLabel.Text}. Replace if the files are different."
                : "The two rules are hidden.",
            "ConflictRules");
    }

    private void ShowConditionalRules(bool show)
    {
        // RadioButtons realizes item containers from Items. Inserting and removing
        // the optional choices keeps both layout and keyboard navigation in sync.
        MoreRules.Content = show ? "Fewer rules" : "More rules…";
        var rulesHelp = show
            ? "Hides the two rules."
            : $"Shows two more choices. {ReplaceIfNewerLabel.Text}. Replace if the files are different.";
        AutomationProperties.SetHelpText(MoreRules, rulesHelp);
        if (!show && ChoiceButtons.SelectedIndex >= ReplaceIfNewerIndex)
            ChoiceButtons.SelectedIndex = SkipIndex;
        foreach (var rule in _conditionalRules)
        {
            if (ChoiceButtons.Items.Contains(rule) == show) continue;
            if (show) ChoiceButtons.Items.Add(rule);
            else ChoiceButtons.Items.Remove(rule);
        }
    }

    internal void ComparisonTimedOut()
    {
        SetComparisons([], allowReplace: false);
        ChoiceHint.Text = "The drive took too long to compare these items. Skip, keep both, or stop and try again.";
        ChoiceHint.Visibility = Visibility.Visible;
    }

    public void SetComparisons(IReadOnlyList<TransferConflictComparison> comparisons, bool allowReplace = true,
        string incomingTitle = "Incoming item", string existingTitle = "Existing item")
    {
        ReplaceChoice.IsEnabled = allowReplace && comparisons.Count > 0 && comparisons.All(c => c.CanReplace);
        // A rule replaces too: where nothing may be replaced, it is not offered either.
        ReplaceIfNewerChoice.IsEnabled = ReplaceChoice.IsEnabled;
        ReplaceIfDifferentChoice.IsEnabled = ReplaceChoice.IsEnabled;
        ComparisonCards.Children.Clear();
        _thumbnails?.Cancel();
        _thumbnails = new CancellationTokenSource();
        ShownThumbnails = 0;
        var token = _thumbnails.Token;
        foreach (var comparison in comparisons)
        {
            var columns = new Grid { ColumnSpacing = 16 };
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.Children.Add(FileCard(
                incomingTitle,
                comparison.Incoming,
                TransferConflictPromptFormatter.Badges(comparison.Incoming, comparison.Existing),
                token));
            var existing = FileCard(
                existingTitle,
                comparison.Existing,
                TransferConflictPromptFormatter.Badges(comparison.Existing, comparison.Incoming),
                token);
            Grid.SetColumn(existing, 1);
            columns.Children.Add(existing);
            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(columns);
            card.Children.Add(new TextBlock { Text = comparison.Comparison, TextWrapping = TextWrapping.Wrap });
            ComparisonCards.Children.Add(card);
        }

        var keepBothName = comparisons.Count == 1 ? comparisons[0].KeepBothName : null;
        KeepBothOption.Text = TransferConflictPromptFormatter.KeepBothLabel(keepBothName);
        ChoiceHint.Visibility = Visibility.Collapsed;
        if (comparisons.Count == 0 || comparisons.Any(c => !c.KnownTypes))
        {
            ChoiceHint.Text = "SumaFile could not read both items. Replace is unavailable. Skip, keep both, or stop and try again.";
            ChoiceHint.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(keepBothName))
        {
            ChoiceHint.Text = "The final name can change if someone creates another file during this transfer.";
            ChoiceHint.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// One side of a comparison: its details, and for a picture a thumbnail to their left. The thumbnail is read
    /// after the card is shown and takes its place only when it arrives, so a card never waits for it.
    /// </summary>
    private FrameworkElement FileCard(string title, ConflictFileSnapshot file, IReadOnlyList<string> badges, CancellationToken token)
    {
        var details = FileDetails(title, file, badges);
        if (ThumbnailLoader is not { } load || !file.HasThumbnail)
        {
            return details;
        }

        var card = new Grid { ColumnSpacing = 10 };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var picture = new Image { Width = ThumbnailSize, Height = ThumbnailSize, Stretch = Stretch.Uniform };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(picture, $"{title} picture");
        var frame = new Border
        {
            Width = ThumbnailSize,
            Height = ThumbnailSize,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = picture,
        };
        card.Children.Add(frame);
        Grid.SetColumn(details, 1);
        card.Children.Add(details);
        _ = ShowThumbnailAsync(frame, picture, file.Path, load, token);
        return card;
    }

    private const double ThumbnailSize = 64;

    private async Task ShowThumbnailAsync(
        Border frame,
        Image picture,
        string path,
        Func<string, CancellationToken, Task<ImageSource?>> load,
        CancellationToken token)
    {
        try
        {
            var source = await load(path, token);
            if (source is null || token.IsCancellationRequested)
            {
                return;
            }

            picture.Source = source;
            frame.Visibility = Visibility.Visible;
            ShownThumbnails++;
        }
        catch (Exception)
        {
            // A card without its picture is still a whole card: the details are what the choice is made on.
        }
    }

    private static StackPanel FileDetails(string title, ConflictFileSnapshot file, IReadOnlyList<string> badges)
    {
        var card = new StackPanel { Spacing = 4 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        foreach (var badge in badges)
        {
            header.Children.Add(Badge(badge));
        }

        card.Children.Add(header);
        card.Children.Add(new TextBlock { Text = file.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        card.Children.Add(new TextBlock { Text = file.Description, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        return card;
    }

    private static Border Badge(string text)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 0, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = 11 },
        };
        border.BorderBrush = Application.Current.Resources.TryGetValue("SfBorderBrush", out var brush) && brush is Brush borderBrush
            ? borderBrush
            : new SolidColorBrush(Microsoft.UI.Colors.Gray);

        return border;
    }
}
