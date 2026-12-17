using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.UI.Text;

namespace SimpleFile.App;

internal sealed record MetadataPreviewItem(MetadataChange Row)
{
    public string Path => Row.Source.Path;
    public string Label => System.IO.Path.GetFileName(Path) + (Row.Changes ? "" : "  ·  unchanged");
}

public sealed partial class MetadataDialog : ContentDialog
{
    private readonly MetadataSource[] _sources;
    private bool _ready;
    private CancellationTokenSource? _refresh;
    internal MetadataChange[] Plan { get; private set; } = [];

    internal MetadataDialog(XamlRoot root, MetadataSource[] sources)
    {
        _sources = sources;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 115, 358, 785);
        Body.MaxHeight = Math.Clamp(root.Size.Height - 220, 220, 630);
        Scope.Text = $"{sources.Length:N0} selected  ·  Local time  ·  Files inside selected folders are unchanged";
        CreatedMode.ItemsSource = new[] { "Leave unchanged", "Set a date", "Shift time", "Use current time", "Copy modified" };
        ModifiedMode.ItemsSource = new[] { "Leave unchanged", "Set a date", "Shift time", "Use current time", "Copy created" };
        foreach (var flag in new[] { ReadOnlyFlag, HiddenFlag, ArchiveFlag })
            flag.ItemsSource = new[] { "Leave unchanged", "Set", "Clear" };
        if (Body.Width < 695)
        {
            Preview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Preview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumnSpan(Items, 2);
            Items.Height = 115;
            Grid.SetRow(Detail, 1);
            Grid.SetColumn(Detail, 0);
            Grid.SetColumnSpan(Detail, 2);
        }
        Closed += (_, _) => { _ready = false; _refresh?.Cancel(); };
        ItemPath.SizeChanged += (_, _) => FitItemPath();
        ResetEditor();
    }

    private void ResetClick(object sender, RoutedEventArgs args) => ResetEditor();
    private void ResetEditor()
    {
        _ready = false;
        CreatedInput.Text = ModifiedInput.Text = "";
        ReadOnlyFlag.SelectedIndex = HiddenFlag.SelectedIndex = ArchiveFlag.SelectedIndex = 0;
        CreatedMode.SelectedIndex = ModifiedMode.SelectedIndex = 0;
        _ready = true;
        UpdatePreview();
    }

    private void Typing(TextBox sender, TextBoxTextChangingEventArgs args) => UpdatePreview();
    private void Choice(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready) return;
        if (ReferenceEquals(sender, CreatedMode)) CreatedInput.Text = "";
        if (ReferenceEquals(sender, ModifiedMode)) ModifiedInput.Text = "";
        UpdatePreview();
    }

    private static void Explain(DateAction action, TextBox input, TextBlock hint)
    {
        var typing = action is DateAction.Set or DateAction.Shift;
        input.Visibility = typing ? Visibility.Visible : Visibility.Collapsed;
        hint.Visibility = typing ? Visibility.Collapsed : Visibility.Visible;
        input.PlaceholderText = action == DateAction.Set ? "yyyy-MM-dd HH:mm:ss" : "+02:00 or -00:15:30";
        hint.Text = action switch
        {
            DateAction.Now => "Time captured for this preview",
            DateAction.Other => "Uses the original value on each item",
            _ => "Keep the existing date and time",
        };
    }

    private static bool? Flag(ComboBox flag) => flag.SelectedIndex switch { 1 => true, 2 => false, _ => null };

    private async void UpdatePreview()
    {
        if (!_ready) return;
        _refresh?.Cancel();
        using var update = new CancellationTokenSource();
        _refresh = update;
        var token = update.Token;
        IsPrimaryButtonEnabled = false;
        Plan = [];
        try
        {
            var created = (DateAction)CreatedMode.SelectedIndex;
            var modified = (DateAction)ModifiedMode.SelectedIndex;
            Explain(created, CreatedInput, CreatedHint);
            Explain(modified, ModifiedInput, ModifiedHint);
            Help.Text = created == DateAction.Shift || modified == DateAction.Shift
                ? "Use + or − to shift by elapsed hours and minutes. For one day and two hours, enter +1.02:00:00."
                : "Only the three attributes shown here can change. Select an item to review its original and proposed values.";
            var edit = new MetadataEdit(DateRule.Parse(created, CreatedInput.Text), DateRule.Parse(modified, ModifiedInput.Text),
                Flag(ReadOnlyFlag), Flag(HiddenFlag), Flag(ArchiveFlag));
            var now = DateTime.UtcNow;
            Summary.Text = "Preparing preview…";
            var rows = await Task.Run(() => _sources.Select(item =>
            {
                token.ThrowIfCancellationRequested();
                return new MetadataPreviewItem(item.Project(edit, now));
            }).ToArray(), token);
            if (token.IsCancellationRequested) return;
            var index = Items.SelectedIndex;
            Plan = rows.Select(row => row.Row).ToArray();
            Items.ItemsSource = rows;
            Items.SelectedIndex = index >= 0 ? index : Math.Max(0, Array.FindIndex(rows, item => item.Row.Changes));
            var count = Plan.Count(item => item.Changes);
            Summary.Text = count == 0 ? "No changes" : $"{count:N0} of {rows.Length:N0} will change  ·  Undo available";
            IsPrimaryButtonEnabled = count > 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            Items.ItemsSource = null;
            Detail.Visibility = Visibility.Collapsed;
            Summary.Text = error.Message;
        }
        finally { if (ReferenceEquals(_refresh, update)) _refresh = null; }
    }

    private void FitItemPath()
    {
        if (Items.SelectedItem is MetadataPreviewItem item)
            ItemPath.Text = PathCaptionView.Fit(item.Path, ItemPath.ActualWidth, ItemPath.FontSize);
    }

    private void Selection(object sender, SelectionChangedEventArgs args)
    {
        if (Items.SelectedItem is not MetadataPreviewItem item) return;
        Detail.Visibility = Visibility.Visible;
        FitItemPath();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ItemPath, item.Path);
        ToolTipService.SetToolTip(ItemPath, item.Path);
        var before = item.Row.Source.Before;
        var after = item.Row.After;
        Date(CurrentCreated, before.CreatedUtc);
        Date(CurrentModified, before.ModifiedUtc);
        CurrentFlags.Text = before.Attributes;
        Date(NextCreated, after.CreatedUtc);
        Date(NextModified, after.ModifiedUtc);
        NextFlags.Text = after.Attributes;
        NextCreated.FontWeight = Weight(before.CreatedUtc != after.CreatedUtc);
        NextModified.FontWeight = Weight(before.ModifiedUtc != after.ModifiedUtc);
        NextFlags.FontWeight = Weight(before.Flags != after.Flags);

        static FontWeight Weight(bool changed) => changed ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        static void Date(TextBlock label, DateTime utc)
        {
            label.Text = utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            ToolTipService.SetToolTip(label, utc.ToString("O"));
        }
    }
}
