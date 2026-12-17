using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class SelectionRuleDialog
{
    private readonly SelectionPresets _library;
    private SelectionPreset[] _presets = [];
    private bool _refreshing;
    private SelectionPreset? _confirmOriginal;
    private SelectionPreset? _confirmUpdate;
    internal Action<SelectionPreset[]>? PresetsChanged { get; set; }

    private SelectionPreset? SelectedPreset => Templates.SelectedIndex >= 0 && Templates.SelectedIndex < _presets.Length
        ? _presets[Templates.SelectedIndex] : null;
    private SelectionRule CurrentRule() => new(IncludeMask.Text, ExcludeMask.Text, Condition.Text, (SelectionModeKind)Mode.SelectedIndex);

    private void ShowLibrary(SelectionPreset[] items, SelectionPreset? selected)
    {
        _refreshing = true;
        _presets = items;
        Templates.ItemsSource = items.Select(item => "Saved · " + item.Name)
            .Concat(_examples.Select(example => example.Name)).ToArray();
        Templates.SelectedIndex = -1;
        _refreshing = false;
        if (selected != null) Templates.SelectedIndex = Array.FindIndex(items, entry => entry.Id == selected.Id);
        else PresetName.Text = "";
        CancelConfirmation();
    }

    private void CancelConfirmation()
    {
        if (!_initialized || _refreshing) return;
        _confirmOriginal = _confirmUpdate = null;
        LibraryButtons.Visibility = Visibility.Visible;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        SaveNewRule.IsEnabled = !string.IsNullOrWhiteSpace(PresetName.Text);
        DeleteRule.IsEnabled = SelectedPreset != null;
        UpdateRule.IsEnabled = SelectedPreset != null && SaveNewRule.IsEnabled;
    }

    private void OnPresetNameChanging(TextBox sender, TextBoxTextChangingEventArgs args) => CancelConfirmation();
    private void OnCancelRule(object sender, RoutedEventArgs args) => CancelConfirmation();
    private void OnUpdateRule(object sender, RoutedEventArgs args) => ConfirmChange(delete: false);
    private void OnDeleteRule(object sender, RoutedEventArgs args) => ConfirmChange(delete: true);

    private void ConfirmChange(bool delete)
    {
        if (SelectedPreset is not { } preset || _running != null) return;
        _confirmOriginal = preset;
        _confirmUpdate = delete ? null : preset with { Name = PresetName.Text.Trim(), Rule = CurrentRule() };
        Question.Text = delete ? $"Delete the saved rule “{preset.Name}”? This leaves the files unchanged."
            : $"Replace “{preset.Name}” with the current criteria under “{_confirmUpdate!.Name}”?";
        ConfirmRule.Content = delete ? "Delete rule" : "Update rule";
        LibraryButtons.Visibility = Visibility.Collapsed;
        ConfirmPanel.Visibility = Visibility.Visible;
        ConfirmPanel.StartBringIntoView();
    }

    private async void OnSaveNewRule(object sender, RoutedEventArgs args) =>
        await SaveChangeAsync(null, new SelectionPreset(Guid.NewGuid(), PresetName.Text.Trim(), CurrentRule()));

    private async void OnConfirmRule(object sender, RoutedEventArgs args)
    {
        if (_confirmOriginal != null) await SaveChangeAsync(_confirmOriginal, _confirmUpdate);
    }

    private async Task SaveChangeAsync(SelectionPreset? original, SelectionPreset? updated)
    {
        if (_running != null || _closed) return;
        using var work = _running = new CancellationTokenSource();
        SetEditing(false);
        try
        {
            var saved = updated == null ? await _library.DeleteAsync(original!, work.Token)
                : await _library.SaveAsync(original, updated, work.Token);
            PresetsChanged?.Invoke(saved);
            if (_closed) return;
            ShowLibrary(saved, updated);
            Status.Text = updated == null ? $"Deleted “{original!.Name}”. The criteria are still in the editor."
                : $"Saved “{updated.Name}”. Use the command palette to preview it in another folder.";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closed) Status.Text = error.Message;
        }
        finally
        {
            _running = null;
            if (!_closed)
            {
                SetEditing(true);
                CancelConfirmation();
            }
        }
    }
}
