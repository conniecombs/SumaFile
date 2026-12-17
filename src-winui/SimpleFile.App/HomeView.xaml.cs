using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

internal sealed record HomeAction(string Name, string Detail, string Glyph, Func<Task> Execute, string Color = "SfAccentBrush", string? Caption = null);
internal sealed record HomeGroup(HomeSection Section, HomeAction[] Items, string Empty, HomeAction Action);

public sealed partial class HomeView : UserControl
{
    private readonly Action<HomeAction> _choose;
    private int _columns;

    internal HomeView(string location, Action close, Action customize, Action help,
        Action<string> search, Action<HomeAction> choose)
    {
        InitializeComponent();
        PathCaptionView.Attach(Location, location, 35);
        ToolTipService.SetToolTip(Location, location);
        _choose = choose;
        Back.Click += (_, _) => close();
        Customize.Click += (_, _) => customize();
        HelpButton.Click += (_, _) => help();
        Find.Click += (_, _) => search(Search.Text);
        Search.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            search(Search.Text);
        };
        SizeChanged += (_, _) => LayoutSections();
        Loaded += (_, _) => Back.Focus(FocusState.Programmatic);
    }

    internal string SearchText => Search.Text;

    private Brush Theme(string name) => ThemeResourceLookup.Brush(this, name);
    private TextBlock Label(string text, int size, bool muted = false) => new()
    {
        Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme(muted ? "SfTextMutedBrush" : "SfTextPrimaryBrush"),
    };

    private Button ActionButton(HomeAction action, bool shortcut = false)
    {
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var title = Label(action.Name, shortcut ? 14 : 13);
        title.FontWeight = shortcut ? FontWeights.SemiBold : FontWeights.Medium;
        text.Children.Add(title);
        if (!shortcut && action.Detail.Length > 0)
        {
            var detail = Label(action.Detail, 12, true);
            PathCaptionView.Attach(detail, action.Caption ?? action.Detail, 27);
            text.Children.Add(detail);
        }
        var glyph = new FontIcon { Glyph = action.Glyph, Foreground = Theme(action.Color), FontSize = shortcut ? 18 : 15 };
        var panel = new Grid { ColumnSpacing = 12, Children = { glyph, text } };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SfGhostButtonStyle"], Content = panel,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = shortcut ? new Thickness(14, 11, 14, 11) : new Thickness(9, 6, 9, 6),
        };
        if (shortcut)
        {
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.Background = Theme("SfAccentSoftBrush");
            button.CornerRadius = new CornerRadius(8);
        }
        button.Click += (_, _) => _choose(action);
        AutomationProperties.SetName(button, string.IsNullOrEmpty(action.Detail) ? action.Name : $"{action.Name} {action.Detail}");
        ToolTipService.SetToolTip(button, string.IsNullOrEmpty(action.Detail) ? action.Name : action.Detail);
        return button;
    }

    private Border Group(HomeGroup group)
    {
        var title = Label(HomePreferences.Label(group.Section), 16);
        title.FontWeight = FontWeights.SemiBold;
        var action = new Button
        {
            Style = (Style)Application.Current.Resources["SfGhostButtonStyle"], Content = group.Action.Name,
            Foreground = Theme("SfAccentBrush"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right,
        };
        action.Click += (_, _) => _choose(group.Action);
        var head = new Grid { Margin = new Thickness(9, 0, 0, 4), Children = { title, action } };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(action, 1);
        var body = new StackPanel { Children = { head }, Spacing = 2 };
        foreach (var item in group.Items) body.Children.Add(ActionButton(item));
        if (group.Items.Length == 0)
        {
            var help = Label(group.Empty, 13, true);
            help.TextWrapping = TextWrapping.Wrap;
            help.Margin = new Thickness(9, 10, 9, 16);
            body.Children.Add(help);
        }
        return new Border
        {
            Child = body, Background = Theme("SfBgSecondaryBrush"), BorderBrush = Theme("SfBorderBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Padding = new Thickness(10),
        };
    }

    internal void ShowContent(IEnumerable<HomeAction> shortcuts, IEnumerable<HomeGroup> groups, string message)
    {
        Message.Text = message;
        Shortcuts.Children.Clear();
        foreach (var shortcut in shortcuts) Shortcuts.Children.Add(ActionButton(shortcut, true));
        Sections.Children.Clear();
        foreach (var group in groups)
        {
            var block = Group(group);
            Sections.Children.Add(block);
        }
        _columns = 0;
        LayoutSections();
    }

    private void LayoutSections()
    {
        var count = ActualWidth >= 820 ? 2 : 1;
        if (_columns == count) return;
        _columns = count;
        static void Place(Grid grid, int columns)
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < grid.Children.Count; index++)
            {
                if (index % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow((FrameworkElement)grid.Children[index], index / columns);
                Grid.SetColumn((FrameworkElement)grid.Children[index], index % columns);
            }
        }
        Place(Sections, count);
        Place(Shortcuts, count * 2);
        Grid.SetColumn(SearchHost, count == 2 ? 1 : 0);
        Grid.SetRow(SearchHost, count == 2 ? 0 : 1);
        Grid.SetColumnSpan(SearchHost, count == 2 ? 1 : 2);
    }
}
