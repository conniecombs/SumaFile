using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class DisplayRulesDialog : ContentDialog
{
    private readonly List<DisplayRule> _rules;
    private readonly IReadOnlyList<DisplayRule> _examples = DisplayRule.Examples;
    private readonly FileEntry[] _sample;
    private readonly bool _demo;
    private bool _loading = true;
    private int _index = -1;
    internal DisplayRules Result { get; private set; }

    internal DisplayRulesDialog(XamlRoot root, DisplayRules rules, FileEntry[] sample)
    {
        Result = rules;
        _rules = [.. rules.Rules];
        _demo = sample.Length == 0;
        _sample = _demo
            ? [Example("Project notes.txt", 14520, 1), Example("Sunset.jpg", 4_480_200, 6), Example("Assets.zip", 1_230_700_000, 0)]
            : sample;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 135, 340, 840);
        Body.Height = Math.Clamp(root.Size.Height - 225, 290, 565);
        if (Body.Width < 675)
        {
            Grid.SetColumn(Inspector, 0);
            Grid.SetRow(Inspector, 1);
            RightColumn.Width = new GridLength(0);
            Surface.ColumnSpacing = 0;
            Library.Height = 136;
        }
        Examples.ItemsSource = _examples.Select(recipe => recipe.Name).Append("Custom").ToArray();
        Examples.SelectedIndex = 0;
        Density.ItemsSource = Enum.GetNames<RowSpacing>();
        Density.SelectedIndex = (int)rules.Spacing;
        Effect.ItemsSource = new[] { "Column", "Blue", "Green", "Amber", "Red", "Bold" };
        PreviewTitle.Text = _demo ? "Preview on example files" : "Preview in this folder";
        Rebuild(0);
    }

    private static FileEntry Example(string name, ulong bytes, int days) => new()
    {
        Name = name, Path = Path.Combine(@"C:\Samples", name), Size = bytes,
        Created = DateTimeOffset.Now.AddDays(-10).ToString("O"), Modified = DateTimeOffset.Now.AddDays(-days).ToString("O"),
    };

    private string Label(int index)
    {
        var rule = _rules[index];
        return $"{rule.Name}  ·  {rule.Effect}";
    }

    private void Rebuild(int index)
    {
        _loading = true;
        Library.Items.Clear();
        for (int i = 0; i < _rules.Count; i++)
            Library.Items.Add(new ListViewItem { Content = Label(i) });
        Library.SelectedIndex = _rules.Count == 0 ? -1 : Math.Clamp(index, 0, _rules.Count - 1);
        if (Library.SelectedItem != null) Library.ScrollIntoView(Library.SelectedItem);
        Empty.Visibility = _rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"{_rules.Count} / {DisplayRules.Maximum}";
        Add.IsEnabled = _rules.Count < DisplayRules.Maximum;
        LoadRule();
    }

    private void LoadRule()
    {
        _loading = true;
        _index = Library.SelectedIndex;
        RuleName.IsEnabled = Formula.IsEnabled = Effect.IsEnabled = Remove.IsEnabled = _index >= 0;
        MoveUp.IsEnabled = _index > 0;
        MoveDown.IsEnabled = _index >= 0 && _index < _rules.Count - 1;
        var rule = _index >= 0 ? _rules[_index] : null;
        RuleName.Text = rule?.Name ?? "";
        Formula.Text = rule?.Formula ?? "";
        Effect.SelectedIndex = (int)(rule?.Effect ?? DisplayEffect.Column);
        _loading = false;
        Refresh();
    }

    private void OnSelected(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading) LoadRule();
    }

    private void OnAdd(object sender, RoutedEventArgs args)
    {
        if (_rules.Count >= DisplayRules.Maximum) return;
        var i = Examples.SelectedIndex;
        var item = i >= 0 && i < _examples.Count
            ? _examples[i] : new DisplayRule("Custom", "upper(stem)");
        string name = item.Name;
        for (var number = 2; _rules.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)); number++)
            name = item.Name + " " + number;
        _rules.Add(item with { Name = name, Id = Guid.NewGuid() });
        Rebuild(_rules.Count - 1);
        if (Body.Width < 675) RuleName.StartBringIntoView();
    }

    private void OnMove(object sender, RoutedEventArgs args)
    {
        int target = _index + (ReferenceEquals(sender, MoveUp) ? -1 : 1);
        if (_index < 0 || target < 0 || target >= _rules.Count) return;
        (_rules[target], _rules[_index]) = (_rules[_index], _rules[target]);
        Rebuild(target);
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (_index < 0) return;
        _rules.RemoveAt(_index);
        Rebuild(_index);
    }

    private void OnApply(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Refresh();
        args.Cancel = !IsPrimaryButtonEnabled;
    }

    private void OnEdit(TextBox sender, TextBoxTextChangingEventArgs args) => Refresh();
    private void OnEffect(object sender, SelectionChangedEventArgs args) => Refresh();
    private void OnSpacing(object sender, SelectionChangedEventArgs args) => Refresh();

    private void Refresh()
    {
        if (_loading || Density.SelectedIndex < 0) return;
        Samples.Children.Clear();
        if (_index >= 0 && Effect.SelectedIndex >= 0)
        {
            _rules[_index] = _rules[_index] with { Name = RuleName.Text, Formula = Formula.Text, Effect = (DisplayEffect)Effect.SelectedIndex };
            ((ListViewItem)Library.Items[_index]).Content = Label(_index);
        }
        HintText.Text = Effect.SelectedIndex == 0
            ? "Return a value to display and sort. Missing results appear as a dash."
            : "Return true to highlight the name. Use a condition like size > 10MiB.";
        try
        {
            Result = new DisplayRules(_rules, (RowSpacing)Density.SelectedIndex);
            IsPrimaryButtonEnabled = true;
            Status.Foreground = (Brush)Application.Current.Resources["SfTextMutedBrush"];
            Status.Text = "New columns appear in the current pane in Details. Highlights and row spacing apply to both panes.";
            if (_index < 0) return;
            var rule = Result.Rules[_index];
            var expression = FileExpression.Parse(rule.Formula);
            var now = DateTimeOffset.Now;
            foreach (var file in _sample)
            {
                string value;
                try
                {
                    var data = FileVariables.From(file, now);
                    value = rule.Effect == DisplayEffect.Column ? expression.Format(data)
                        : expression.Matches(data) ? rule.Effect.ToString() : "No match";
                }
                catch (InvalidDataException) { value = "Unavailable"; }
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(Cell(file.Name));
                var result = Cell(value);
                Grid.SetColumn(result, 1);
                row.Children.Add(result);
                Samples.Children.Add(row);
            }
        }
        catch (InvalidDataException ex)
        {
            Status.Foreground = (Brush)Application.Current.Resources["SfDecorationDeletedBrush"];
            Status.Text = ex.Message;
            IsPrimaryButtonEnabled = false;
        }
    }

    private static TextBlock Cell(string value)
    {
        var block = new TextBlock { Text = value, FontSize = 13, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(block, value);
        return block;
    }
}
