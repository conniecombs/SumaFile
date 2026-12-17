using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class HelpWindow : Window
{
    private readonly Func<HelpCatalog> _read;
    private HelpCatalog _catalog;
    private bool _closed;

    internal HelpWindow(Func<HelpCatalog> read, Action<string> open)
    {
        _read = read;
        _catalog = read();
        InitializeComponent();
        SecondaryWindowChrome.Apply(this, "SumaFile Help", 900, 670, cancel: Cancel);
        SecondaryWindowChrome.ApplyMinimum(this, 430, 390);
        Search.TextChanged += (_, _) => Filter();
        Search.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Down) return;
            if (!KeysVisible && CompactTopics.Visibility == Visibility.Visible && CompactTopics.Items.Count > 0)
            {
                args.Handled = CompactTopics.Focus(FocusState.Keyboard);
                CompactTopics.IsDropDownOpen = true;
                return;
            }
            var list = KeysVisible ? KeysList : Topics;
            if (list.Items.Count > 0) args.Handled = list.Focus(FocusState.Keyboard);
        };
        Mode.SelectionChanged += (_, _) => Filter();
        Topics.SelectionChanged += (_, _) => ReadTopic();
        CompactTopics.SelectionChanged += (_, _) =>
        {
            if (CompactTopics.SelectedItem is HelpResult row) Topics.SelectedItem = row;
        };
        Guide.SizeChanged += (_, args) => LayoutGuide(args.NewSize.Width);
        ChangedOnly.Checked += (_, _) => Filter();
        ChangedOnly.Unchecked += (_, _) => Filter();
        Done.Click += (_, _) => Close();
        EditKeys.Click += (_, _) => open("customize-shortcuts");
        OpenAction.Click += (_, _) =>
        {
            if (!KeysVisible && Topics.SelectedItem is HelpResult row) open(row.Action.Id);
        };
        Activated += (_, args) =>
        {
            if (_closed || args.WindowActivationState == WindowActivationState.Deactivated) return;
            _catalog = _read();
            Filter(keepTopic: true);
        };
        Closed += (_, _) => _closed = true;
    }

    private bool KeysVisible => Mode.SelectedItem == KeysTab;

    internal void ShowSection(bool shortcuts)
    {
        Search.Text = "";
        ChangedOnly.IsChecked = false;
        Mode.SelectedItem = shortcuts ? KeysTab : GuideTab;
        Filter();
        Activate();
        DispatcherQueue.TryEnqueue(() => { if (!_closed) Search.Focus(FocusState.Programmatic); });
    }

    private void FocusSearch(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Search.Focus(FocusState.Keyboard);
        Search.SelectAll();
        args.Handled = true;
    }

    private void Cancel()
    {
        if (Search.Text.Length == 0) Close();
        else
        {
            Search.Text = "";
            Search.Focus(FocusState.Keyboard);
        }
    }

    private void LayoutGuide(double width)
    {
        if (width <= 0) return;
        var stacked = width < 620;
        Guide.ColumnDefinitions[0].Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(260);
        Guide.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Guide.ColumnSpacing = stacked ? 0 : 20;
        Topics.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        CompactTopics.Visibility = stacked ? Visibility.Visible : Visibility.Collapsed;
        Guide.RowDefinitions[0].Height = stacked ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Guide.RowDefinitions[1].Height = stacked ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        Guide.RowSpacing = stacked ? 10 : 0;
        Grid.SetColumn(Reading, stacked ? 0 : 1);
        Grid.SetRow(Reading, stacked ? 1 : 0);
        if (!stacked && Topics.SelectedItem is not null) Topics.ScrollIntoView(Topics.SelectedItem);
    }

    private void Filter(bool keepTopic = false)
    {
        var shortcuts = KeysVisible;
        var query = Search.Text.Trim();
        var topics = _catalog.Topics(query);
        var modified = shortcuts && ChangedOnly.IsChecked == true;
        var bindings = _catalog.Shortcuts(query, modified);
        GuideTab.Text = $"Task guide ({topics.Length})";
        KeysTab.Text = $"Shortcuts ({bindings.Length})";
        Search.PlaceholderText = shortcuts ? "Search actions or keys   (Ctrl+F)" : "Search tasks   (Ctrl+F)";
        ChangedOnly.Visibility = shortcuts ? Visibility.Visible : Visibility.Collapsed;
        Guide.Visibility = !shortcuts && topics.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        KeysList.Visibility = shortcuts && bindings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shortcuts)
        {
            KeysList.ItemsSource = bindings;
            if (!keepTopic && bindings.Length > 0) KeysList.ScrollIntoView(bindings[0], ScrollIntoViewAlignment.Leading);
        }
        else
        {
            var previous = keepTopic ? (Topics.SelectedItem as HelpResult)?.Topic : null;
            CompactTopics.ItemsSource = topics;
            Topics.ItemsSource = topics;
            Topics.SelectedItem = topics.FirstOrDefault(t => t.Topic == previous) ?? topics.FirstOrDefault();
            if (Topics.SelectedItem is not null) Topics.ScrollIntoView(Topics.SelectedItem);
        }
        var count = shortcuts ? bindings.Length : topics.Length;
        Empty.Text = count > 0 ? "" : modified ? "No matching custom shortcuts. Clear Customized only to see all assignments."
            : shortcuts && topics.Length > 0 ? "No matching shortcuts. Try the Task guide."
            : !shortcuts && bindings.Length > 0 ? "No matching tasks. Try Shortcuts." : "No matches. Try fewer words.";
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = shortcuts ? $"{count} {(count == 1 ? "shortcut" : "shortcuts")} · Current bindings"
            : $"{count} {(count == 1 ? "task" : "tasks")} · Available offline";
    }

    private void ReadTopic()
    {
        if (Topics.SelectedItem is not HelpResult row) return;
        CompactTopics.SelectedItem = row;
        TitleText.Text = row.Title;
        Introduction.Text = row.Topic.Introduction;
        Steps.Children.Clear();
        foreach (var step in row.Topic.Steps)
        {
            var number = new TextBlock
            {
                Text = (Steps.Children.Count + 1).ToString(), FontWeight = FontWeights.SemiBold,
                Foreground = ThemeResourceLookup.Brush(Body, "SfAccentBrush"), Width = 18,
            };
            var text = new TextBlock
            {
                Text = step, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            };
            var line = new Grid { ColumnSpacing = 9, Children = { number, text } };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(text, 1);
            Steps.Children.Add(line);
        }
        ActionText.Text = row.Action.Label.TrimEnd('…');
        AutomationProperties.SetName(OpenAction, ActionText.Text);
        BindingText.Text = string.IsNullOrEmpty(row.Action.Shortcut) ? "Opens in your current workspace"
            : $"Current shortcut   {row.Action.Shortcut}";
        Reading.ChangeView(null, 0, null, true);
    }
}
