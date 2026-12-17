using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed class LabelItem(Tag tag, string usage)
{
    public long Id => tag.Id;
    public string Name => tag.Name;
    public string Usage => usage;
    public string Accessible => $"{Name}, {Usage}";
    public SolidColorBrush Brush => ColorBrush(tag.Color);

    internal static SolidColorBrush ColorBrush(string code)
    {
        var hex = code.TrimStart('#');
        if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }
}

public sealed partial class TagPickerDialog : ContentDialog
{
    private readonly LabelSelection _selection;
    private readonly LabelItem[] _items;
    private bool _ready;
    private LabelAction Mode => (LabelAction)Action.SelectedIndex;
    internal LabelChange[] Planned { get; private set; } = [];

    internal TagPickerDialog(XamlRoot root, LabelSelection selection, IReadOnlyList<Tag> tags, string first)
    {
        _selection = selection;
        _items = tags.Select(tag => new LabelItem(tag, $"{selection.Using(tag.Id):N0} of {selection.Count:N0}")).ToArray();
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 300, 430);
        Body.Height = Math.Clamp(root.Size.Height - 230, 260, Math.Clamp(180 + _items.Length * 42, 310, 510));
        Scope.Text = selection.Count == 1 ? first : $"{selection.Count:N0} selected   ·   {selection.Assigned:N0} already labeled";
        TagsList.ItemsSource = _items;
        Action.SelectedIndex = (int)(selection.Mixed ? LabelAction.Add : LabelAction.Replace);
        Loaded += (_, _) => Reset();
    }

    private void Reset()
    {
        _ready = false;
        TagsList.SelectedItems.Clear();
        if (Mode == LabelAction.Replace)
        {
            var shared = _selection.Common.ToHashSet();
            foreach (var item in _items.Where(label => shared.Contains(label.Id))) TagsList.SelectedItems.Add(item);
        }
        TagsList.IsEnabled = Mode != LabelAction.Clear;
        Help.Text = _items.Length == 0 ? "Choose Manage to create a label." : Mode switch
        {
            LabelAction.Add => "Keep existing labels and add the ones checked below.",
            LabelAction.Remove => "Remove only the labels checked below.",
            LabelAction.Replace => "Each selected item will have exactly the checked labels.",
            _ => "Remove all labels from these items. Your files will stay in place.",
        };
        _ready = true;
        Preview();
    }

    private void ChangeMode(object sender, SelectionChangedEventArgs e) { if (_ready) Reset(); }
    private void ChangeSelection(object sender, SelectionChangedEventArgs e) { if (_ready) Preview(); }

    private void Preview()
    {
        Planned = _selection.Changes(Mode, TagsList.SelectedItems.OfType<LabelItem>().Select(item => item.Id));
        int count = Planned.Sum(edit => edit.Paths.Length);
        IsPrimaryButtonEnabled = count > 0;
        PrimaryButtonText = Mode == LabelAction.Clear ? "Clear labels" : "Apply";
        Summary.Text = count switch
        {
            0 => "No labels will change.",
            1 => "1 item will change. Use Ctrl+Z to undo.",
            _ => $"{count:N0} items will change. Use Ctrl+Z to undo.",
        };
    }
}
