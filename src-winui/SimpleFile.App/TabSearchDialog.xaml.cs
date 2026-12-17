using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed class OpenTabRow
{
    internal OpenTabRow(TabChoice tab) => Tab = tab;
    internal TabChoice Tab { get; }
    public string Caption => Tab.Caption;
    public string Path => Tab.Path;
    public string Description => Tab.Description;
    public SolidColorBrush Swatch => LabelItem.ColorBrush(Tab.Color);
    public string Accessible => $"{Caption} · {Description} · {Path}";
}

public sealed partial class TabSearchDialog : ContentDialog
{
    private readonly TabChoice[] _tabs;
    internal TabChoice? Chosen { get; private set; }

    internal TabSearchDialog(XamlRoot root, TabChoice[] tabs)
    {
        _tabs = tabs;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 340, 590);
        Body.Height = Math.Clamp(96 + 50 * tabs.Length, 204, Math.Max(204, Math.Min(520, root.Size.Height - 210)));
        Resources["ContentDialogMaxWidth"] = Body.Width + 64;
        Filter();
        PrimaryButtonClick += (_, _) => Chosen = (Matches.SelectedItem as OpenTabRow)?.Tab;
        Opened += (_, _) => Query.Focus(FocusState.Programmatic);
    }

    private void Filter()
    {
        var rows = TabChoice.Filter(_tabs, Query.Text).Select(tab => new OpenTabRow(tab)).ToArray();
        Matches.ItemsSource = rows;
        IsPrimaryButtonEnabled = rows.Length != 0;
        if (rows.Length > 0)
        {
            Matches.SelectedIndex = Math.Max(0, Array.FindIndex(rows, item => !item.Tab.Current));
            Matches.ScrollIntoView(Matches.SelectedItem);
        }
        Summary.Text = rows.Length == 0 ? "No matching tabs. Try part of the folder name."
            : $"{rows.Length:N0} of {_tabs.Length:N0} open   ·   ↑ ↓ to select   ·   Enter to switch";
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    private void NavigateResults(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Up or VirtualKey.Down) || Matches.Items.Count == 0) return;
        args.Handled = true;
        var delta = args.Key == VirtualKey.Up ? -1 : 1;
        Matches.SelectedIndex = (Matches.SelectedIndex + delta + Matches.Items.Count) % Matches.Items.Count;
        Matches.ScrollIntoView(Matches.SelectedItem);
    }

    private void Choose(object sender, ItemClickEventArgs args)
    {
        Chosen = ((OpenTabRow)args.ClickedItem).Tab;
        Hide();
    }
}
