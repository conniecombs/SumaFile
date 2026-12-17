using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class LabelsDialog : ContentDialog
{
    private readonly ExplorerWorkspace _workspace;
    private Tag[] _tags = [];
    private Tag? _current;
    private bool _busy, _ready;

    internal LabelsDialog(XamlRoot root, ExplorerWorkspace workspace)
    {
        _workspace = workspace;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 330, 430);
        Body.MaxHeight = Math.Max(260, root.Size.Height - 208);
        foreach (var (name, code) in AccentColors.Palette)
        {
            var swatch = new Button
            {
                Width = 32, Height = 32, Padding = new Thickness(0),
                Content = new Ellipse { Width = 16, Height = 16, Fill = LabelItem.ColorBrush(code) },
            };
            ToolTipService.SetToolTip(swatch, name);
            AutomationProperties.SetName(swatch, $"Use {name} {code}");
            swatch.Click += (_, _) => Hex.Text = code;
            Palette.Children.Add(swatch);
        }
        Closing += (_, e) => e.Cancel = _busy;
        Populate(null);
    }

    private void Populate(long? selected)
    {
        _ready = false;
        _tags = _workspace.AllTags.ToArray();
        Library.ItemsSource = new[] { "+  New label" }.Concat(_tags.Select(tag => tag.Name)).ToArray();
        Library.SelectedIndex = Array.FindIndex(_tags, tag => tag.Id == selected) + 1;
        _ready = true;
        LoadLabel();
    }

    private void Choose(object sender, SelectionChangedEventArgs e) { if (_ready) LoadLabel(); }

    private void LoadLabel()
    {
        _current = Library.SelectedIndex > 0 ? _tags[Library.SelectedIndex - 1] : null;
        _ready = false;
        LabelName.Text = _current?.Name ?? "";
        Hex.Text = _current?.Color ?? AccentColors.Palette[4].Hex;
        _ready = true;
        var count = _current == null ? 0 : _workspace.FilesWithTag(_current.Id).Count;
        Scope.Text = _current == null ? "Choose a color and enter a name, then assign the label from the file menu."
            : count == 1 ? "Used on 1 item." : $"Used on {count:N0} items.";
        Save.Content = _current == null ? "Create label" : "Save changes";
        Delete.Visibility = _current == null ? Visibility.Collapsed : Visibility.Visible;
        Confirm.Visibility = Visibility.Collapsed;
        Form.Visibility = Visibility.Visible;
        Check();
    }

    private void Typing(object sender, TextChangedEventArgs e) { if (_ready) Check(); }

    private bool Check()
    {
        var name = LabelName.Text.Trim();
        var code = Hex.Text;
        var valid = code.Length == 7 && code[0] == '#' && code.Skip(1).All(Uri.IsHexDigit);
        Sample.Fill = LabelItem.ColorBrush(valid ? code : "");
        var problem = !valid ? "Enter a color in #RRGGBB format." : name.Any(char.IsControl) ? "Use a single line for the name."
            : _tags.Any(tag => tag.Id != _current?.Id && name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase))
                ? "That name is already in use." : "";
        Feedback.Text = problem;
        return Save.IsEnabled = name.Length > 0 && problem.Length == 0 &&
            (name != _current?.Name || !code.Equals(_current?.Color, StringComparison.OrdinalIgnoreCase));
    }

    private void AskDelete(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        Form.Visibility = Visibility.Collapsed;
        Confirm.Visibility = Visibility.Visible;
        Warning.Text = $"Delete “{_current.Name}” from every item? The files will stay in place. This cannot be undone.";
        Feedback.Text = "";
    }
    private void CancelDelete(object sender, RoutedEventArgs e) => LoadLabel();
    private async void SaveClicked(object sender, RoutedEventArgs e) { if (Check()) await UpdateAsync(false); }
    private async void DeleteClicked(object sender, RoutedEventArgs e) => await UpdateAsync(true);

    private async Task UpdateAsync(bool remove)
    {
        if (_busy) return;
        _busy = true;
        Body.IsEnabled = false;
        try
        {
            long? id = _current?.Id;
            var name = LabelName.Text.Trim();
            var color = Hex.Text.ToUpperInvariant();
            if (remove && id.HasValue)
            {
                await _workspace.DeleteTagDefinitionAsync(id.Value);
                id = null;
            }
            else if (id.HasValue) await _workspace.UpdateTagAsync(id.Value, name, color);
            else id = (await _workspace.CreateLabelAsync(name, color)).Id;
            Populate(id);
            Feedback.Text = remove ? "Label removed." : $"Saved “{name}”.";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally
        {
            _busy = false;
            Body.IsEnabled = true;
        }
    }
}

public sealed partial class MainWindow
{
    private async Task ManageLabelsAsync()
    {
        if (_workspace is not { } workspace) return;
        await workspace.RefreshLabelsAsync();
        if (_workspace == workspace) await DialogHost.ShowAsync(new LabelsDialog(Content.XamlRoot, workspace));
    }
}
