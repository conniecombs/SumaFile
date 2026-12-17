using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class FileActionResultsDialog : ContentDialog
{
    private readonly FileActionRow[] _rows;
    private readonly Action<string> _copy;
    private FileActionRow[] _visible = [];
    private CancellationTokenSource? _filter;
    private bool _active;
    private readonly long _omitted;

    internal FileActionResultsDialog(XamlRoot root, FileActionKind kind, IReadOnlyList<PathOutcome> outcomes,
        Action<string>? copy = null)
        : this(root, outcomes.Select(row => FileActionResults.Describe(kind, row)).ToArray(), copy)
    {
        Title = kind switch
        {
            FileActionKind.Restore => "Restore results",
            FileActionKind.Recycle => "Recycle Bin results",
            FileActionKind.HardLink => "Hard link results",
            _ => "Permanent deletion results",
        };
        Summary.Text = FileActionResults.Summary(kind, outcomes);
        OpenRows(0);
    }

    internal FileActionResultsDialog(XamlRoot root, SyncRunResults sync, Action<string>? copy = null)
        : this(root, sync.Items.Select(item => item.AsFileRow()).ToArray(), copy)
    {
        Title = "Sync results";
        _omitted = sync.Omitted;
        var state = sync.Status switch
        {
            SyncRunStatus.Cancelled => " · Cancelled",
            SyncRunStatus.Failed when sync.Totals.Failed == 0 => " · Stopped",
            _ => "",
        };
        Summary.Text = $"{sync.Name}{state} · {sync.Totals.Summary}";
        Body.Height = Math.Clamp(root.Size.Height - 190, 300, 516);
        Body.RowSpacing = 8;
        Summary.MaxLines = 2;
        Summary.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(Summary, $"{sync.Left} ↔ {sync.Right}\n{Summary.Text}");
        ((ComboBoxItem)Scope.Items[0]).Content = "Failed";
        Scope.Items.Add(new ComboBoxItem { Content = "Skipped" });
        Scope.Items.Add(new ComboBoxItem { Content = "Protected" });
        CopyPaths.Content = "Copy relative paths";
        ToolTipService.SetToolTip(CopyPaths, "Copy the listed paths relative to the sync folders");
        if (_rows.Length == 0)
        {
            Empty.Text = sync.Error ?? (sync.Totals.Unconfirmed > 0
                ? "No actions were confirmed. Compare the folders again." : "No item details were recorded.");
            Empty.TextWrapping = TextWrapping.Wrap;
            Empty.MaxLines = 4;
        }
        OpenRows(_rows.Any(row => row.SyncOutcome == SyncItemOutcome.Failed) ? 0 : 2);
    }

    private FileActionResultsDialog(XamlRoot root, FileActionRow[] rows, Action<string>? copy)
    {
        _copy = copy ?? CopyToClipboard;
        _rows = rows;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 116, 352, 728);
        Body.Height = Math.Clamp(root.Size.Height - 214, 312, 492);
        Closed += (_, _) =>
        {
            _active = false;
            _filter?.Cancel();
        };
    }

    private void OpenRows(int scope)
    {
        Scope.SelectedIndex = scope;
        _active = true;
        ShowRows(_rows.Where(row => InScope(row, scope)).ToArray());
    }

    private static bool InScope(FileActionRow row, int index) => index switch
    {
        0 => row.SyncOutcome is null ? !row.Completed : row.SyncOutcome == SyncItemOutcome.Failed,
        1 => row.Completed,
        3 => row.SyncOutcome == SyncItemOutcome.Skipped,
        4 => row.SyncOutcome == SyncItemOutcome.Protected,
        _ => true,
    };

    internal static async Task ReviewAsync(XamlRoot root, FileActionKind kind, IReadOnlyList<PathOutcome>? outcomes)
    {
        if (outcomes is not { Count: > 1 } || outcomes.All(row => row.Done)) return;
        await DialogHost.ShowAsync(new FileActionResultsDialog(root, kind, outcomes));
    }

    private void ShowRows(FileActionRow[] rows)
    {
        _visible = rows;
        Files.ItemsSource = rows;
        Files.SelectedIndex = rows.Length == 0 ? -1 : 0;
        if (rows.Length > 0) Files.ScrollIntoView(rows[0]);
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowDetails();
        CopyPaths.IsEnabled = rows.Length > 0;
        Count.Text = $"{rows.Length:N0} of {_rows.Length:N0} listed" +
            (_omitted > 0 ? $" · {_omitted:N0} more counted only" : "");
    }

    private void ShowDetails()
    {
        var selected = Files.SelectedItem as FileActionRow;
        SelectedPath.Text = selected?.Path ?? "";
        Reason.Text = selected?.Detail ?? "";
        Inspection.ChangeView(null, 0, null, true);
    }

    private void FileSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_active) ShowDetails();
    }

    private void SearchChanged(TextBox sender, TextBoxTextChangingEventArgs args) => Filter();
    private void ScopeChanged(object sender, SelectionChangedEventArgs args) => Filter();

    private async void Filter()
    {
        if (!_active) return;
        if (_transfer is not null) { LoadPage(0); return; }
        _filter?.Cancel();
        using var request = new CancellationTokenSource();
        _filter = request;
        var token = request.Token;
        var scope = Scope.SelectedIndex;
        var query = Search.Text.Trim();
        CopyPaths.IsEnabled = false;
        try
        {
            if (query.Length > 0) await Task.Delay(90, token);
            var matches = await Task.Run(() =>
            {
                var rows = new List<FileActionRow>();
                foreach (var row in _rows)
                {
                    token.ThrowIfCancellationRequested();
                    if (!InScope(row, scope)) continue;
                    if (query.Length == 0 || row.Matches(query)) rows.Add(row);
                }
                return rows.ToArray();
            }, token);
            if (_active && !token.IsCancellationRequested) ShowRows(matches);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_filter == request) _filter = null;
        }
    }

    private void CopyClicked(object sender, RoutedEventArgs args)
    {
        if (_visible.Length == 0 || _filter is not null) return;
        try
        {
            _copy(string.Join(Environment.NewLine, _visible.Select(row => row.Path)));
            Count.Text = _visible.Length == 1 ? "Copied 1 path" : $"Copied {_visible.Length:N0} listed paths";
        }
        catch (Exception)
        {
            Count.Text = "Could not copy the paths. Try again.";
        }
    }

    private static void CopyToClipboard(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }
}
