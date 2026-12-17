using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

/// <summary>One presenter per transfer. Only the prompt gate is shared with other operations and comparisons.</summary>
internal sealed class WinUiTransferPrompts(
    Func<XamlRoot> root,
    Func<string, PaneId?> paneForDestination,
    Func<string, CancellationToken, Task<ImageSource?>> loadConflictThumbnailAsync,
    SemaphoreSlim promptGate,
    ConflictDialog? reuse = null) : ITransferPrompts
{
    private readonly SemaphoreSlim _transferPromptGate = promptGate;
    private ConflictDialog? _conflict = reuse;

    public async Task<SavedScanChoice> AskAboutSavedScanAsync(SavedScans saved, int selected,
        CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new ContentDialog
            {
                Title = SavedScanText.Title,
                Content = new TextBlock { Text = SavedScanText.Question(saved, selected), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = SavedScanText.ReadEverything,
                SecondaryButtonText = SavedScanText.SkipFinished,
                CloseButtonText = SavedScanText.Cancel,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = root(),
            };
            var answer = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            return answer switch
            {
                ContentDialogResult.Primary => SavedScanChoice.ReadEverything,
                ContentDialogResult.Secondary => SavedScanChoice.SkipFinished,
                _ => SavedScanChoice.Cancel,
            };
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    public async Task<bool> ReviewMetadataLossAsync(TransferMetadataReview review,
        bool move, CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new TransferMetadataDialog(root(), review, move);
            var answer = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            return answer == ContentDialogResult.Primary;
        }
        finally { _transferPromptGate.Release(); }
    }

    /// <summary>
    /// The dialog for what the check before a transfer found: a line for each finding, Cancel as the default and
    /// "Continue anyway". True when the user goes on.
    /// </summary>
    public async Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new StackPanel { Spacing = 8 };
            foreach (var line in lines)
            {
                rows.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
            }

            var dialog = new ContentDialog
            {
                Title = TransferPreflightText.Title(move),
                Content = rows,
                PrimaryButtonText = "Continue anyway",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root(),
            };
            var answer = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            return answer == ContentDialogResult.Primary;
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    /// <summary>Offers retry, skip or cancellation for all failed files in this pass.</summary>
    /// <param name="notStarted">
    /// The selected items a stopped pass (a full destination) never started. The prompt says how many: Retry
    /// goes on with them, and Skip leaves them.
    /// </param>
    /// <param name="kept">
    /// The large files the pass kept to be continued. A failed file that is one of them says so, and a line
    /// says what Retry, Skip and Cancel do with it.
    /// </param>
    public async Task<TransferRetryChoice> PromptRetryFailedTransfersAsync(
        IReadOnlyList<TransferFailure> errors,
        bool move,
        int notStarted,
        IReadOnlyList<TransferKept> kept,
        CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new StackPanel { Spacing = 4 };
            foreach (var failure in errors.Take(6))
            {
                var (summary, details) = TransferFailureText.Describe(failure.Kind, failure.Error, failure.Source, move);
                var text = FailureRowText(failure.Source, summary);
                if (TransferKeptFiles.IsKept(failure, kept))
                {
                    text += " (can be continued)";
                }

                if (!string.IsNullOrWhiteSpace(details) && TransferFailureText.ShowsDetailsInRow(summary))
                {
                    text += Environment.NewLine + details;
                }

                var row = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
                if (!string.IsNullOrWhiteSpace(details))
                {
                    // Compact rows keep the raw error in a tooltip.
                    ToolTipService.SetToolTip(row, details);
                }

                rows.Children.Add(row);
            }

            if (errors.Count > 6)
            {
                rows.Children.Add(new TextBlock { Text = $"… and {errors.Count - 6} more", Opacity = 0.8 });
            }

            if (TransferKeptFiles.PromptLine(errors, kept) is { } continued)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = continued,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }

            if (TransferRetryPlan.NotStartedLine(notStarted, move) is { } left)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = left,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }

            var dialog = new ContentDialog
            {
                Title = errors.Count == 1
                    ? $"1 item could not be {(move ? "moved" : "copied")}"
                    : $"{errors.Count} items could not be {(move ? "moved" : "copied")}",
                Content = rows,
                PrimaryButtonText = "Retry",
                SecondaryButtonText = "Skip",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = root(),
            };
            var result = await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            return result switch
            {
                ContentDialogResult.Primary => TransferRetryChoice.Retry,
                ContentDialogResult.Secondary => TransferRetryChoice.Skip,
                _ => TransferRetryChoice.Cancel,
            };
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }

    /// <summary>One retry-prompt row: the plain summary, prefixed with the file name when it does not already name it.</summary>
    private static string FailureRowText(string source, string summary)
    {
        var name = PathRules.Basename(source);
        return string.IsNullOrWhiteSpace(name) || summary.Contains(name, StringComparison.OrdinalIgnoreCase)
            ? summary
            : $"{name} — {summary}";
    }

    public async Task<TransferConflictAnswer?> ChooseConflictActionAsync(TransferConflictRequest request,
        CancellationToken cancellationToken)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = _conflict ??= new ConflictDialog { XamlRoot = root() };
            dialog.SetConflict(new TransferConflictPromptContext(
                Move: request.Move,
                SourceCount: request.Sources.Length,
                Destination: request.Destination,
                TargetPane: paneForDestination(request.Destination),
                Conflicts: request.Conflicts,
                Links: request.Links));
            if (request.Position is { } at)
            {
                dialog.Title = $"{dialog.Title} ({at.Index} of {at.Count})";
            }
            try
            {
                var comparisons = await TransferConflictComparisonLoader.LoadAsync(request.Sources, request.Destination,
                    request.Conflicts, TimeSpan.FromSeconds(2), cancellationToken, request.ExistingConflictPath,
                    request.IncomingConflictPath);
                cancellationToken.ThrowIfCancellationRequested();
                dialog.ThumbnailLoader ??= loadConflictThumbnailAsync;
                dialog.SetComparisons(comparisons, request.AllowReplace && !request.Links);
            }
            catch (TimeoutException)
            {
                // Unreadable types might be folders or the source itself. Never
                // permit replacement based on a missing comparison.
                dialog.ComparisonTimedOut();
            }
            cancellationToken.ThrowIfCancellationRequested();
            await DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true);
            cancellationToken.ThrowIfCancellationRequested();
            // The dialog's own Result is the radio choice made with Continue; Stop / Escape is Cancel.
            string? action = dialog.Result switch
            {
                ConflictResolution.Replace => TransferConflictActions.Replace,
                ConflictResolution.Skip => TransferConflictActions.Skip,
                ConflictResolution.KeepBoth => TransferConflictActions.KeepBoth,
                ConflictResolution.ReplaceIfNewer => TransferConflictActions.ReplaceOlder,
                ConflictResolution.ReplaceIfDifferent => TransferConflictActions.ReplaceDifferent,
                _ => null,
            };
            return action is null ? null : new TransferConflictAnswer(action, dialog.ApplyToAllChecked);
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }
}
