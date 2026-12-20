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

    private Task<bool> PageAsync(long offset = 0, bool typing = false)
    {
        if (_closed || _loading || _stale || (!_versions && _plan is null)) return Task.FromResult(false);
        var filter = Filter.Text;
        var group = CurrentGroup;
        var plan = _plan;
        var summary = plan?.Summary;
        var pair = _pair;
        var versions = _versions;
        var total = versions || !string.IsNullOrWhiteSpace(filter) ? 0 : plan!.Count(group);
        Previous.IsEnabled = Next.IsEnabled = Go.IsEnabled = SaveReviewedPair.IsEnabled = false;
        IsPrimaryButtonEnabled = OpenVersionFolder.IsEnabled = VersionList.IsEnabled = Rows.IsEnabled = Decisions.IsHitTestVisible = false;

        Task<bool> Load<T>(Func<CancellationToken, Task<IReadOnlyList<T>>> read, Action<IReadOnlyList<T>> show) =>
            _pages.LoadAsync(offset, async token =>
            {
                if (typing) await Task.Delay(160, token);
                return await read(token);
            }, rows =>
            {
                show(rows);
                _reviewedSummary = summary;
                Previous.IsEnabled = offset > 0;
                Next.IsEnabled = _pages.HasNext;
                PageInfo.Text = rows.Count == 0 ? "No items in this group." : $"Items {offset + 1:N0}–{offset + rows.Count:N0}";
                Jump.Visibility = total > SyncReviewPager.PageSize ? Visibility.Visible : Visibility.Collapsed;
                PageNumber.Text = _pages.Number.ToString();
                PageCount.Text = $"of {SyncReviewPager.Pages(total):N0}";
                if (_pageError is not null && Status.Text == _pageError) Status.Text = _beforePageError;
                _pageError = null;
            }, error =>
            {
                if (_pageError is null) _beforePageError = Status.Text;
                Status.Text = _pageError = error.Message;
                if (versions) VersionList.ItemsSource = null;
                else Rows.ItemsSource = null;
                PageInfo.Text = "";
                PageNumber.Text = _pages.Number.ToString();
                Previous.IsEnabled = _pages.Offset > 0;
                Next.IsEnabled = false;
            }, () =>
            {
                if (_closed) return;
                SaveReviewedPair.IsEnabled = _pages.HasPage;
                Go.IsEnabled = VersionList.IsEnabled = Rows.IsEnabled = Decisions.IsHitTestVisible = true;
                EnableRun();
            }, _work?.Token ?? default);

        if (versions)
            return Load(token => SyncPlan.VersionsAsync(pair, offset, filter.Trim(), run: _recoverRun, token: token),
                rows => VersionList.ItemsSource = rows);
        return Load(token => plan!.PageAsync(group, filter, offset, SyncReviewPager.PageSize + 1, token), rows =>
        {
            Rows.ItemsSource = rows;
            if (rows.Count > 0) Rows.SelectedIndex = 0;
            UpdateDecisions();
        });
    }

    private Task JumpAsync()
    {
        if (_plan is null || _work is not null || _pages.Busy || Jump.Visibility != Visibility.Visible)
            return Task.CompletedTask;
        if (_pages.TryJump(PageNumber.Text, _plan.Count(CurrentGroup), out var offset)) return PageAsync(offset);
        PageNumber.Text = _pages.Number.ToString();
        PageNumber.SelectAll();
        return Task.CompletedTask;
    }

    private async void OnGo(object sender, RoutedEventArgs e) => await _uiActions.RunAsync("Go to page", JumpAsync);
    private async void OnPageKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await _uiActions.RunAsync("Go to page", JumpAsync);
    }

    private async void OnPrevious(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Previous page", () => !_pages.Busy && _work is null && _pages.Offset > 0
            ? PageAsync(Math.Max(0, _pages.Offset - SyncReviewPager.PageSize)) : Task.CompletedTask);

    private async void OnNext(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Next page", () => !_pages.Busy && _work is null && _pages.HasNext
            ? PageAsync(checked(_pages.Offset + SyncReviewPager.PageSize)) : Task.CompletedTask);

    private async void OnGroup(object sender, SelectionChangedEventArgs e) =>
        await _uiActions.RunAsync("Change group", () => _work is null ? PageAsync() : Task.CompletedTask);

    private async void OnFilter(object sender, TextChangedEventArgs e) =>
        await _uiActions.RunAsync("Filter paths", () => _work is null ? PageAsync(typing: true) : Task.CompletedTask);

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

    private async void OnExportReview(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Export preview", ExportReviewAsync);

    private async Task ExportReviewAsync()
    {
        if (_pages.Busy || !_pages.HasPage || _stale || _plan is not { } plan) return;
        await WorkAsync(async token =>
        {
            Status.Text = "Choose a report folder outside both sync locations.";
            var folder = await _pick(null);
            if (_closed) return;
            if (folder is null) { Status.Text = "Export cancelled."; return; }
            token.ThrowIfCancellationRequested();
            Status.Text = "Saving the complete preview…";
            var path = await plan.ExportReviewAsync(folder, token);
            if (!_closed) Status.Text = $"Preview saved to {path}";
        });
    }

    private async void OnCompareFiles(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Compare files", CompareFilesAsync);

    private async Task CompareFilesAsync()
    {
        if (_pages.Busy || !_pages.HasPage || _stale || Rows.SelectedItem is not SyncRow row || _plan is not { } plan) return;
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

    private Task DecisionAsync(Func<SyncRow, SyncAction> choose)
    {
        if (_pages.Busy || !_pages.HasPage || _stale || Rows.SelectedItem is not SyncRow row
            || _plan is not { } plan || _reviewedSummary is not { } summary) return Task.CompletedTask;
        var all = AllRemaining.Visibility == Visibility.Visible && AllRemaining.IsChecked == true;
        var index = Rows.SelectedIndex;
        return WorkAsync(async token =>
        {
            await plan.DecideReviewedAsync(row, summary, choose(row), all, token);
            if (_closed) return;
            TotalsAndWarnings();
            if (!await PageAsync(_pages.Offset)) return;
            if (Rows.Items.Count == 0 && _pages.Offset > 0 && !await PageAsync(_pages.Offset - SyncReviewPager.PageSize)) return;
            if (Rows.Items.Count > 0) Rows.SelectedIndex = Math.Clamp(index, 0, Rows.Items.Count - 1);
        });
    }

    private async void OnSkip(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Skip or include", () => DecisionAsync(row => row.Action == SyncAction.Skip ? row.Original : SyncAction.Skip));

    private async void OnUseLeft(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Use left", () => DecisionAsync(_ => SyncAction.CopyRight));

    private async void OnUseRight(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Use right", () => DecisionAsync(_ => SyncAction.CopyLeft));

    private async void OnUseBoth(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Keep both", () => DecisionAsync(_ => SyncAction.KeepBoth));

    private async void OnUseTime(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Review time difference", () => DecisionAsync(row =>
            row.Action != SyncAction.SameSize ? SyncAction.SameSize : _pair.Mode switch
            {
                SyncMode.MirrorToRight => SyncAction.CopyRight,
                SyncMode.MirrorToLeft => SyncAction.CopyLeft,
                _ => SyncAction.Conflict,
            }));
}
