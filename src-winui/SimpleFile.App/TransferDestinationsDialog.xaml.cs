using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed class DestinationRow
{
    internal DestinationRow(TransferPlace place) => (Caption, Path, Kind) = (place.Name, place.Path, place.Kind);
    public string Caption { get; }
    public string Path { get; }
    public string Kind { get; }
}

public sealed partial class TransferDestinationsDialog : ContentDialog
{
    private readonly TransferDestinations _plan;
    private readonly TransferPlace[] _suggestions;
    private readonly Func<string?, Task<string?>> _browse;
    private readonly FileOperationService _files;
    private readonly DestinationLists _library;
    private readonly Dictionary<string, TextBlock> _estimates = [];
    private CancellationTokenSource? _work;
    private bool _ready;
    internal bool Moving => Move.IsChecked == true;
    internal string[] Confirmed { get; private set; } = [];

    internal TransferDestinationsDialog(XamlRoot root, ExplorerWorkspace workspace, TransferDestinations plan,
        Func<string?, Task<string?>> browse)
    {
        _files = workspace.FileOps!;
        _library = new(_files);
        _suggestions = TransferPlace.Suggestions(workspace);
        _browse = browse;
        _plan = plan;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 355, 670);
        Body.MaxHeight = Math.Max(260, root.Size.Height - 210);
        Resources["ContentDialogMaxWidth"] = Body.Width + 64;
        Scope.Text = plan.Sources.Length == 1 ? Path.GetFileName(plan.Sources[0]) : $"{plan.Sources.Length:N0} selected items";
        ToolTipService.SetToolTip(Scope, string.Join("\n", plan.Sources.Take(8)));
        _ready = true;
        Refresh();
        Opened += (_, _) => Address.Focus(FocusState.Programmatic);
        Closing += (_, _) =>
        {
            _ready = false;
            _work?.Cancel();
        };
    }

    private void Refresh()
    {
        var count = _plan.Targets.Count;
        Move.IsEnabled = count < 2;
        Heading.Text = count == 0 ? "Choose a destination" : count == 1 ? "1 destination" : $"{count} destinations";
        PrimaryButtonText = Moving ? "Move here" : count > 1 ? $"Copy to {count} folders" : "Copy here";
        Message.Text = Moving ? "Move to one folder. Review the destination before moving your originals."
            : count > 1 ? "Each folder gets a separate copy job with its own progress, conflicts and Undo."
            : "Click a place to add it. For multiple copies, add more destinations.";
        TargetsPanel.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Filter();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var idle = _work is null;
        Copy.IsEnabled = idle;
        Move.IsEnabled = idle && _plan.Targets.Count < 2;
        IsPrimaryButtonEnabled = Estimate.IsEnabled = idle && !InLibrary && _plan.Targets.Count > 0;
        ShowLists.IsEnabled = idle;
        UpdateListButtons(idle);
        var adding = idle && _plan.Targets.Count < (Moving ? 1 : TransferDestinations.Maximum);
        Browse.IsEnabled = Address.IsEnabled = Places.IsEnabled = adding;
        Add.IsEnabled = adding && Address.Text.Trim().Length > 0;
        Targets.IsHitTestVisible = idle;
    }

    private void FilterPlaces(object sender, TextChangedEventArgs args)
    {
        if (!_ready) return;
        Filter();
        UpdateButtons();
    }

    private void Filter()
    {
        var terms = Address.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Places.ItemsSource = _suggestions.Where(place => !_plan.IsSourceFolder(place.Path) && place.Matches(terms)
            && !_plan.Targets.Any(target => PathRules.PathsEqual(target.Path, place.Path)))
            .Select(place => new DestinationRow(place)).ToArray();
    }

    private void ActionChanged(object sender, RoutedEventArgs args)
    {
        if (!_ready) return;
        foreach (var note in _estimates.Values) note.Visibility = Visibility.Collapsed;
        Refresh();
    }

    private void BrowseClicked(object sender, RoutedEventArgs args) =>
        Run(async token =>
        {
            var path = await _browse(_plan.Targets.FirstOrDefault()?.Path);
            if (!_ready || token.IsCancellationRequested) return;
            if (path is { Length: > 0 }) await AddAsync(path, token);
            else Refresh();
        });

    private void Pick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is DestinationRow row) Run(token => AddAsync(row.Path, token));
    }

    private void AddressKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        if (Add.IsEnabled) AddClicked(sender, args);
    }

    private void AddClicked(object sender, RoutedEventArgs args)
    {
        var path = Address.Text.Trim();
        if (!Path.IsPathFullyQualified(path.Trim('"')) && Places.Items.Count == 1)
            path = ((DestinationRow)Places.Items[0]).Path;
        Run(token => AddAsync(path, token));
    }

    private async Task AddAsync(string path, CancellationToken token)
    {
        var target = await _plan.AddAsync(path, Moving, token);
        if (!_ready) return;
        DisplayAdditions([target]);
    }

    private void DisplayAdditions(TransferTarget[] additions)
    {
        foreach (var target in additions) AddCard(target);
        var last = Targets.Children[^1];
        Address.Text = "";
        Refresh();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_ready) return;
            last.StartBringIntoView();
            if (Address.IsEnabled) Address.Focus(FocusState.Programmatic);
        });
    }

    private void AddCard(TransferTarget target)
    {
        var card = new Grid
        {
            Padding = new Thickness(12, 6, 6, 6), ColumnSpacing = 8, CornerRadius = new CornerRadius(5),
            Background = ThemeResourceLookup.Brush(this, "SfBgTertiaryBrush"),
        };
        card.ColumnDefinitions.Add(new ColumnDefinition());
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lines = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = target.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        lines.Children.Add(title);
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        _estimates[target.Path] = note;
        lines.Children.Add(note);
        card.Children.Add(lines);
        var remove = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }, Padding = new Thickness(8, 5, 8, 5) };
        AutomationProperties.SetName(remove, $"Remove {target.Path}");
        ToolTipService.SetToolTip(remove, "Remove destination");
        remove.Click += (_, _) =>
        {
            if (_work is not null) return;
            _plan.Remove(target);
            _estimates.Remove(target.Path);
            Targets.Children.Remove(card);
            Refresh();
        };
        Grid.SetColumn(remove, 1);
        card.Children.Add(remove);
        Targets.Children.Add(card);
    }

    private void CheckSpace(object sender, RoutedEventArgs args) => Run(async token =>
    {
        var move = Moving;
        var estimates = new List<(TransferTarget Target, TransferSpace Space)>();
        foreach (var target in _plan.Targets)
        {
            token.ThrowIfCancellationRequested();
            Message.Text = "Checking space…";
            var note = _estimates[target.Path];
            try
            {
                var check = await _files.PreflightTransferAsync(_plan.Sources, target.Path, move, token)
                    .WaitAsync(TimeSpan.FromSeconds(8), token);
                if (!_ready) return;
                var space = TransferSpace.WithChoices(check, _plan.Sources, "replace", new Dictionary<string, string>());
                estimates.Add((target, space));
                note.Text = space.Summary() + (check.TakenFiles == 0 ? "" : $"   ·   {check.TakenFiles:N0} existing");
                note.Foreground = ThemeResourceLookup.Brush(this, space.Tight ? "SystemFillColorCriticalBrush" : "SfTextMutedBrush");
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                note.Text = $"Could not estimate space. {error.Message}";
            }
            note.Visibility = Visibility.Visible;
        }
        var shared = estimates.GroupBy(item => item.Target.Volume, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => (Root: Path.GetPathRoot(group.First().Target.Resolved),
                Space: TransferSpace.Together(group.Select(pair => pair.Space))))
            .OrderByDescending(item => item.Space.Tight);
        var groups = shared.Select(item => $"{item.Root} combined   ·   {item.Space.Summary()}");
        Message.Text = string.Join("\n", groups.Append(estimates.Count == _plan.Targets.Count
            ? "Each estimate assumes existing files are replaced."
            : "Some estimates are missing. Check these folders before starting."));
    });

    private void Submit(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (InLibrary) return;
        Run(async token =>
        {
            var folders = await _plan.ConfirmAsync(Moving, token);
            if (!_ready || token.IsCancellationRequested) return;
            Confirmed = folders;
            Hide();
        });
    }

    private async void Run(Func<CancellationToken, Task> action)
    {
        if (!_ready || _work is not null) return;
        using var work = new CancellationTokenSource();
        _work = work;
        UpdateButtons();
        if (InLibrary) ListStatus.Text = "Checking saved destinations…";
        else Message.Text = "Checking destination…";
        try
        {
            // Finish the click before hiding a dialog or replacing a list.
            await Task.Yield();
            await action(work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_ready) (InLibrary ? ListStatus : Message).Text = error.Message;
        }
        finally
        {
            _work = null;
            if (_ready) UpdateButtons();
        }
    }
}
