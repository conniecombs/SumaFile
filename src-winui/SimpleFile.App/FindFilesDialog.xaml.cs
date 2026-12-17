using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class FindFilesDialog : ContentDialog
{
    private readonly FileOperationService _service;
    private readonly string _root;
    internal SearchOptions? Accepted { get; private set; }
    private static readonly string[] Modes = ["wildcard", "literal", "regex"];
    private static readonly string[] Kinds = ["all", "files", "folders"];

    internal FindFilesDialog(XamlRoot root, FileOperationService service, string folder, FindCriteria criteria)
    {
        _root = folder;
        _service = service;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 104, 310, 472);
        Body.MaxHeight = Math.Max(210, root.Size.Height - 220);
        var nearest = PathRules.Basename(folder);
        Folder.Text = folder.Length > 55 && !string.IsNullOrEmpty(nearest) ? $"{nearest}   ·   {folder}" : folder;
        ToolTipService.SetToolTip(Folder, folder);
        Pattern.Text = criteria.Name;
        Mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, criteria.Mode));
        Kind.SelectedIndex = Math.Max(0, Array.IndexOf(Kinds, criteria.Kind));
        ContainsText.Text = criteria.Text;
        Expression.IsChecked = criteria.Regex;
        Whole.IsChecked = criteria.WholeWords;
        LineSearch.IsChecked = criteria.LineSearch;
        ContainsText.TextChanged += (_, _) => UpdateContentHint();
        UpdateContentHint();
        MatchCase.IsChecked = criteria.CaseSensitive;
        Hidden.IsChecked = criteria.Hidden;
        Exclude.Text = criteria.Exclude;
        Minimum.Text = criteria.Minimum;
        Maximum.Text = criteria.Maximum;
        FromDate.Text = criteria.From;
        ThroughDate.Text = criteria.Through;
        Limit.Value = criteria.Limit;
        Depth.Value = criteria.Depth;
        More.IsExpanded = criteria.Depth != 1024 || criteria.Limit != 10000 ||
            criteria.Minimum.Length + criteria.Maximum.Length + criteria.From.Length + criteria.Through.Length > 0;
        Opened += (_, _) =>
        {
            Pattern.Focus(FocusState.Programmatic);
            Pattern.SelectAll();
        };
    }

    private void UpdateContentHint(object sender, RoutedEventArgs args) => UpdateContentHint();

    private void UpdateContentHint()
    {
        if (ContentHint is null) return;
        LineSearch.IsEnabled = ContainsText.Text.Length > 0;
        var hint = LineSearch.IsEnabled && LineSearch.IsChecked == true
            ? "Matches stay on one line. Files with lines over 2 MiB are skipped."
            : "Searches whole files under 2 MB.";
        ContentHint.Text = hint + " Reads UTF-8 and BOM-marked UTF-16. Online-only files follow the download setting.";
    }

    private void UpdateHint(object sender, SelectionChangedEventArgs e)
    {
        if (Hint == null) return;
        Hint.Text = Mode.SelectedIndex switch
        {
            1 => "Match any part of a name. Punctuation is treated literally.",
            2 => @"Use a pattern such as ^report-\d{4}\.pdf$ to match the file name.",
            _ => "Separate masks with a semicolon, for example *.txt; *.log",
        };
    }

    private async void Search(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            Body.IsEnabled = false;
            Problem.Visibility = Visibility.Collapsed;
            var options = new FindCriteria
            {
                Name = Pattern.Text, Text = ContainsText.Text, Exclude = Exclude.Text,
                Mode = Modes[Mode.SelectedIndex], Kind = Kinds[Kind.SelectedIndex],
                Regex = Expression.IsChecked == true, WholeWords = Whole.IsChecked == true,
                LineSearch = LineSearch.IsChecked == true,
                CaseSensitive = MatchCase.IsChecked == true, Hidden = Hidden.IsChecked == true,
                Minimum = Minimum.Text, Maximum = Maximum.Text, From = FromDate.Text, Through = ThroughDate.Text,
                Depth = Depth.Value, Limit = Limit.Value,
            }.Build(_root);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await _service.ValidateSearchAsync(options, timeout.Token).WaitAsync(timeout.Token);
            Accepted = options;
            args.Cancel = false;
        }
        catch (Exception error)
        {
            Problem.Text = error is OperationCanceledException ? "The file service is busy. Try again." : error.Message;
            ToolTipService.SetToolTip(Problem, Problem.Text);
            Problem.Visibility = Visibility.Visible;
            Body.ChangeView(null, 0, null, true);
        }
        finally
        {
            Body.IsEnabled = true;
            deferral.Complete();
        }
    }
}
