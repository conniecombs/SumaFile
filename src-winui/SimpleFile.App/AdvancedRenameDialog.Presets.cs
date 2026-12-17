using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class AdvancedRenameDialog
{
    private readonly ISettingsBackend? _settings;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _settingPreset;
    private bool _editingPreset;
    private string? _activePlan;
    private IReadOnlyList<AdvancedRenamePreviewRow> _shown = [];
    private int _page;
    private CancellationTokenSource? _filterCts;
    private static string PlanKey(AdvancedRenamePlan plan) => System.Text.Json.JsonSerializer.Serialize(plan);

    private async void LoadPresets()
    {
        Presets.ItemsSource = RenamePreset.Examples;
        if (_settings is null) return;
        try
        {
            await RefreshPresetsAsync(null);
            if (_loaded) SavePreset.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_loaded) SummaryText.Text = $"Could not read presets. {error.Message}"; }
    }

    private async Task RefreshPresetsAsync(Guid? selected)
    {
        if (_settings is null) return;
        var user = await RenamePreset.LoadAsync(_settings, _windowCts.Token);
        if (!_loaded) return;
        _settingPreset = true;
        try
        {
            var current = Presets.SelectedItem as RenamePreset;
            var presets = RenamePreset.Examples.Concat(user).ToArray();
            Presets.ItemsSource = presets;
            Presets.SelectedItem = selected.HasValue
                ? user.FirstOrDefault(item => item.Id == selected)
                : presets.FirstOrDefault(item => item.Name == current?.Name);
            DeletePreset.IsEnabled = Presets.SelectedItem is RenamePreset { BuiltIn: false };
        }
        finally { _settingPreset = false; }
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _settingPreset || Presets.SelectedItem is not RenamePreset preset) return;
        _loaded = false;
        try
        {
            ApplyPreset(preset.Plan);
            DeletePreset.IsEnabled = !preset.BuiltIn && _settings is not null;
            ReviewFilter.SelectedIndex = 0;
            SearchNames.Text = "";
            OptionsScroll.ChangeView(null, 0, null, true);
        }
        finally { _loaded = true; }
        UpdateSectionVisibility();
        QueuePreviewRefresh();
    }

    private async void OnSavePreset(object sender, RoutedEventArgs e)
    {
        if (_settings is null || _editingPreset) return;
        var current = Presets.SelectedItem as RenamePreset;
        var name = new TextBox { Header = "Preset name", MaxLength = 80, Width = 310, Text = current is { BuiltIn: false } ? current.Name : "" };
        var update = new CheckBox { Content = "Update this saved preset", IsChecked = current is { BuiltIn: false },
            Visibility = current is { BuiltIn: false } ? Visibility.Visible : Visibility.Collapsed };
        var prompt = new ContentDialog
        {
            Title = "Save rename preset", XamlRoot = DialogRoot.XamlRoot, PrimaryButtonText = "Save", CloseButtonText = "Cancel",
            Content = new StackPanel { Spacing = 8, Children = { name, update,
                new TextBlock { Text = "Saves the rules without filenames or selection.", TextWrapping = TextWrapping.Wrap } } },
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text)
        };
        name.TextChanged += (_, _) => prompt.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        _editingPreset = true;
        try
        {
            if (await DialogHost.ShowAsync(prompt) != ContentDialogResult.Primary || !_loaded) return;
            var id = current is { BuiltIn: false } && update.IsChecked == true ? current.Id : Guid.NewGuid();
            var preset = new RenamePreset(id, name.Text, ReadPlan());
            await RenamePreset.SaveAsync(_settings, preset, token: _windowCts.Token);
            await RefreshPresetsAsync(id);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_loaded) SummaryText.Text = $"Could not save preset. {error.Message}"; }
        finally { _editingPreset = false; }
    }

    private async void OnDeletePreset(object sender, RoutedEventArgs e)
    {
        if (_editingPreset || _settings is null || Presets.SelectedItem is not RenamePreset { BuiltIn: false } preset) return;
        var dialog = new ContentDialog
        {
            Title = "Delete rename preset?", Content = $"Remove “{preset.Name}” from saved presets? The current preview will stay open.",
            XamlRoot = DialogRoot.XamlRoot, PrimaryButtonText = "Delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        _editingPreset = true;
        try
        {
            if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || !_loaded) return;
            await RenamePreset.SaveAsync(_settings, preset, true, _windowCts.Token);
            await RefreshPresetsAsync(null);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_loaded) SummaryText.Text = $"Could not delete preset. {error.Message}"; }
        finally { _editingPreset = false; }
    }

    private void OnPreviewRefresh(object sender, RoutedEventArgs e) => QueuePreviewRefresh();
    private void OnSearchPreview(object sender, TextChangedEventArgs e) => RefreshRows(true);
    private void OnFilterPreview(object sender, SelectionChangedEventArgs e) => RefreshRows();
    private void OnPrevious(object sender, RoutedEventArgs e) => ShowPage(_page - 1);
    private void OnNext(object sender, RoutedEventArgs e) => ShowPage(_page + 1);

    private async void RefreshRows(bool debounce = false)
    {
        if (!_loaded) return;
        _filterCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _filterCts = cts;
        try
        {
            if (debounce) await Task.Delay(100, cts.Token);
            var query = SearchNames.Text.Trim();
            var filter = ReviewFilter.SelectedIndex;
            var rows = AllRows;
            _shown = await FilterRowsAsync(rows, query, filter, cts.Token);
            if (!cts.IsCancellationRequested) ShowPage(0);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_loaded) PreviewCountText.Text = error.Message; }
        finally { if (ReferenceEquals(cts, _filterCts)) _filterCts = null; }
    }

    private static async Task<IReadOnlyList<AdvancedRenamePreviewRow>> FilterRowsAsync(
        IReadOnlyList<AdvancedRenamePreviewRow> rows, string query, int mode, CancellationToken token)
    {
        if (query.Length == 0 && mode == 0) return rows;
        var filtered = await Task.Run(() => rows.Where(row =>
        {
            token.ThrowIfCancellationRequested();
            bool include = mode switch
            {
                1 => row.Changed && row.Error is null,
                2 => row.Error is not null,
                3 => !row.Changed && row.Error is null,
                _ => true
            };
            return include && (query.Length == 0 || row.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.NewName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }).ToArray(), token);
        token.ThrowIfCancellationRequested();
        return filtered;
    }

    private void ShowPage(int index)
    {
        const int size = AdvancedRename.DefaultPreviewLimit;
        _page = Math.Clamp(index, 0, Math.Max(0, (_shown.Count - 1) / size));
        var start = _page * size;
        var page = _shown.Skip(start).Take(size).Select(row => new AdvancedRenamePreviewRowViewModel(row)).ToArray();
        PreviewList.ItemsSource = page;
        if (page.Length != 0) PreviewList.ScrollIntoView(page[0]);
        Pager.Visibility = VisibleWhen(_shown.Count > size);
        PreviousPage.IsEnabled = _page > 0;
        NextPage.IsEnabled = start + size < _shown.Count;
        PreviewCountText.Text = _shown.Count == 0 ? "No matching rows" :
            _shown.Count > size ? $"{start + 1:N0}–{start + page.Length:N0} of {_shown.Count:N0}" :
            $"{_shown.Count:N0} of {AllRows.Count:N0} shown";
    }

    private async void OnExportPreview(object sender, RoutedEventArgs e)
    {
        if (AllRows.Count == 0 || _activePlan is null) return;
        var rows = AllRows;
        ExportPreview.IsEnabled = false;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is not { } folder || !_loaded) return;
            var path = await RenamePreviewReport.WriteAsync(folder.Path, rows, _windowCts.Token);
            if (_loaded) SummaryText.Text = $"Saved {rows.Count:N0} preview rows to {path}";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_loaded) SummaryText.Text = $"Could not export. {error.Message}"; }
        finally { if (_loaded) ExportPreview.IsEnabled = _activePlan is not null && AllRows.Count > 0; }
    }

    private void ApplyPreset(AdvancedRenamePlan plan)
    {
        AddEnabledCheck.IsChecked = plan.AddEnabled;
        AddIndexBox.Value = plan.AddIndex;
        SelectCombo(AddPositionCombo, plan.AddPosition);
        AddStringBox.Text = plan.AddString;
        SelectCombo(ApplyPartCombo, plan.ApplyPart);
        CapitalizeEnabledCheck.IsChecked = plan.CapitalizeEnabled;
        SelectCombo(CapitalizeModeCombo, plan.CapitalizeMode);
        ExtensionCustomBox.Text = plan.ExtensionCustom;
        ExtensionEnabledCheck.IsChecked = plan.ExtensionEnabled;
        SelectCombo(ExtensionModeCombo, plan.ExtensionMode);
        FilterCaseCheck.IsChecked = plan.FilterCase;
        FilterEnabledCheck.IsChecked = plan.FilterEnabled;
        FilterExtensionsBox.Text = plan.FilterExtensions;
        FilterInvertCheck.IsChecked = plan.FilterInvert;
        FilterRegexCheck.IsChecked = plan.FilterRegex;
        FilterTextBox.Text = plan.FilterText;
        NumberEnabledCheck.IsChecked = plan.NumberEnabled;
        NumberPadBox.Value = plan.NumberPad;
        SelectCombo(NumberPositionCombo, plan.NumberPosition);
        NumberSeparatorBox.Text = plan.NumberSeparator;
        NumberStartBox.Value = plan.NumberStart;
        NumberStepBox.Value = plan.NumberStep;
        RemoveCaseCheck.IsChecked = plan.RemoveCase;
        RemoveEnabledCheck.IsChecked = plan.RemoveEnabled;
        RemoveRegexCheck.IsChecked = plan.RemoveRegex;
        RemoveStringBox.Text = plan.RemoveString;
        ReplaceCaseCheck.IsChecked = plan.ReplaceCase;
        ReplaceEnabledCheck.IsChecked = plan.ReplaceEnabled;
        ReplaceFindBox.Text = plan.ReplaceFind;
        ReplaceRegexCheck.IsChecked = plan.ReplaceRegex;
        ReplaceWithBox.Text = plan.ReplaceWith;
        SanitizeEnabledCheck.IsChecked = plan.SanitizeEnabled;
        SanitizeReplacementBox.Text = plan.SanitizeReplacement;
        ScopeHiddenCheck.IsChecked = plan.ScopeHidden;
        SelectCombo(OrderCombo, plan.OrderBy);
        WhenBox.Text = plan.When;
        NumberConflictsCheck.IsChecked = plan.NumberConflicts;
        MatchesOnlyCheck.IsChecked = plan.NumberMatchesOnly;
        EachFolderCheck.IsChecked = plan.NumberPerFolder;
        ScopeRecursiveCheck.IsChecked = plan.ScopeRecursive;
        SeparatorCollapseCheck.IsChecked = plan.SeparatorCollapse;
        SeparatorEnabledCheck.IsChecked = plan.SeparatorEnabled;
        SelectCombo(SeparatorModeCombo, plan.SeparatorMode);
        TemplateEnabledCheck.IsChecked = plan.TemplateEnabled;
        TemplateKeepExtCheck.IsChecked = plan.TemplateKeepExt;
        TemplatePatternBox.Text = plan.TemplatePattern;
        TrimCollapseCheck.IsChecked = plan.TrimCollapse;
        TrimEnabledCheck.IsChecked = plan.TrimEnabled;
        SelectCombo(TrimModeCombo, plan.TrimMode);
    }
}
