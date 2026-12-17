using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class SyncDialog
{
    private void SetReviewSides()
    {
        AutomationProperties.SetName(LeftSide, $"Left folder, {_pair.Left}");
        AutomationProperties.SetName(RightSide, $"Right folder, {_pair.Right}");
        ToolTipService.SetToolTip(LeftSide, _pair.Left);
        ToolTipService.SetToolTip(RightSide, _pair.Right);
        ToolTipService.SetToolTip(UseLeft, $"Use the copy from {_pair.Left}");
        ToolTipService.SetToolTip(UseRight, $"Use the copy from {_pair.Right}");
        LeftRoot.Text = _pair.Left;
        RightRoot.Text = _pair.Right;
        FitReviewSides();
    }

    private void OnSidesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width) FitReviewSides();
    }

    private void FitReviewSides()
    {
        if (_versions || LeftRoot?.ActualWidth is not > 4 || RightRoot?.ActualWidth is not > 4) return;
        var paths = PathCaption.Pair(_pair.Left, _pair.Right, LeftRoot.ActualWidth - 3, RightRoot.ActualWidth - 3,
            PathCaptionView.Measure(LeftRoot.FontSize));
        LeftRoot.Text = paths.Left;
        RightRoot.Text = paths.Right;
    }

    private void OnShowRoot(object sender, RoutedEventArgs e)
    {
        var path = ReferenceEquals(sender, LeftSide) ? _pair.Left : _pair.Right;
        var full = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var scroll = new ScrollViewer { Content = full, MaxWidth = Math.Min(490, Body.Width - 48), MaxHeight = 180 };
        new Flyout { Content = scroll }.ShowAt((Button)sender);
    }

    private void OnActionContext(FrameworkElement sender, DataContextChangedEventArgs args) =>
        UpdateActionColor((TextBlock)sender, args.NewValue as SyncRow);

    private void OnActionTheme(FrameworkElement sender, object args) =>
        UpdateActionColor((TextBlock)sender, sender.DataContext as SyncRow);

    private static void UpdateActionColor(TextBlock label, SyncRow? row)
    {
        var key = row?.Action switch
        {
            SyncAction.DeleteLeft or SyncAction.DeleteRight => "SfDecorationDeletedBrush",
            SyncAction.Conflict => "SfDecorationModifiedBrush",
            SyncAction.CopyRight or SyncAction.CopyLeft => row.Replace ? "SfDecorationModifiedBrush" : "SfDecorationAddedBrush",
            SyncAction.KeepBoth => "SfDecorationAddedBrush",
            SyncAction.SameSize or SyncAction.Skip => "SfTextMutedBrush",
            _ => null,
        };
        if (key is null || ThemeResourceLookup.IsHighContrast()) label.ClearValue(TextBlock.ForegroundProperty);
        else label.Foreground = ThemeResourceLookup.Brush(label, key);
    }

    private async Task PageAsync(bool reset = false, bool typing = false)
    {
        if (_closed || _loading || (!_versions && _plan is null)) return;
        if (reset) _offset = 0;
        _paging?.Cancel();
        using var pending = new CancellationTokenSource();
        _paging = pending;
        var token = pending.Token;
        SaveReviewedPair.IsEnabled = Previous.IsEnabled = Next.IsEnabled = false;
        IsPrimaryButtonEnabled = OpenVersionFolder.IsEnabled = VersionList.IsEnabled = Rows.IsEnabled = Decisions.IsHitTestVisible = false;
        try
        {
            if (typing) await Task.Delay(160, token);
            int count;
            if (_versions)
            {
                var page = await SyncPlan.VersionsAsync(_pair, _offset, Filter.Text.Trim(), run: _recoverRun, token: token);
                token.ThrowIfCancellationRequested();
                count = page.Count;
                VersionList.ItemsSource = page.Take(PageSize).ToList();
            }
            else
            {
                var page = await _plan!.PageAsync(CurrentGroup, Filter.Text, _offset, PageSize + 1, token);
                token.ThrowIfCancellationRequested();
                count = page.Count;
                Rows.ItemsSource = page.Take(PageSize).ToList();
                if (count > 0) Rows.SelectedIndex = 0;
                UpdateDecisions();
            }
            Previous.IsEnabled = _offset > 0;
            Next.IsEnabled = count > PageSize;
            PageInfo.Text = count == 0 ? "No items in this group." : $"Items {_offset + 1:N0}–{_offset + Math.Min(count, PageSize):N0}";
            var total = _versions || !string.IsNullOrWhiteSpace(Filter.Text) ? 0 : _plan?.Count(CurrentGroup) ?? 0;
            Jump.Visibility = total > PageSize ? Visibility.Visible : Visibility.Collapsed;
            PageNumber.Text = (_offset / PageSize + 1).ToString();
            PageCount.Text = $"of {(total + PageSize - 1) / PageSize:N0}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            Status.Text = e.Message;
            if (_versions) VersionList.ItemsSource = null;
            else Rows.ItemsSource = null;
        }
        finally
        {
            if (_paging == pending)
            {
                _paging = null;
                SaveReviewedPair.IsEnabled = VersionList.IsEnabled = Rows.IsEnabled = Decisions.IsHitTestVisible = true;
                EnableRun();
            }
        }
    }

    private async Task JumpAsync()
    {
        if (_plan is null || _work is not null || Jump.Visibility != Visibility.Visible) return;
        var pages = (_plan.Count(CurrentGroup) + PageSize - 1) / PageSize;
        if (!long.TryParse(PageNumber.Text, out var page) || page < 1 || page > pages)
        {
            PageNumber.Text = (_offset / PageSize + 1).ToString();
            PageNumber.SelectAll();
            return;
        }
        _offset = (page - 1) * PageSize;
        await PageAsync();
    }

    private async void OnGo(object sender, RoutedEventArgs e) => await JumpAsync();
    private async void OnPageKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await JumpAsync();
    }

    private async void OnPrevious(object sender, RoutedEventArgs e)
    {
        _offset = Math.Max(0, _offset - PageSize);
        await PageAsync();
    }

    private async void OnNext(object sender, RoutedEventArgs e) { _offset += PageSize; await PageAsync(); }
    private async void OnGroup(object sender, SelectionChangedEventArgs e) => await PageAsync(reset: true);
    private async void OnFilter(object sender, TextChangedEventArgs e) => await PageAsync(reset: true, typing: true);
    private void OnRow(object sender, SelectionChangedEventArgs e)
    {
        if (_versions) EnableRun();
        else UpdateDecisions();
    }

    private void UpdateDecisions()
    {
        var selected = Rows.SelectedItem as SyncRow;
        var canEdit = selected is { CanReview: true };
        Decisions.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        if (selected is null || !canEdit) return;
        CompareFiles.Visibility = selected.Left.Kind == SyncEntryKind.File && selected.Right.Kind == SyncEntryKind.File
            ? Visibility.Visible : Visibility.Collapsed;
        ToggleSkip.Content = selected.Action == SyncAction.Skip ? "Include" : "Skip";
        var same = selected.Original == SyncAction.SameSize;
        var conflict = selected.Original == SyncAction.Conflict || same && _pair.Mode == SyncMode.TwoWay;
        UseLeft.Visibility = UseRight.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        UseBoth.Visibility = conflict && selected.Left.Kind == SyncEntryKind.File && selected.Right.Kind == SyncEntryKind.File
            ? Visibility.Visible : Visibility.Collapsed;
        UseTime.Visibility = same ? Visibility.Visible : Visibility.Collapsed;
        UseTime.Content = selected.Action != SyncAction.SameSize ? "Treat as match"
            : _pair.Mode == SyncMode.TwoWay ? "Review as conflict" : _pair.Mode == SyncMode.MirrorToRight ? "Replace on right →" : "← Replace on left";
        AllRemaining.Visibility = selected.Action is SyncAction.Conflict or SyncAction.SameSize ? Visibility.Visible : Visibility.Collapsed;
        var scope = selected.Action == SyncAction.Conflict ? "All unresolved conflicts" : "All remaining time differences";
        AllRemaining.Content = string.IsNullOrWhiteSpace(Filter.Text) ? scope : $"{scope}, including filtered rows";
        AllRemaining.IsChecked = false;
    }

    private async void OnExportReview(object sender, RoutedEventArgs e)
    {
        if (_paging is not null || _plan is not { } plan) return;
        await WorkAsync(async token =>
        {
            Status.Text = "Choose a report folder outside both sync locations.";
            var folder = await _pick(null);
            if (folder is null) { Status.Text = "Export cancelled."; return; }
            token.ThrowIfCancellationRequested();
            Status.Text = "Saving the complete preview…";
            var path = await plan.ExportReviewAsync(folder, token);
            Status.Text = $"Preview saved to {path}";
        });
    }

    private async void OnCompareFiles(object sender, RoutedEventArgs e)
    {
        if (_paging is not null || Rows.SelectedItem is not SyncRow row || _plan is not { } plan) return;
        await WorkAsync(async token =>
        {
            Status.Text = "Comparing both files…";
            var result = await plan.CompareFilesAsync(row.Id, _service.CompareFilesAsync, token);
            token.ThrowIfCancellationRequested();
            if (_closed) return;
            var view = new FileComparisonView(result);
            Difference.Content = view;
            Difference.Visibility = Visibility.Visible;
            Review.Visibility = Visibility.Collapsed;
            Title = $"Compare · {Path.GetFileName(row.Path)}";
            Status.Text = "Return to the review to decide which copy to keep.";
            PrimaryButtonText = "";
            SecondaryButtonText = "Back to review";
        });
    }

    private bool CloseComparison()
    {
        if (Difference.Content is null) return false;
        Difference.Content = null;
        Difference.Visibility = Visibility.Collapsed;
        Review.Visibility = Visibility.Visible;
        Title = $"Review · {_pair.Name}";
        SecondaryButtonText = _selectedOnly ? "" : "Back";
        TotalsAndWarnings();
        CompareFiles.Focus(FocusState.Keyboard);
        return true;
    }

    private Task DecisionAsync(SyncAction action)
    {
        if (_paging is not null || Rows.SelectedItem is not SyncRow row || _plan is null) return Task.CompletedTask;
        var all = AllRemaining.Visibility == Visibility.Visible && AllRemaining.IsChecked == true;
        var index = Rows.SelectedIndex;
        return WorkAsync(async token =>
        {
            await _plan.DecideAsync(row.Id, action, all, token);
            TotalsAndWarnings();
            await PageAsync();
            if (Rows.Items.Count == 0 && _offset > 0)
            {
                _offset -= PageSize;
                await PageAsync();
            }
            if (Rows.Items.Count > 0) Rows.SelectedIndex = Math.Clamp(index, 0, Rows.Items.Count - 1);
        });
    }

    private async void OnSkip(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is SyncRow row) await DecisionAsync(row.Action == SyncAction.Skip ? row.Original : SyncAction.Skip);
    }
    private async void OnUseLeft(object sender, RoutedEventArgs e) => await DecisionAsync(SyncAction.CopyRight);
    private async void OnUseRight(object sender, RoutedEventArgs e) => await DecisionAsync(SyncAction.CopyLeft);
    private async void OnUseBoth(object sender, RoutedEventArgs e) => await DecisionAsync(SyncAction.KeepBoth);
    private async void OnUseTime(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not SyncRow row) return;
        await DecisionAsync(row.Action != SyncAction.SameSize ? SyncAction.SameSize : _pair.Mode switch
        {
            SyncMode.MirrorToRight => SyncAction.CopyRight,
            SyncMode.MirrorToLeft => SyncAction.CopyLeft,
            _ => SyncAction.Conflict,
        });
    }
}
