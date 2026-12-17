using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class TabOptionsDialog : ContentDialog
{
    private string _color = "";
    internal TabOptions Options => new(Alias.Text.Trim(), _color, LockFolder.IsChecked == true);

    internal TabOptionsDialog(XamlRoot root, FileTab tab)
    {
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 110, 332, 430);
        Body.MaxHeight = Math.Max(210, root.Size.Height - 200);
        Folder.Text = tab.Path;
        ToolTipService.SetToolTip(Folder, tab.Path);
        Alias.MaxLength = TabOptions.MaximumName;
        Alias.PlaceholderText = tab.Title;
        Alias.Text = tab.Options.Label;
        LockFolder.IsChecked = tab.Options.Locked;
        AddSwatch("Default", "");
        foreach (var (name, color) in AccentColors.Palette) AddSwatch(name, color);
        Choose(tab.Options.Color);
        Opened += (_, _) =>
        {
            Alias.Focus(FocusState.Programmatic);
            Alias.SelectAll();
        };
    }

    private void AddSwatch(string name, string color)
    {
        var button = new ToggleButton
        {
            Tag = color, Width = 32, Height = 32, Padding = new Thickness(0),
            Content = color.Length == 0
                ? new FontIcon { Glyph = "\uE711", FontSize = 12 }
                : new Ellipse { Fill = LabelItem.ColorBrush(color), Width = 16, Height = 16 },
        };
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, $"Tab color {name}");
        button.Checked += (_, _) => { if (_color != color) Choose(color); };
        button.Click += (_, _) => Choose(color);
        Palette.Children.Add(button);
    }

    private void Choose(string color)
    {
        _color = color;
        foreach (var button in Palette.Children.OfType<ToggleButton>())
            button.IsChecked = Equals(button.Tag, color);
        Choice.Text = $"Color · {(color.Length == 0 ? "Default" : Options.ColorName)}";
    }

    private void NameChanged(object sender, TextChangedEventArgs args)
    {
        IsPrimaryButtonEnabled = TabOptions.ValidName(Alias.Text);
        Alias.Description = IsPrimaryButtonEnabled ? "Leave blank to use the folder name."
            : "Remove control characters from the tab name.";
    }

    private void ResetClicked(object sender, RoutedEventArgs args)
    {
        Alias.Text = "";
        LockFolder.IsChecked = false;
        Choose("");
    }
}
