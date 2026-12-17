using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

public sealed class ShortcutEditorRow : INotifyPropertyChanged
{
    private string _issueText = "";
    private bool _updatingShortcuts;

    public ShortcutEditorRow(KeyboardShortcut definition)
    {
        Definition = definition;
        Shortcuts.CollectionChanged += (_, _) =>
        {
            if (!_updatingShortcuts)
            {
                NotifyShortcutStateChanged();
            }
        };
        SetShortcuts(definition.DefaultShortcuts);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public KeyboardShortcut Definition { get; }
    public ObservableCollection<string> Shortcuts { get; } = [];
    public string Id => Definition.Id;
    public string Label => Definition.Label;
    public string Group => Definition.Group;
    public bool IsEditable => Definition.IsEditable;
    public string ShortcutText => KeyboardShortcutMap.FormatShortcuts(Shortcuts);
    public string DefaultText => KeyboardShortcutMap.FormatShortcuts(Definition.DefaultShortcuts);
    public bool IsModified => !KeyboardShortcutMap.ShortcutListsEqual(Shortcuts, Definition.DefaultShortcuts);

    public string IssueText
    {
        get => _issueText;
        set
        {
            if (string.Equals(_issueText, value, StringComparison.Ordinal))
            {
                return;
            }

            _issueText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IssueText)));
        }
    }

    public void SetShortcuts(IEnumerable<string>? shortcuts)
    {
        _updatingShortcuts = true;
        Shortcuts.Clear();
        var next = IsEditable
            ? KeyboardShortcutMap.NormalizeShortcutList(shortcuts)
            : (shortcuts ?? [])
                .Where(shortcut => !string.IsNullOrWhiteSpace(shortcut))
                .Select(shortcut => shortcut.Trim());
        foreach (var shortcut in next)
        {
            Shortcuts.Add(shortcut);
        }

        _updatingShortcuts = false;
        NotifyShortcutStateChanged();
    }

    private void NotifyShortcutStateChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShortcutText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsModified)));
    }
}

public sealed partial class SettingsWindow : Window
{
    private readonly string _initialCategory;
    private readonly UiActionRunner _uiActions;
    private readonly TaskCompletionSource<ContentDialogResult> _resultSource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<ShortcutEditorRow> _shortcutRows;
    private ContentDialogResult _result = ContentDialogResult.None;

    public SettingsWindow(string? initialCategory = null)
    {
        _uiActions = new((_, message) => ShowSettingsFileStatus(message));
        _initialCategory = NormalizeCategoryName(initialCategory);
        InitializeComponent();
        SecondaryWindowChrome.Apply(this, "Settings", 1120, 760);
        // The root's minimum in the markup: below it Save and Cancel are outside the window.
        SecondaryWindowChrome.ApplyMinimum(this, 920, 640);

        Closed += OnClosed;
        AppWindow.Closing += OnAppWindowClosing;
        SelectInitialCategory();
        UpdateDefaultIconSizeValueText(DefaultIconSize);
        _shortcutRows = KeyboardShortcutMap.Defaults
            .Select(definition => new ShortcutEditorRow(definition))
            .ToList();
        InitializeToolbarEditor();
        InitializeContextMenuEditor();
        RefreshShortcutList(selectFirst: true);
        RefreshShortcutValidation();
    }

    public Task<ContentDialogResult> ShowAsync()
    {
        // Closed while its settings were still loading (the user, or the app closing it): activating a closed
        // window throws, so it simply ends without a result.
        if (IsClosed)
        {
            return Task.FromResult(ContentDialogResult.None);
        }

        Activate();
        IsShown = true;
        _xamlRoot ??= Content?.XamlRoot;
        OwnerHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return _resultSource.Task;
    }

    private void SelectInitialCategory()
    {
        var selected = SettingsNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(item => string.Equals(CategoryName(item), _initialCategory, StringComparison.Ordinal))
            ?? SettingsNavigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault();
        SettingsNavigation.SelectedItem = selected;
        ShowCategory(CategoryName(selected));
    }

    private void OnCategorySelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_updatingPluginNavigation)
        {
            // The plugin items are being rebuilt; UpdatePluginNavigation restores the selection and the page.
            return;
        }

        ShowCategory(CategoryName(args.SelectedItemContainer as NavigationViewItem));
    }

    private static string CategoryName(NavigationViewItem? item)
    {
        return item?.Tag?.ToString()
            ?? item?.Content?.ToString()
            ?? "";
    }

    /// <summary>The top-level category of a navigation item: "Plugins" for a plugin's own item ("Plugins/&lt;id&gt;").</summary>
    private static string TopLevelCategory(string category) =>
        category.StartsWith(PluginSettingsPanelBuilder.PluginCategoryPrefix, StringComparison.Ordinal) ? "Plugins" : category;

    private static string NormalizeCategoryName(string? category)
    {
        var value = (category ?? "").Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Appearance";
        }

        return value;
    }

    private void ShowCategory(string category)
    {
        HideCategoryPanels();

        switch (category)
        {
            case "Appearance": AppearancePanel.Visibility = Visibility.Visible; break;
            case "Navigation": NavigationPanel.Visibility = Visibility.Visible; break;
            case "Behavior": BehaviorPanel.Visibility = Visibility.Visible; break;
            case "Transfers": TransfersPanel.Visibility = Visibility.Visible; break;
            case "Backup": BackupPanel.Visibility = Visibility.Visible; break;
            case "Diagnostics": DiagnosticsPanel.Visibility = Visibility.Visible; break;
            case "Storage & Cache":
                StoragePanel.Visibility = Visibility.Visible;
                _ = RefreshVideoThumbnailStatusAsync();
                break;
            case "Shortcuts": ShortcutsPanel.Visibility = Visibility.Visible; break;
            case "Toolbar": ToolbarPanel.Visibility = Visibility.Visible; break;
            case "Context menus": ContextMenusPanel.Visibility = Visibility.Visible; break;
            case "Tools": ToolsPanel.Visibility = Visibility.Visible; break;
            case "Plugins":
                PluginsPanel.Visibility = Visibility.Visible;
                ShowPluginPage(null);
                break;
            case "Updates": UpdatesPanel.Visibility = Visibility.Visible; break;
            case "About": AboutPanel.Visibility = Visibility.Visible; break;
            default:
                // A plugin's own item under Plugins: "Plugins/<plugin id>".
                if (category.StartsWith(PluginSettingsPanelBuilder.PluginCategoryPrefix, StringComparison.Ordinal))
                {
                    PluginsPanel.Visibility = Visibility.Visible;
                    ShowPluginPage(category[PluginSettingsPanelBuilder.PluginCategoryPrefix.Length..]);
                }

                break;
        }

        ResetPageButton.IsEnabled = PageHasDefaults(TopLevelCategory(category));
    }

    private FrameworkElement? _firstSearchMatch;

    private IEnumerable<(string Category, Panel Panel)> CategoryPanels()
    {
        yield return ("Appearance", AppearancePanel);
        yield return ("Navigation", NavigationPanel);
        yield return ("Behavior", BehaviorPanel);
        yield return ("Transfers", TransfersPanel);
        yield return ("Storage & Cache", StoragePanel);
        yield return ("Shortcuts", ShortcutsPanel);
        yield return ("Toolbar", ToolbarPanel);
        yield return ("Context menus", ContextMenusPanel);
        yield return ("Tools", ToolsPanel);
        yield return ("Plugins", PluginsPanel);
        yield return ("Backup", BackupPanel);
        yield return ("Diagnostics", DiagnosticsPanel);
        yield return ("Updates", UpdatesPanel);
        yield return ("About", AboutPanel);
    }

    /// <summary>
    /// Settings search indexes every labelled control in the category panels (headers, content,
    /// text and combo box choices). A match shows its category, selects it and brings the first
    /// matching control into view; Enter moves focus to it. Categories without a match hide.
    /// </summary>
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplySettingsSearch();

    /// <summary>Runs the current query again when it is not empty: a plugin settings page was inserted after it ran.</summary>
    private void RerunSettingsSearch()
    {
        if (SearchBox.Text.Trim().Length > 0)
        {
            ApplySettingsSearch();
        }
    }

    private void ApplySettingsSearch()
    {
        var query = SearchBox.Text.Trim();
        _firstSearchMatch = null;
        var navItems = SettingsNavigation.MenuItems.OfType<NavigationViewItem>().ToList();
        if (query.Length == 0)
        {
            foreach (var item in navItems)
            {
                item.Visibility = Visibility.Visible;
            }

            if (SettingsNavigation.SelectedItem is NavigationViewItem current)
            {
                ShowCategory(CategoryName(current));
            }
            else if (navItems.Count > 0)
            {
                // A query that matched nothing cleared the selection; clearing it must not
                // leave a blank page.
                SettingsNavigation.SelectedItem = navItems[0];
                ShowCategory(CategoryName(navItems[0]));
            }

            return;
        }

        var matches = new Dictionary<string, FrameworkElement?>(StringComparer.Ordinal);
        string? matchedPluginId = null;
        bool Matches(FrameworkElement element) => SearchText(element).Contains(query, StringComparison.OrdinalIgnoreCase);
        foreach (var (category, panel) in CategoryPanels())
        {
            FrameworkElement? hit;
            if (ReferenceEquals(panel, PluginsPanel))
            {
                // Every plugin's page is searched, shown or not; the hit says whose page to show.
                (hit, matchedPluginId) = FindPluginsSearchHit(Matches);
            }
            else
            {
                hit = SearchableElements(panel).FirstOrDefault(Matches);
            }

            if (hit is not null)
            {
                matches[category] = hit;
            }
        }

        foreach (var item in navItems)
        {
            var category = CategoryName(item);
            if (!matches.ContainsKey(category)
                && (item.Content?.ToString() ?? "").Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                matches[category] = null;
            }

            item.Visibility = matches.ContainsKey(category) ? Visibility.Visible : Visibility.Collapsed;
        }

        // A plugin's own item counts as its parent category, Plugins.
        var selectedTop = SettingsNavigation.SelectedItem is NavigationViewItem selected
            ? navItems.FirstOrDefault(item => string.Equals(CategoryName(item), TopLevelCategory(CategoryName(selected)), StringComparison.Ordinal))
            : null;
        var target = selectedTop is not null && matches.ContainsKey(CategoryName(selectedTop))
            ? selectedTop
            : navItems.FirstOrDefault(item => matches.ContainsKey(CategoryName(item)));
        if (target is null)
        {
            SettingsNavigation.SelectedItem = null;
            HideCategoryPanels();
            return;
        }

        var firstMatch = matches[CategoryName(target)];
        if (ReferenceEquals(target, PluginsNavItem) && matchedPluginId is not null && firstMatch is not null
            && PluginNavigationItem(matchedPluginId) is { } pluginItem)
        {
            // The match is on a plugin's page: show that page, not the overview.
            PluginsNavItem.IsExpanded = true;
            target = pluginItem;
        }

        if (!ReferenceEquals(SettingsNavigation.SelectedItem, target))
        {
            SettingsNavigation.SelectedItem = target;
        }

        ShowCategory(CategoryName(target));
        _firstSearchMatch = firstMatch;
        if (_firstSearchMatch is { } match)
        {
            // Wait for the newly shown panel to lay out before scrolling to the control.
            DispatcherQueue.TryEnqueue(() => match.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = true,
                VerticalAlignmentRatio = 0.15,
            }));
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _firstSearchMatch is null)
        {
            return;
        }

        var focusTarget = FocusableSearchTarget(_firstSearchMatch);
        if (focusTarget is not null && focusTarget.Focus(FocusState.Keyboard))
        {
            e.Handled = true;
        }
    }

    private static Control? FocusableSearchTarget(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Control { IsTabStop: true, IsEnabled: true } control)
            {
                return control;
            }

            if (current is Panel { Name: "SettingsContentGrid" })
            {
                break;
            }
        }

        return null;
    }

    private static IEnumerable<FrameworkElement> SearchableElements(DependencyObject root)
    {
        switch (root)
        {
            case ListViewBase:
                // Shortcut and toolbar lists are searched by their own boxes.
                yield break;
            case Panel panel:
                if (panel.Visibility == Visibility.Visible || panel.Parent is Grid { Name: "SettingsContentGrid" })
                {
                    foreach (var child in panel.Children)
                    {
                        foreach (var element in SearchableElements(child))
                        {
                            yield return element;
                        }
                    }
                }

                yield break;
            case Border { Child: { } borderChild }:
                foreach (var element in SearchableElements(borderChild))
                {
                    yield return element;
                }

                yield break;
            // A plugin's custom settings page sits in a ContentPresenter, and may be a UserControl.
            case ContentPresenter { Content: DependencyObject presented } presenter when presenter.Visibility == Visibility.Visible:
                foreach (var element in SearchableElements(presented))
                {
                    yield return element;
                }

                yield break;
            case UserControl { Content: { } userContent } userControl when userControl.Visibility == Visibility.Visible:
                foreach (var element in SearchableElements(userContent))
                {
                    yield return element;
                }

                yield break;
            case FrameworkElement element when element.Visibility == Visibility.Visible:
                yield return element;
                if (element is ContentControl { Content: DependencyObject content })
                {
                    foreach (var nested in SearchableElements(content))
                    {
                        yield return nested;
                    }
                }

                yield break;
        }
    }

    private static string SearchText(FrameworkElement element)
    {
        return element switch
        {
            ToggleSwitch toggle => toggle.Header?.ToString() ?? "",
            ComboBox combo => string.Join(
                "\n",
                new[] { combo.Header?.ToString() ?? "" }.Concat(
                    combo.Items.OfType<ComboBoxItem>().Select(item => item.Content?.ToString() ?? ""))),
            TextBox textBox => $"{textBox.Header}\n{textBox.PlaceholderText}",
            NumberBox numberBox => numberBox.Header?.ToString() ?? "",
            TextBlock textBlock => textBlock.Text ?? "",
            ContentControl { Content: string text } => text,
            _ => "",
        };
    }

    private void HideCategoryPanels()
    {
        AppearancePanel.Visibility = Visibility.Collapsed;
        NavigationPanel.Visibility = Visibility.Collapsed;
        BehaviorPanel.Visibility = Visibility.Collapsed;
        TransfersPanel.Visibility = Visibility.Collapsed;
        BackupPanel.Visibility = Visibility.Collapsed;
        DiagnosticsPanel.Visibility = Visibility.Collapsed;
        StoragePanel.Visibility = Visibility.Collapsed;
        ShortcutsPanel.Visibility = Visibility.Collapsed;
        ToolbarPanel.Visibility = Visibility.Collapsed;
        ContextMenusPanel.Visibility = Visibility.Collapsed;
        ToolsPanel.Visibility = Visibility.Collapsed;
        PluginsPanel.Visibility = Visibility.Collapsed;
        UpdatesPanel.Visibility = Visibility.Collapsed;
        AboutPanel.Visibility = Visibility.Collapsed;
    }

    private KeyboardShortcutAssignment[] _workflowKeys = [];

    internal void SetWorkflowKeys(KeyboardShortcutAssignment[] entries)
    {
        if (_workflowKeys.Length == 0 && entries.Length == 0) return;
        _workflowKeys = entries;
        _shortcutRows.RemoveAll(item => item.Id.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal));
        _shortcutRows.AddRange(entries.Select(entry => new ShortcutEditorRow(entry.Definition)));
        RefreshShortcutList(selectFirst: true);
        RefreshShortcutValidation();
    }

    private void OnShortcutSearchTextChanging(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        RefreshShortcutList(selectFirst: true);
    }

    private void OnShortcutSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateShortcutEditor(SelectedShortcutRow);
    }

    private void RefreshShortcutList(bool selectFirst = false)
    {
        if (_shortcutRows is null || ShortcutsList is null) return;
        var query = new ShortcutQuery(ShortcutSearchBox?.Text ?? "");
        var selectedId = SelectedShortcutRow?.Id;
        var visibleRows = _shortcutRows
            .Where(row => query.Matches(row.Definition, row.Shortcuts))
            .ToList();

        ShortcutsList.ItemsSource = visibleRows;
        var selected = visibleRows.FirstOrDefault(row => string.Equals(row.Id, selectedId, StringComparison.Ordinal))
            ?? (selectFirst ? visibleRows.FirstOrDefault() : null);
        ShortcutsList.SelectedItem = selected;
        if (selected is null)
        {
            UpdateShortcutEditor(null);
        }
    }

    private ShortcutEditorRow? SelectedShortcutRow => ShortcutsList.SelectedItem as ShortcutEditorRow;

    private void UpdateShortcutEditor(ShortcutEditorRow? row)
    {
        SelectedShortcutTitle.Text = row?.Label ?? "Select a command";
        SelectedShortcutDefaultText.Text = row is null
            ? ""
            : row.IsEditable
                ? $"Default: {row.DefaultText}"
                : $"Default: {row.DefaultText} (fixed)";
        SelectedShortcutList.ItemsSource = row?.IsEditable == true ? row.Shortcuts : null;
        ShortcutIssueText.Text = row?.IssueText ?? "";
        var canEdit = row?.IsEditable == true;
        ShortcutRecorderBox.IsEnabled = canEdit;
        ShortcutAddButton.IsEnabled = canEdit;
        ShortcutResetButton.IsEnabled = canEdit;
        ShortcutClearButton.IsEnabled = canEdit;
        if (!canEdit)
        {
            ShortcutRecorderBox.Text = "";
            ShortcutRecorderStatusText.Text = row is null ? "" : row.Id.StartsWith(Workflow.CommandPrefix, StringComparison.Ordinal)
                ? "Change this shortcut in Custom commands and workflows." : "Fixed shortcut.";
        }
        else
        {
            ValidateShortcutRecorderText();
        }
    }

    private Dictionary<string, List<string>> CurrentShortcutOverrides()
    {
        var raw = _shortcutRows
            .Where(row => row.IsEditable)
            .ToDictionary(
                row => row.Id,
                row => row.Shortcuts.ToList(),
                StringComparer.Ordinal);
        return KeyboardShortcutMap.NormalizeOverrides(raw);
    }

    private void ApplyShortcutOverrides(IDictionary<string, List<string>>? overrides)
    {
        var effective = KeyboardShortcutMap.EffectiveShortcuts(
                overrides is null ? null : new Dictionary<string, List<string>>(overrides, StringComparer.Ordinal))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var row in _shortcutRows)
        {
            if (effective.TryGetValue(row.Id, out var assignment))
            {
                row.SetShortcuts(assignment.Shortcuts);
            }
        }

        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private void RefreshShortcutValidation()
    {
        var issues = KeyboardShortcutMap.ValidateAssignments(
            KeyboardShortcutMap.EffectiveShortcuts(CurrentShortcutOverrides()).Concat(_workflowKeys));
        var issueLookup = issues
            .GroupBy(issue => issue.CommandId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => string.Join(" ", group.Select(issue => issue.Message).Distinct(StringComparer.Ordinal).Take(2)),
                StringComparer.Ordinal);

        foreach (var row in _shortcutRows)
        {
            row.IssueText = issueLookup.TryGetValue(row.Id, out var issueText) ? issueText : "";
        }

        var errors = issues.Count(issue => issue.Severity == KeyboardShortcutIssueSeverity.Error);
        var warnings = issues.Count(issue => issue.Severity == KeyboardShortcutIssueSeverity.Warning);
        var modified = CurrentShortcutOverrides().Count;
        ShortcutSummaryText.Text = errors > 0 || warnings > 0
            ? $"{modified} modified, {errors} conflicts, {warnings} warnings"
            : $"{modified} modified";
        UpdateShortcutEditor(SelectedShortcutRow);
    }

    private void OnShortcutRecorderKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!TryFormatRecordedShortcut(e.Key, out var shortcut))
        {
            return;
        }

        ShortcutRecorderBox.Text = shortcut;
        ShortcutRecorderBox.SelectionStart = ShortcutRecorderBox.Text.Length;
        e.Handled = true;
        ValidateShortcutRecorderText();
    }

    private void OnShortcutRecorderTextChanging(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        ValidateShortcutRecorderText();
    }

    private void ValidateShortcutRecorderText()
    {
        if (ShortcutAddButton is null || ShortcutsList is null) return;
        ShortcutAddButton.Content = "Add";
        var row = SelectedShortcutRow;
        if (row?.IsEditable != true)
        {
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        var text = ShortcutRecorderBox.Text.Trim();
        if (text.Length == 0)
        {
            ShortcutRecorderStatusText.Text = "";
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        if (!KeyboardShortcutMap.TryParseShortcut(text, out var gesture, out var error) || gesture is null)
        {
            ShortcutRecorderStatusText.Text = error ?? "Shortcut is not valid.";
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        if (KeyboardShortcutMap.FixedBinding(gesture) is { } fixedOwner)
        {
            ShortcutRecorderStatusText.Text = $"Reserved for {fixedOwner.Label}.";
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        if (WorkflowOwner(gesture) is { } workflow)
        {
            ShortcutRecorderStatusText.Text = $"Assigned to {workflow.Label}. Change it in Custom commands and workflows.";
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        if (row.Shortcuts.Contains(gesture.DisplayText, StringComparer.Ordinal))
        {
            ShortcutRecorderStatusText.Text = "Already assigned here.";
            ShortcutAddButton.IsEnabled = false;
            return;
        }

        var owners = OtherShortcutOwners(row, gesture).Select(o => o.Label).ToArray();
        var message = owners.Length > 0 ? "Reassign removes this shortcut from " + string.Join(", ", owners) + "." : "";
        if (owners.Length > 0) ShortcutAddButton.Content = "Reassign";
        if (KeyboardShortcutMap.TryGetReservedWindowsWarning(gesture.DisplayText, out var warning))
            message = (message + " " + warning).Trim();
        ShortcutRecorderStatusText.Text = message;
        ShortcutAddButton.IsEnabled = true;
    }

    private KeyboardShortcutAssignment? WorkflowOwner(KeyboardShortcutGesture key) =>
        _workflowKeys.FirstOrDefault(item => item.Shortcuts.Any(other => KeyboardShortcutMap.Overlaps(key, other)));

    private IEnumerable<ShortcutEditorRow> OtherShortcutOwners(ShortcutEditorRow row, KeyboardShortcutGesture gesture) =>
        _shortcutRows.Where(other => other != row && other.IsEditable &&
            other.Shortcuts.Any(key => KeyboardShortcutMap.Overlaps(gesture, key)));

    private void OnAddShortcutClicked(object sender, RoutedEventArgs e)
    {
        var row = SelectedShortcutRow;
        if (row?.IsEditable != true)
        {
            return;
        }

        if (!KeyboardShortcutMap.TryParseShortcut(ShortcutRecorderBox.Text, out var gesture, out var error)
            || gesture is null)
        {
            ShortcutRecorderStatusText.Text = error ?? "Shortcut is not valid.";
            return;
        }

        if (KeyboardShortcutMap.FixedBinding(gesture) != null || WorkflowOwner(gesture) != null) return;
        var owners = OtherShortcutOwners(row, gesture).ToArray();
        if (owners.Length > 0 && (string?)ShortcutAddButton.Content != "Reassign")
        {
            ValidateShortcutRecorderText();
            return;
        }
        foreach (var owner in owners)
            foreach (var key in owner.Shortcuts.Where(key => KeyboardShortcutMap.Overlaps(gesture, key)).ToArray())
                owner.Shortcuts.Remove(key);
        if (!row.Shortcuts.Contains(gesture.DisplayText, StringComparer.Ordinal))
            row.Shortcuts.Add(gesture.DisplayText);

        ShortcutRecorderBox.Text = "";
        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private void OnRemoveShortcutClicked(object sender, RoutedEventArgs e)
    {
        var row = SelectedShortcutRow;
        if (row?.IsEditable != true || sender is not Button { Tag: string shortcut })
        {
            return;
        }

        row.Shortcuts.Remove(shortcut);
        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private void OnResetShortcutClicked(object sender, RoutedEventArgs e)
    {
        var row = SelectedShortcutRow;
        if (row?.IsEditable != true)
        {
            return;
        }

        row.SetShortcuts(row.Definition.DefaultShortcuts);
        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private void OnClearShortcutClicked(object sender, RoutedEventArgs e)
    {
        var row = SelectedShortcutRow;
        if (row?.IsEditable != true)
        {
            return;
        }

        row.SetShortcuts([]);
        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private void OnResetAllShortcutsClicked(object sender, RoutedEventArgs e)
    {
        foreach (var row in _shortcutRows.Where(row => row.IsEditable))
        {
            row.SetShortcuts(row.Definition.DefaultShortcuts);
        }

        RefreshShortcutList();
        RefreshShortcutValidation();
    }

    private async void OnImportShortcutsClicked(object sender, RoutedEventArgs e)
    {
        var button = sender as Control;
        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var properties = await file.GetBasicPropertiesAsync();
            if (properties.Size > (ulong)KeyboardShortcutExportDocument.MaxLength * 4)
                throw new System.IO.InvalidDataException("The shortcut file is too large.");
            var imported = KeyboardShortcutExportDocument.FromJson(await FileIO.ReadTextAsync(file));
            if (IsClosed) return;
            if (KeyboardShortcutMap.NewConflict(CurrentShortcutOverrides(), imported, _workflowKeys) is { } issue)
                throw new System.IO.InvalidDataException(issue.Message + " Your shortcuts are unchanged.");
            ApplyShortcutOverrides(imported);
            ShortcutSummaryText.Text = $"Loaded {file.Name} · {imported.Count} customized commands. Save to apply.";
        }
        catch (Exception exception)
        {
            ShortcutSummaryText.Text = exception.Message;
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private async void OnExportShortcutsClicked(object sender, RoutedEventArgs e)
    {
        var button = sender as Control;
        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "sumafile-shortcuts",
            };
            picker.FileTypeChoices.Add("JSON", [".json"]);
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await FileIO.WriteTextAsync(file, KeyboardShortcutExportDocument.ToJson(CurrentShortcutOverrides()));
            ShortcutSummaryText.Text = $"Exported {file.Name}";
        }
        catch (Exception exception)
        {
            ShortcutSummaryText.Text = exception.Message;
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private static bool TryFormatRecordedShortcut(VirtualKey key, out string shortcut)
    {
        shortcut = "";
        if (IsModifierKey(key))
        {
            return false;
        }

        var keyText = KeyText(key);
        if (string.IsNullOrWhiteSpace(keyText))
        {
            return false;
        }

        var parts = new List<string>();
        if (IsKeyDown(VirtualKey.Control))
        {
            parts.Add("Ctrl");
        }

        if (IsKeyDown(VirtualKey.Menu))
        {
            parts.Add("Alt");
        }

        if (IsKeyDown(VirtualKey.Shift))
        {
            parts.Add("Shift");
        }

        if (IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows))
        {
            parts.Add("Win");
        }

        parts.Add(keyText);
        shortcut = string.Join("+", parts);
        return KeyboardShortcutMap.TryParseShortcut(shortcut, out var gesture, out _)
            && gesture is not null
            && (shortcut = gesture.DisplayText).Length > 0;
    }

    private static bool IsKeyDown(VirtualKey key)
    {
        return (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private static bool IsModifierKey(VirtualKey key)
    {
        return key == VirtualKey.Control
            || key == VirtualKey.Menu
            || key == VirtualKey.Shift
            || key == VirtualKey.LeftWindows
            || key == VirtualKey.RightWindows;
    }

    private static string KeyText(VirtualKey key)
    {
        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
        {
            return ((int)key - (int)VirtualKey.Number0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (key is >= VirtualKey.A and <= VirtualKey.Z)
        {
            return key.ToString();
        }

        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9)
        {
            return ((int)key - (int)VirtualKey.NumberPad0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Punctuation and PrintScreen are named as the shared table names them, so the shortcut
        // written here is registered on the key that was pressed.
        if (KeyboardShortcutMap.KeyNameForVirtualKeyCode((int)key) is { } named)
        {
            return named;
        }

        return key switch
        {
            VirtualKey.Escape => "Escape",
            VirtualKey.Enter => "Enter",
            VirtualKey.Space => "Space",
            VirtualKey.PageUp => "PageUp",
            VirtualKey.PageDown => "PageDown",
            VirtualKey.Left => "Left",
            VirtualKey.Right => "Right",
            VirtualKey.Up => "Up",
            VirtualKey.Down => "Down",
            _ => key.ToString(),
        };
    }

    private async void OnClearRecentHistoryClicked(object sender, RoutedEventArgs e)
    {
        if (ClearRecentHistoryAction is null)
        {
            return;
        }

        ClearRecentHistoryButton.IsEnabled = false;
        RecentHistoryStatusText.Visibility = Visibility.Collapsed;
        try
        {
            await ClearRecentHistoryAction().ConfigureAwait(true);
            RecentHistoryStatusText.Text = "Recent history cleared.";
            RecentHistoryStatusText.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            RecentHistoryStatusText.Text = "Clear recent history cancelled.";
            RecentHistoryStatusText.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            RecentHistoryStatusText.Text = exception.Message;
            RecentHistoryStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            ClearRecentHistoryButton.IsEnabled = true;
        }
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (_transferForm?.Validate(() =>
        {
            SearchBox.Text = "";
            SelectPage("Transfers");
        }) == false) return;

        var baseline = _loadedSettingsJson is null ? null :
            System.Text.Json.JsonSerializer.Deserialize<UiSettings>(_loadedSettingsJson)?.ShortcutOverrides;
        if (KeyboardShortcutMap.NewConflict(baseline, CurrentShortcutOverrides(), _workflowKeys) is { } issue)
        {
            SearchBox.Text = "";
            SelectPage("Shortcuts");
            ShortcutSearchBox.Text = "";
            var row = _shortcutRows.First(item => item.Id == issue.CommandId);
            ShortcutsList.SelectedItem = row;
            ShortcutsList.ScrollIntoView(row);
            ShortcutsList.Focus(FocusState.Programmatic);
            ShortcutIssueText.Text = "Resolve before saving. " + row.IssueText;
            return;
        }
        CloseWithResult(ContentDialogResult.Primary);
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        CloseWithResult(ContentDialogResult.None);
    }

    private void CloseWithResult(ContentDialogResult result)
    {
        _result = result;
        Close();
    }

    public bool IsClosed { get; private set; }

    /// <summary>
    /// True once <see cref="ShowAsync"/> has activated the window: its settings are loaded by then. A window can be
    /// created, and its content loaded, while its settings are still loading.
    /// </summary>
    internal bool IsShown { get; private set; }

    private bool _discardConfirmed;

    // True while "Discard changes?" is open: a second close (X twice, Alt+F4) does not queue a second one behind
    // DialogHost's gate for a window the first one may then close.
    private bool _askingToDiscard;

    private XamlRoot? _xamlRoot;

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_result == ContentDialogResult.Primary || _discardConfirmed || !HasUnsavedChanges)
        {
            return;
        }

        args.Cancel = true;
        if (_askingToDiscard)
        {
            return;
        }

        _askingToDiscard = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "Discard changes?",
                Content = "You have unsaved settings changes.",
                PrimaryButtonText = "Discard",
                CloseButtonText = "Keep editing",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot,
            };
            if (await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary)
            {
                _discardConfirmed = true;
                Close();
            }
        }
        catch (Exception)
        {
            // The window went meanwhile: there is nothing left to ask about, and an async void handler that throws
            // would end the app.
        }
        finally
        {
            _askingToDiscard = false;
        }
    }

    private void OnRestoreDefaultsClicked(object sender, RoutedEventArgs e)
    {
        ApplySettingsSnapshot(UiSettings.CreateDefault());
        // The pages that keep their settings elsewhere go back too; Save writes them as it does any change.
        if (_loadedTransferPolicy is not null)
        {
            ShowTransferForm(new TransferPolicy().Normalize());
            _transferFormWasReset = true;
        }

        SelectLogLevel(DiagnosticSettings.DefaultLogLevel);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        IsClosed = true;
        _uiActions.Close();
        // WinUI may never complete the ShowAsync of a dialog whose window closed, and the dialog would hold
        // DialogHost's app-wide gate: no dialog in the app would open again.
        DialogHost.HideDialogsOn(_xamlRoot ?? Content?.XamlRoot);
        DetachPlugins();
        _pluginsCts.Cancel();
        _resultSource.TrySetResult(_result);
    }
}
