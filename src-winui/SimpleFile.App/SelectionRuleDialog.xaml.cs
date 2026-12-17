using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class SelectionRuleDialog : ContentDialog
{
    private readonly SelectionSource _source;
    private readonly IndexRanges _before;
    private readonly (string Name, SelectionRule Rule)[] _examples;
    private readonly Func<SelectionPreview, CancellationToken, Task> _apply;
    private SelectionPreview? _preview;
    private CancellationTokenSource? _running;
    private bool _initialized;
    private bool _closed;

    internal SelectionRuleDialog(XamlRoot root, SelectionSource source, IndexRanges before, DisplayRules rules, bool search,
        Func<SelectionPreview, CancellationToken, Task> apply, bool invert,
        SelectionPresets library, SelectionPreset[]? presets, SelectionPreset? requested)
    {
        _library = library;
        _source = source;
        _before = before;
        _apply = apply;
        _examples = [.. SelectionRule.Examples, .. rules.Rules.Where(r => r.Effect != DisplayEffect.Column)
            .Select(r => ("Highlight · " + r.Name, new SelectionRule("*", When: r.Formula)))];
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 138, 350, 665);
        Body.Height = Math.Clamp(root.Size.Height - 225, 255, 551);
        ScopeText.Text = $"{source.Count:N0} {(search ? "search results" : "items in this view")}  ·  {before.Count:N0} selected";
        Guide.Text = "Separate patterns with a semicolon. Use * for any text and ? for one character. " +
            "Conditions can use name, size, folder, path, age, modified, isFolder, rating, labels, note and index (starting at 1)." +
            (search ? " Link, creation date and hidden flags are unavailable in search results." : "");
        Mode.ItemsSource = new[] { "Replace selection", "Add matches", "Remove matches", "Keep matches", "Toggle matches" };
        Mode.SelectedIndex = 0;
        _initialized = true;
        ShowLibrary(presets ?? [], requested);
        Edited();
        _libraryAvailable = presets != null;
        if (!_libraryAvailable)
        {
            RuleLibrary.IsEnabled = false;
            RuleLibrary.Header = "Saved rules could not be loaded";
        }
        if (invert)
            Templates.SelectedIndex = _presets.Length + Array.FindIndex(_examples, item => item.Rule.Mode == SelectionModeKind.Toggle);
        if (invert || requested != null) Opened += async (_, _) => await WorkAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _running?.Cancel();
        };
    }

    private readonly bool _libraryAvailable;

    private void SetEditing(bool enabled)
    {
        IncludeMask.IsEnabled = ExcludeMask.IsEnabled = Condition.IsEnabled = Templates.IsEnabled = Mode.IsEnabled = enabled;
        RuleLibrary.IsEnabled = _libraryAvailable && enabled;
        IsPrimaryButtonEnabled = enabled;
    }

    private void OnExample(object sender, SelectionChangedEventArgs args)
    {
        if (!_initialized || _refreshing || Templates.SelectedIndex < 0) return;
        var preset = SelectedPreset;
        var rule = preset?.Rule ?? _examples[Templates.SelectedIndex - _presets.Length].Rule;
        PresetName.Text = preset?.Name ?? "";
        IncludeMask.Text = rule.Include;
        ExcludeMask.Text = rule.Exclude;
        Condition.Text = rule.When;
        Mode.SelectedIndex = (int)rule.Mode;
        Edited();
    }

    private void OnEdit(TextBox sender, TextBoxTextChangingEventArgs args) => Edited();
    private void OnMode(object sender, SelectionChangedEventArgs args) => Edited();

    private void Edited()
    {
        if (!_initialized) return;
        CancelConfirmation();
        _preview = null;
        PrimaryButtonText = "Preview";
        PreviewBox.Visibility = Visibility.Collapsed;
        Status.Text = "Preview uses this view’s sort order, filters and hidden-file settings.";
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await WorkAsync();
    }

    private async Task WorkAsync()
    {
        if (_running != null || _closed) return;
        CancelConfirmation();
        using var work = _running = new CancellationTokenSource();
        try
        {
            SetEditing(false);
            Bar.Visibility = Visibility.Visible;
            if (_preview is { } approved)
            {
                Bar.IsIndeterminate = true;
                Status.Text = $"Checking {approved.Paths.Length:N0} selected items…";
                await _apply(approved, work.Token);
                if (!_closed) Hide();
                return;
            }
            var rule = CurrentRule();
            Bar.Maximum = Math.Max(1, _source.Count);
            Bar.Value = 0;
            Status.Text = "Checking files…";
            var progress = new Progress<int>(done =>
            {
                if (!_closed && _running == work) Bar.Value = done;
            });
            var preview = await _source.PreviewAsync(rule, _before, progress, work.Token);
            if (_closed) return;
            _preview = preview;
            var shown = preview.Sample.Count;
            Summary.Text = $"{preview.Paths.Length:N0} to select  ·  {preview.Folders:N0} folders  ·  {preview.FileBytes:N0} bytes in files";
            Names.Text = string.Join(Environment.NewLine, preview.Sample);
            Names.Visibility = shown == 0 ? Visibility.Collapsed : Visibility.Visible;
            PreviewBox.Visibility = Visibility.Visible;
            PrimaryButtonText = preview.Paths.Length == 0 ? "Clear selection" : $"Select {preview.Paths.Length:N0}";
            Status.Text = $"{preview.Matches:N0} of {preview.Examined:N0} match." +
                (shown < preview.Paths.Length ? $" Showing the first {shown:N0} names." : "") +
                (preview.Unavailable > 0 ? $" No match for {preview.Unavailable:N0} that could not be evaluated." : "");
            PreviewBox.StartBringIntoView();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closed)
            {
                Edited();
                Status.Text = error.Message;
            }
        }
        finally
        {
            _running = null;
            if (!_closed)
            {
                SetEditing(true);
                Bar.IsIndeterminate = false;
                Bar.Visibility = Visibility.Collapsed;
            }
        }
    }
}
