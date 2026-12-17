using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// "Compare with other pane…": compares the selected items with the other pane's folder, through their
    /// subfolders, without copying anything. The comparison is a task in the Transfers window with Cancel and
    /// Pause. When it has run to its end, a dialog shows what it found and offers the copy that would follow.
    /// </summary>
    private async Task CompareWithOtherPaneAsync()
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        var paths = SelectedPaths;
        if (workspace is null || fileOps is null || _transfer is null || paths is null || paths.Length == 0)
        {
            return;
        }

        var destination = workspace.OtherPanePath();
        if (destination is null)
        {
            // The command is disabled in single-pane mode; a stray one just says why.
            SetStatusText("Turn on dual pane to compare with the other pane.");
            return;
        }

        if (PathRules.AllLieDirectlyIn(paths, destination))
        {
            // Both panes show the folder the selection is in: every item would be compared with itself.
            SetStatusText("The other pane shows the same folder. Open another folder there first.");
            return;
        }

        // The pane is named now: after the comparison the active pane can be a different one.
        var destinationPane = workspace.OtherPane().Id;
        TransferComparison? found = null;
        var operation = _transfer.EnqueueComparison(
            TransferComparisonText.RowTitle(paths.Length, destination),
            destination,
            async (row, token) =>
            {
                // EnqueueComparison starts the runner synchronously on this (UI) thread, so the progress posts
                // every update back to the UI thread.
                var progress = new Progress<ProgressUpdate>(row.ApplyProgress);
                var tuning = new Progress<TuningUpdate>(row.ApplyTuning);
                found = await fileOps.CompareAsync(
                    paths,
                    destination,
                    progress,
                    operationId => RunOnUiThread(() => row.SetOperationId(operationId)),
                    token,
                    tuning);
                return TransferOperationStatus.Completed;
            });
        ShowTransferProgressWindow(activate: false);
        ScheduleTransferWindowReveal(operation);

        var status = await operation.CompletionTask;
        if (status != TransferOperationStatus.Completed || found is null || !ReferenceEquals(_workspace, workspace))
        {
            // Cancelled or failed (the row says which), or the window moved on meanwhile.
            return;
        }

        var answer = await ShowComparisonAsync(found, destination, CancellationToken.None);
        if (answer is null)
        {
            return;
        }

        if (answer == "mirror-selection")
        {
            await MirrorSelectionAsync(paths, destination);
            return;
        }

        var space = TransferSpace.Compare(found, answer == TransferComparisonText.ActionForMissingAndDifferent);
        if (space.Tight && !await AskAboutPreflightAsync([space.Warning(destination)], false, CancellationToken.None))
            return;

        await TransferWithConflictAsync(paths, destination, move: false, decidedAction: answer);
        if (!ReferenceEquals(_workspace, workspace)
            || !PathRules.PathsEqual(workspace.Pane(destinationPane).Path, destination))
        {
            // The window moved on, or that pane was taken elsewhere meanwhile: leave it where the user put it.
            return;
        }

        await workspace.NavigatePaneAsync(destinationPane, destination, HistoryMode.None, activate: false);
    }

    /// <summary>
    /// The result of a comparison: what was read, a row for each class, the rule the classes go by, and what a
    /// copy would do. Returns the answer for files that are there when a copy button was chosen (Skip for the
    /// missing files, the rule for the missing and different ones), and null for Close, which is the default.
    /// </summary>
    private async Task<string?> ShowComparisonAsync(TransferComparison found, string destination,
        CancellationToken cancellationToken, Func<string?, Task<string?>>? pickFolder = null)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Both copy buttons and Close share the dialog's width in thirds, and a third of the usual dialog cuts
            // "Copy missing and different files" off: the dialog is then wider, where the window has the room.
            var twoCopyButtons = TransferComparisonText.CanCopyMissing(found.Total) && TransferComparisonText.CanCopyDifferent(found.Total);
            var width = TransferComparisonText.ContentWidth(twoCopyButtons, Content.XamlRoot?.Size.Width ?? 0);
            var content = new StackPanel { Spacing = 12, MinWidth = width, MaxWidth = Math.Max(width, 640) };
            content.Children.Add(new TextBlock { Text = TransferComparisonText.Read(found), TextWrapping = TextWrapping.Wrap });
            content.Children.Add(ComparisonTable(TransferComparisonText.Rows(found.Total)));
            if (TransferComparisonText.CanCopyDifferent(found.Total))
                content.Children.Add(ComparisonSpacePanel(found));
            if (found.Items.Length > 1)
                content.Children.Add(ComparisonItems(found.Items));

            content.Children.Add(Note(TransferComparisonText.Rule));
            if (TransferComparisonText.TimesNote(found.Total) is { } times)
            {
                content.Children.Add(Note(times));
            }

            if (TransferComparisonText.NothingToCopy(found.Total) is { } nothing)
            {
                content.Children.Add(new TextBlock { Text = nothing, TextWrapping = TextWrapping.Wrap });
            }

            var dialog = new ContentDialog
            {
                Title = TransferComparisonText.DialogTitle(destination),
                Content = new ScrollViewer
                {
                    Content = content,
                    Padding = new Thickness(0, 0, 12, 0),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                },
                CloseButtonText = TransferComparisonText.Close,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot,
            };
            if (width > TransferComparisonText.UsualContentWidth)
            {
                // A dialog is 548 wide at most unless it is told otherwise: the content and the padding around it.
                dialog.Resources["ContentDialogMaxWidth"] = width + 64;
            }

            // A copy button is there only when it has something to copy.
            if (TransferComparisonText.CanCopyMissing(found.Total))
            {
                dialog.PrimaryButtonText = TransferComparisonText.CopyMissing;
            }

            if (TransferComparisonText.CanCopyDifferent(found.Total))
            {
                dialog.SecondaryButtonText = TransferComparisonText.CopyMissingAndDifferent;
            }

            bool mirror = false;
            var mirrorButton = new Button { Content = "Mirror to the other pane…" };
            mirrorButton.Click += (_, _) => { mirror = true; dialog.Hide(); };
            using var save = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var export = new Button { Name = "SaveComparisonReport", Content = "Save report…" };
            ToolTipService.SetToolTip(export, "Save a JSON report with paths, counts, space estimates and up to 100 examples per group.");
            var status = Note("");
            status.Name = "ComparisonSaveStatus";
            status.IsTextSelectionEnabled = true;
            status.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var token = save.Token;
            dialog.Closing += (_, _) => save.Cancel();
            export.Click += async (_, _) =>
            {
                if (!export.IsEnabled || token.IsCancellationRequested) return;
                export.IsEnabled = mirrorButton.IsEnabled = dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                try
                {
                    if (await (pickFolder ?? PickFolderAsync)(null) is not { Length: > 0 } folder || token.IsCancellationRequested)
                        return;
                    status.Text = "Saving report…";
                    status.Visibility = Visibility.Visible;
                    var file = await ComparisonReport.ExportAsync(folder, destination, found, token);
                    if (!token.IsCancellationRequested) status.Text = $"Saved to {file}";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (token.IsCancellationRequested) return;
                    status.Text = $"Could not save the report. {error.Message}";
                    status.Visibility = Visibility.Visible;
                }
                finally
                {
                    if (!token.IsCancellationRequested)
                        export.IsEnabled = mirrorButton.IsEnabled = dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = true;
                }
            };
            buttons.Children.Add(mirrorButton);
            buttons.Children.Add(export);
            content.Children.Add(buttons);
            content.Children.Add(status);
            content.Children.Add(Note("Review copies and removals inside the selected items only. Other items in the destination stay in place."));

            var answer = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (mirror) return "mirror-selection";
            return answer switch
            {
                ContentDialogResult.Primary => TransferComparisonText.ActionForMissing,
                ContentDialogResult.Secondary => TransferComparisonText.ActionForMissingAndDifferent,
                _ => null,
            };
        }
        finally
        {
            _transferPromptGate.Release();
        }

        TextBlock Note(string text) => new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Brush("SfTextMutedBrush"),
        };
    }

    /// <summary>
    /// The classes as a table: a label, how many, how large. A class that has examples shows them on request,
    /// in a closed section below its row, with a line that counts those it does not name.
    /// </summary>
    private Grid ComparisonTable(IReadOnlyList<TransferComparisonText.Row> rows)
    {
        var table = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        void Place(FrameworkElement element, int column, int span = 1)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(element, table.RowDefinitions.Count - 1);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            table.Children.Add(element);
        }

        foreach (var row in rows)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 26 });
            Place(new TextBlock { Text = row.Label, TextWrapping = TextWrapping.Wrap }, 0);
            Place(new TextBlock { Text = row.Count, HorizontalAlignment = HorizontalAlignment.Right }, 1);
            Place(
                new TextBlock
                {
                    Text = row.Size,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = Brush("SfTextMutedBrush"),
                },
                2);
            if (row.Examples.Count == 0)
            {
                continue;
            }

            var details = new StackPanel
            {
                Spacing = 3, Padding = new Thickness(10, 6, 10, 8), Visibility = Visibility.Collapsed,
                Background = Brush("SfBgTertiaryBrush"), CornerRadius = new CornerRadius(4),
            };
            var paths = new Button
            {
                Content = $"Paths ({row.Examples.Count:N0})", FontSize = 12, Tag = row.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 2, 8, 3),
            };
            AutomationProperties.SetName(paths, $"Show paths for {row.Label}");
            paths.Click += (_, _) =>
            {
                var open = details.Visibility == Visibility.Collapsed;
                details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                paths.Content = open ? "Hide paths" : $"Paths ({row.Examples.Count:N0})";
                AutomationProperties.SetName(paths, $"{(open ? "Hide" : "Show")} paths for {row.Label}");
                if (details.Children.Count > 0) return;
                foreach (var example in row.Examples)
                {
                    var path = new TextBlock
                    {
                        Text = example, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                        IsTextSelectionEnabled = true,
                    };
                    ToolTipService.SetToolTip(path, example);
                    details.Children.Add(path);
                }
                if (row.More is { } more)
                    details.Children.Add(new TextBlock { Text = more, FontSize = 12, Foreground = Brush("SfTextMutedBrush") });
            };
            Place(paths, 3);
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(details, 0, span: 4);
        }

        return table;
    }
}
