using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private async Task FindFilesAsync(SearchViewModel? refining = null)
    {
        if (_workspace is not { FileOps: { } service } workspace || _search is not { } search) return;
        var pane = refining?.Pane ?? workspace.ActivePane;
        var original = workspace.Pane(pane);
        var ticket = original.NavigationToken;
        var version = search.ViewVersion;
        var folder = refining?.Root ?? original.Path;
        if (!CanShowTree(folder))
        {
            SetStatusText("Choose a folder on a drive or share to find files.");
            return;
        }
        var criteria = refining is null ? new FindCriteria { Hidden = workspace.ShowHiddenFiles }
            : FindCriteria.Restore(refining.OptionsToSave());
        var dialog = new FindFilesDialog(Content.XamlRoot, service, folder, criteria);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || dialog.Accepted is not { } options
            || _workspace != workspace || _search != search || workspace.Normalize(pane) != pane
            || ticket != original.NavigationToken || version != search.ViewVersion) return;
        workspace.ActivatePane(pane);
        await search.FindFilesAsync(options, pane, DispatchToUi);
    }

    private async Task RefineSearchAsync()
    {
        if (_search is not { IsActive: true, CanCancel: false } search) return;
        if (search.IsAdvanced)
        {
            await FindFilesAsync(search);
            return;
        }
        var options = search.OptionsToSave();
        var fields = new StackPanel { Spacing = 10 };
        fields.Children.Add(new TextBlock { Text = $"{options.Query}  ·  {options.SearchPath}", TextWrapping = TextWrapping.Wrap });
        var limits = new Grid { ColumnSpacing = 12 };
        limits.ColumnDefinitions.Add(new ColumnDefinition());
        limits.ColumnDefinitions.Add(new ColumnDefinition());
        var flat = search.Source == SimpleFile.Core.ResultSource.FlatView;
        int limit = flat ? SimpleFile.Core.SearchViewModel.FlatViewLimit : 50_000;
        var results = new NumberBox { Header = $"Results (up to {limit:N0})", Minimum = 1, Maximum = limit, Value = options.MaxResults ?? 1000 };
        var depth = new NumberBox { Header = "Levels (0 for this folder)", Minimum = 0, Maximum = 1024, Value = options.MaxDepth ?? 10 };
        Grid.SetColumn(depth, 1);
        limits.Children.Add(results);
        limits.Children.Add(depth);
        fields.Children.Add(limits);
        var broader = new Button { Content = $"Search up to {limit:N0} results and 1,024 levels" };
        broader.Click += (_, _) => { results.Value = limit; depth.Value = 1024; };
        fields.Children.Add(broader);
        var types = Field("Extensions", string.Join(", ", options.FileTypes ?? []), "jpg, png, dng");
        var minimum = Field("Minimum bytes", options.MinSize?.ToString(CultureInfo.InvariantCulture), "Any");
        var maximum = Field("Maximum bytes", options.MaxSize?.ToString(CultureInfo.InvariantCulture), "Any");
        var start = Field("Modified from", options.DateAfter, "YYYY-MM-DD");
        var end = Field("Modified through", options.DateBefore, "YYYY-MM-DD");
        var walk = new CheckBox { Content = "Read the live folder instead of the Windows index", IsChecked = !search.UseIndex };
        var hidden = new CheckBox { Content = "Include hidden files", IsChecked = options.IncludeHidden };
        var contents = new CheckBox { Content = "Include text files under 2 MB", IsChecked = options.ContentSearch };
        if (!flat) fields.Children.Add(walk);
        fields.Children.Add(hidden);
        if (!flat) fields.Children.Add(contents);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Adjust search", PrimaryButtonText = "Search again", CloseButtonText = "Cancel",
            Content = new ScrollViewer { Content = fields, MaxHeight = Math.Max(160, Content.XamlRoot.Size.Height - 240) },
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                if (!double.IsFinite(results.Value) || !double.IsFinite(depth.Value) ||
                    results.Value != Math.Truncate(results.Value) || depth.Value != Math.Truncate(depth.Value))
                    throw new FormatException("Enter whole numbers for the result and depth limits.");
                options.MaxResults = (int)results.Value;
                options.MaxDepth = (int)depth.Value;
                options.IncludeHidden = hidden.IsChecked == true;
                options.ContentSearch = contents.IsChecked == true;
                options.FileTypes = types.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(t => t.TrimStart('*', '.')).Where(t => t.Length > 0).ToArray();
                if (options.FileTypes.Length == 0) options.FileTypes = null;
                options.MinSize = Bytes(minimum.Text);
                options.MaxSize = Bytes(maximum.Text);
                if (options.MinSize > options.MaxSize) throw new FormatException("Minimum size exceeds maximum size.");
                options.DateAfter = Date(start.Text, false);
                options.DateBefore = Date(end.Text, true);
                if (options.DateAfter is { } after && options.DateBefore is { } before &&
                    DateTimeOffset.Parse(after, CultureInfo.InvariantCulture) > DateTimeOffset.Parse(before, CultureInfo.InvariantCulture))
                    throw new FormatException("The end date must follow the start date.");
            }
            catch (FormatException ex)
            {
                error.Text = ex.Message;
                args.Cancel = true;
            }
        };
        if (await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary && _search == search &&
            search.ExecutedQuery == options.Query && search.Root == options.SearchPath)
            await search.RefineAsync(options, walk.IsChecked == true, DispatchToUi);

        TextBox Field(string header, string? value, string hint)
        {
            var field = new TextBox { Header = header, Text = value ?? "", PlaceholderText = hint };
            fields.Children.Add(field);
            return field;
        }

        static ulong? Bytes(string text) => string.IsNullOrWhiteSpace(text) ? null
            : ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n
            : throw new FormatException("File sizes must be whole numbers of bytes.");

        static string? Date(string text, bool end)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
                throw new FormatException("Enter dates as YYYY-MM-DD.");
            if (end && text.Trim().Length == 10) date = date.AddHours(23).AddMinutes(59).AddSeconds(59);
            return date.ToString("O", CultureInfo.InvariantCulture);
        }
    }
}
