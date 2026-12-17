using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record SettingsChangeRow(SettingsChange Change, bool Restoring = false)
{
    public string Key => Change.Key;
    public string Label => LabelFor(Key) + (Restoring ? Change.MatchesImport switch
    {
        false => " · Edited later",
        null => " · Check value",
        true => "",
    } : "");
    public static string LabelFor(string key) => key switch
    {
        Workflow.SettingKey => "Automation workflows",
        SyncPair.SettingKey => "Saved folder pairs",
        KeyboardShortcutMap.SettingsKey => "Keyboard shortcuts",
        "rename.presets.v1" => "Rename presets",
        "selection.presets.v1" => "Selection rules",
        FolderFilterPresets.SettingKey => "Folder filters",
        "commandSurface.layout" => "Toolbar and menus",
        "folder-view-settings" => "Saved folder views",
        "openWith.preferences.v1" => "Open with applications",
        "home.sections.v1" => "Home sections",
        "transfer.policy" => "Transfer defaults",
        "confirmDelete" => "Confirm before deleting",
        "showHidden" => "Show hidden files",
        "readOnlineOnlyFiles" => "Read online-only files",
        "defaultView" => "Default view",
        "defaultIconSize" => "Default icon size",
        "theme" => "Theme",
        "places.bookmarks" => "Bookmarks",
        _ => Friendly(key),
    };
    public string DetailsLabel => "Compare " + Label;
    public bool RequiresReview => Restoring && Change.MatchesImport != true
        || Key is Workflow.SettingKey or SyncPair.SettingKey or KeyboardShortcutMap.SettingsKey
        or "openWith.preferences.v1" or "transfer.policy" or "navigation.mouse"
        || (Key == "confirmDelete" && Change.After == "false")
        || (Key == "readOnlineOnlyFiles" && Change.After == "true");
    public string Difference => $"{Short(Change.Before)}   →   {Short(Change.After)}";

    private static string Friendly(string key)
    {
        var name = Regex.Replace(key.Replace(".", " · "), "(?<=[a-z])([A-Z])", " $1");
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    private string Short(string? value)
    {
        if (value is null) return "Default";
        if (value == "") return "Empty";
        if (value == "true") return "On";
        if (value == "false") return "Off";
        if (Key == "defaultView" && UiSettings.ViewOptions.FirstOrDefault(option => option.Id == value).Label is { } label)
            return label;
        if (value[0] is '[' or '{')
        {
            try
            {
                using var json = JsonDocument.Parse(value);
                var root = json.RootElement;
                var count = root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : root.EnumerateObject().Count();
                return count == 1 ? "1 entry" : $"{count} entries";
            }
            catch (JsonException) { }
        }
        return value.Length > 46 ? value[..45] + "…" : value;
    }

    public static string Format(string? value)
    {
        if (value is null) return "Default (no saved value)";
        if (value == "") return "Empty text";
        // Limit rendering work even on a deliberately large, deeply indented file.
        const int limit = 32_768;
        if (value.Length <= limit && value[0] is '[' or '{')
        {
            try
            {
                using var json = JsonDocument.Parse(value);
                value = JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (JsonException) { }
        }
        return value.Length <= limit ? value : value[..limit] + "\n… Preview shortened. Open the settings file to read the full value.";
    }
}

public sealed partial class SettingsImportDialog : ContentDialog
{
    private readonly SettingsChangeRow[] _rows;
    private Button? _returnFocus;
    internal string[] SelectedKeys => Changes.SelectedItems.Cast<SettingsChangeRow>().Select(item => item.Key).ToArray();

    internal SettingsImportDialog(XamlRoot root, string source, SettingsImportReview review)
    {
        _rows = Rows(review.Changes, restoring: false);
        Prepare(root);
        Source.Text = source;
        Summary.Text = $"{review.Unchanged} unchanged   ·   {review.Skipped.Count} invalid   ·   {review.Unknown} unknown";
        var notice = _rows.Any(item => item.RequiresReview)
            ? "Review the unchecked items before enabling them. They can change commands, file operations or how files open."
            : "Undo last import restores only the settings you choose here.";
        if (review.Skipped.Count > 0)
            notice += "\n" + string.Join(" ", review.Skipped.Select(s =>
                $"Skipped {SettingsChangeRow.LabelFor(s.Key)} because its value {s.Reason}."));
        Notice.Text = notice;
        Populate();
    }

    internal SettingsImportDialog(XamlRoot root, SettingsUndoReview review)
    {
        _rows = Rows(review.Changes, restoring: true);
        Prepare(root);
        Title = "Undo last import";
        PrimaryButtonText = "Restore selected";
        Source.Text = "Restore settings from before the import";
        var later = _rows.Count(item => item.Change.MatchesImport == false);
        var counts = new List<string> { _rows.Length == 1 ? "1 change available" : $"{_rows.Length} changes available" };
        if (review.Unchanged != 0) counts.Add($"{review.Unchanged} already restored");
        if (later != 0) counts.Add($"{later} edited later");
        Summary.Text = string.Join("   ·   ", counts);
        Notice.Text = "Check Details before replacing a later edit. Unchecked changes remain available here until the next import.";
        AfterLabel.Text = "Value before the import";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(After, AfterLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Changes, "Settings to restore");
        Populate();
    }

    private static SettingsChangeRow[] Rows(IReadOnlyList<SettingsChange> changes, bool restoring) =>
        changes.Select(item => new SettingsChangeRow(item, restoring)).OrderBy(row => row.Label,
            StringComparer.CurrentCultureIgnoreCase).ToArray();

    private void Prepare(XamlRoot root)
    {
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 128, 340, 760);
        SizeContent(showDetails: false);
    }

    private void SizeContent(bool showDetails)
    {
        var requested = showDetails ? 538 : Math.Clamp(178 + 65 * _rows.Length, 290, 538);
        Body.Height = Math.Clamp(XamlRoot.Size.Height - 220, 290, requested);
    }

    private void Populate()
    {
        Changes.ItemsSource = _rows;
        foreach (var row in _rows.Where(row => !row.RequiresReview)) Changes.SelectedItems.Add(row);
        RefreshCount();
    }

    private void RefreshCount()
    {
        var count = Changes.SelectedItems.Count;
        Count.Text = $"{count} of {_rows.Length} selected";
        IsPrimaryButtonEnabled = count > 0 && Details.Visibility == Visibility.Collapsed;
        ClearChoices.IsEnabled = count > 0;
        SelectAll.IsEnabled = count < _rows.Length;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshCount();
    private void CheckAll(object sender, RoutedEventArgs e) => Changes.SelectAll();
    private void UncheckAll(object sender, RoutedEventArgs e) => Changes.SelectedItems.Clear();

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SettingsChangeRow row } button) return;
        _returnFocus = button;
        DetailLabel.Text = row.Label;
        Before.Text = SettingsChangeRow.Format(row.Change.Before);
        After.Text = SettingsChangeRow.Format(row.Change.After);
        Actions.Visibility = ChoicePanel.Visibility = Footer.Visibility = Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
        SizeContent(showDetails: true);
        RefreshCount();
        Back.Focus(FocusState.Programmatic);
    }

    private void ReturnToList(object sender, RoutedEventArgs e)
    {
        Details.Visibility = Visibility.Collapsed;
        SizeContent(showDetails: false);
        Actions.Visibility = ChoicePanel.Visibility = Footer.Visibility = Visibility.Visible;
        RefreshCount();
        if (_returnFocus?.Focus(FocusState.Programmatic) != true) Changes.Focus(FocusState.Programmatic);
    }
}
