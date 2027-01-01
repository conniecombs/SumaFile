using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class SyncDialog : ContentDialog
{
    private readonly UiActionRunner _uiActions;
    private SyncReviewPager _pages = new();
    private SyncSummary? _reviewedSummary;
    private string? _pageError;
    private string _beforePageError = "";
    private bool _stale;
    private FileOperationService _service = null!;
    private Func<string?, Task<string?>> _pick = null!;
    private SyncPair _initial = null!, _pair = null!;
    private IReadOnlyList<SyncPair> _saved = [];
    private SyncPlan? _plan;
    private CancellationTokenSource? _work;
    private bool _loading, _closed, _removing, _versions, _confirmation;
    private readonly string? _recoverRun;
    internal bool Restored { get; private set; }
    internal string? VersionFolder { get; private set; }
    internal HashSet<string> RestoredRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
    private SyncGroup CurrentGroup => (SyncGroup)Math.Max(0, Group.SelectedIndex);
    private bool _selectedOnly => _initial.Selection is not null;
    private bool Compact => Body.Width < 680 || Body.Height < 470;
    private readonly double _reviewHeight;
    private void FitEditor() => Body.Height = Protection.IsExpanded ? _reviewHeight : Math.Min(500, _reviewHeight);
    internal SyncPlan? Accepted { get; private set; }
    internal SyncApproval Approval { get; private set; } = new();
    internal bool Saved => _saved.Any(p => p.Id == _pair.Id && p.Signature == _pair.Signature);

    internal SyncDialog(XamlRoot root, FileOperationService service, SyncPair initial,
        Func<string?, Task<string?>> pick, bool preview = false, string? recoverRun = null)
    {
        _recoverRun = recoverRun;
        _service = service;
        _initial = _pair = initial;
        _pick = pick;
        _uiActions = new((_, message) => Status.Text = message);
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 140, 370, 820);
        Left.TextChanged += (_, _) => ToolTipService.SetToolTip(Left, Left.Text);
        Right.TextChanged += (_, _) => ToolTipService.SetToolTip(Right, Right.Text);
        _reviewHeight = Math.Clamp(root.Size.Height - 179, 312, 590);
        if (_reviewHeight < 440)
        {
            Review.RowSpacing = 4;
            Body.RowSpacing = 6;
            Status.MaxLines = 1;
        }
        FitEditor();
        Protection.Expanding += (_, _) => Body.Height = _reviewHeight;
        Protection.Collapsed += (_, _) => FitEditor();
        if (Body.Width < 660)
        {
            Grid.SetColumnSpan(Comparison, 2);
            Grid.SetColumn(Verify, 0);
            Grid.SetColumnSpan(Verify, 2);
            Grid.SetRow(Verify, 1);
            PairBar.RowSpacing = 8;
            Grid.SetColumnSpan(Pairs, 5);
            foreach (var button in PairBar.Children.OfType<Button>()) Grid.SetRow(button, 1);
        }
        if (Body.Width < 785) Decisions.Orientation = Orientation.Vertical;
        Group.ItemsSource = new[] { "All changes", "Copy to right", "Copy to left", "Delete right", "Delete left",
            "Conflicts", "Same size, other time", "Protected", "Skipped", "Actions and conflicts" };
        Group.SelectedIndex = 0;
        Opened += async (_, _) => await _uiActions.RunAsync("Sync folders", () => WorkAsync(async token =>
        {
            if (_recoverRun is not null)
            {
                BeginReview(true);
                await PageAsync();
                return;
            }
            await LoadPairsAsync(initial, token);
            if (preview || _selectedOnly) await PreviewAsync(false, token);
        }));
        Closed += (_, _) =>
        {
            _closed = true;
            _uiActions.Close();
            if (_work is null) EndReview();
            else _work.Cancel();
        };
    }

    private void EndReview()
    {
        _pages.Close(_plan);
        _plan = null;
        _reviewedSummary = null;
        _pageError = null;
        _stale = false;
    }

    private async Task WorkAsync(Func<CancellationToken, Task> body)
    {
        if (_work is not null || _closed) return;
        using var work = new CancellationTokenSource();
        _work = work;
        try
        {
            Busy.Visibility = Visibility.Visible;
            Editor.IsEnabled = Review.IsHitTestVisible = Filter.IsEnabled = Group.IsEnabled = Rows.IsEnabled = IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
            CloseButtonText = "Stop";
            await body(work.Token);
            work.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (!_closed) Status.Text = "Stopped.";
        }
        catch (SyncReviewChangedException error)
        {
            if (_closed) return;
            _stale = true;
            _confirmation = false;
            SaveReviewedPair.IsEnabled = Previous.IsEnabled = Next.IsEnabled = Go.IsEnabled = false;
            Decisions.IsHitTestVisible = false;
            Status.Text = error.Message;
        }
        catch (Exception error)
        {
            if (!_closed) Status.Text = error.Message;
        }
        finally
        {
            _work = null;
            if (_closed) EndReview();
            else
            {
                Busy.Visibility = Visibility.Collapsed;
                Editor.IsEnabled = Review.IsHitTestVisible = Filter.IsEnabled = Group.IsEnabled = Rows.IsEnabled = IsSecondaryButtonEnabled = true;
                if (_stale) Filter.IsEnabled = Group.IsEnabled = Rows.IsEnabled = false;
                CloseButtonText = "Close";
                EnableRun();
            }
        }
    }

    private async Task LoadPairsAsync(SyncPair selected, CancellationToken token)
    {
        _saved = await SyncPair.ReadAsync(_service, token);
        token.ThrowIfCancellationRequested();
        _loading = true;
        Pairs.ItemsSource = _saved.Select(pair => pair.Name).ToList();
        Pairs.SelectedIndex = _saved.ToList().FindIndex(pair => pair.Id == selected.Id);
        _loading = false;
        Fill(selected);
    }

    private void Fill(SyncPair pair)
    {
        _pair = pair;
        _removing = false;
        Remove.Content = "Remove";
        PairName.Text = pair.Name;
        Left.Text = pair.Left;
        Right.Text = pair.Right;
        // Keep the distinguishing folder names in sight for long shared prefixes.
        Left.SelectionStart = Left.Text.Length;
        Right.SelectionStart = Right.Text.Length;
        ToolTipService.SetToolTip(Left, pair.Left);
        ToolTipService.SetToolTip(Right, pair.Right);
        Mode.SelectedIndex = (int)pair.Mode;
        Verify.IsChecked = pair.VerifyCopies;
        Hidden.IsChecked = pair.IncludeHidden;
        KeepLinks.IsChecked = pair.KeepLinks;
        Permanent.IsChecked = pair.Permanent;
        Comparison.SelectedIndex = pair.CompareContents ? 1 : pair.SizeOnly ? 2 : 0;
        Days.Value = pair.RetentionDays;
        Threshold.Value = pair.DeleteWarningPercent;
        Exclusions.Text = pair.Exclude;
        Remove.IsEnabled = Versions.IsEnabled = _saved.Any(p => p.Id == pair.Id);
        PairBar.Visibility = _selectedOnly ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = pair.LastRun is { } when ? $"Last successful run   {when.LocalDateTime:g}" : "Preview to review every action before starting.";
    }

    private SyncPair ReadPair()
    {
        if (_selectedOnly) return _initial.Normalize();
        static int Number(double value) => double.IsFinite(value) && Math.Truncate(value) == value
            ? checked((int)value) : throw new InvalidDataException("Enter whole numbers for retention and warning limits.");
        return (_pair with
        {
            Name = PairName.Text, Left = Left.Text, Right = Right.Text, Mode = (SyncMode)Mode.SelectedIndex,
            VerifyCopies = Verify.IsChecked == true, IncludeHidden = Hidden.IsChecked == true,
            Permanent = Permanent.IsChecked == true, SizeOnly = Comparison.SelectedIndex == 2,
            CompareContents = Comparison.SelectedIndex == 1,
            KeepLinks = KeepLinks.IsChecked == true, Exclude = Exclusions.Text,
            RetentionDays = Number(Days.Value), DeleteWarningPercent = Number(Threshold.Value),
        }).Normalize();
    }

    private void OnPair(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && Pairs.SelectedIndex >= 0) Fill(_saved[Pairs.SelectedIndex]);
    }

    private void OnComparison(object sender, SelectionChangedEventArgs e)
    {
        FirstRun.Text = Comparison.SelectedIndex switch
        {
            1 => "Reads every included file. Matching content counts even if dates differ. Unreadable files stay protected. This may download cloud files.",
            2 => "Files of equal length count as matches. This can miss edits, including different photos of the same size.",
            _ => "Equal sizes and similar dates count as matches. The first comparison groups equal sizes with different dates for review.",
        };
    }

    private void OnMode(object sender, SelectionChangedEventArgs e)
    {
        if (Rule is not null) Rule.Text = Mode.SelectedIndex switch
        {
            0 => "The right folder will match the left. Items found only on the right are removed.",
            1 => "The left folder will match the right. Items found only on the left are removed.",
            _ => "Carry changes in both directions. Resolve conflicts before running. A new pair keeps items found on only one side.",
        };
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        Pairs.SelectedIndex = -1;
        Fill(new() { Name = "New pair", Left = _initial.Left, Right = _initial.Right });
    }

    private async void OnSave(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Save pair", SaveAsync);

    private Task SaveAsync() => WorkAsync(async token =>
    {
        var pair = ReadPair();
        await SyncPair.SaveAsync(_service, pair, token: token);
        await LoadPairsAsync(pair, token);
        Status.Text = $"Saved {pair.Name}. Select the pair here or on Home to preview it.";
    });

    private async void OnSaveReviewedPair(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Save reviewed pair", SaveReviewedPairAsync);

    private async Task SaveReviewedPairAsync()
    {
        if (_pages.Busy || !_pages.HasPage || _stale || _plan is not { CanSavePair: true } plan) return;
        await WorkAsync(async token =>
        {
            Status.Text = "Saving the comparison…";
            await _pages.ReadersFinished.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await plan.SavePairAsync(_service, token);
            if (_closed) return;
            _pair = plan.Pair;
            _saved = [.. _saved, _pair];
            _loading = true;
            Pairs.ItemsSource = _saved.Select(pair => pair.Name).ToList();
            Pairs.SelectedIndex = _saved.Count - 1;
            _loading = false;
            Remove.IsEnabled = Versions.IsEnabled = true;
            SaveReviewedPair.Visibility = Visibility.Collapsed;
            TotalsAndWarnings();
            Status.Text = $"Saved {_pair.Name}. " + Status.Text;
        });
    }

    private async void OnRemove(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Remove pair", RemoveAsync);

    private async Task RemoveAsync()
    {
        if (!_removing)
        {
            _removing = true;
            Remove.Content = "Confirm removal";
            Status.Text = "Remove this pair from the list? Files and versions will stay in place.";
            return;
        }
        await WorkAsync(async token =>
        {
            await SyncPair.SaveAsync(_service, _pair, remove: true, token: token);
            await LoadPairsAsync(new() { Name = "New pair", Left = _initial.Left, Right = _initial.Right }, token);
        });
    }

    private async void OnBrowseLeft(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Choose left folder", () => BrowseAsync(Left));
    private async void OnBrowseRight(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Choose right folder", () => BrowseAsync(Right));
    private Task BrowseAsync(TextBox box) => WorkAsync(async token =>
    {
        var chosen = await _pick(box.Text);
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(chosen)) box.Text = chosen;
    });

    private async Task PreviewAsync(bool quick, CancellationToken token)
    {
        _pair = ReadPair();
        Status.Text = "Reading both folders…";
        var report = new Progress<SyncProgress>(state =>
        {
            if (!token.IsCancellationRequested && _work?.Token == token && _plan is null) Status.Text = $"{state.Detail}  ·  {state.Done:N0} items";
        });
        var preview = await SyncPlan.PreviewAsync(_pair, report, token, oneOff: !Saved);
        if (token.IsCancellationRequested || _closed)
        {
            preview.Dispose();
            token.ThrowIfCancellationRequested();
            return;
        }
        _plan = preview;
        if (quick && _plan.Summary.CanStartImmediately)
        {
            Accept();
            return;
        }
        BeginReview(false);
        TotalsAndWarnings();
        await PageAsync();
    }

    private void BeginReview(bool versions)
    {
        Body.Height = _reviewHeight;
        _versions = versions;
        _loading = true;
        Filter.Text = "";
        Group.SelectedIndex = !versions && _plan is { } plan ? (int)plan.Summary.InitialGroup : 0;
        Filter.IsEnabled = Group.IsEnabled = _work is null;
        _loading = false;
        Status.Text = "";
        Review.Visibility = Visibility.Visible;
        ReviewSides.Visibility = ExportReview.Visibility = versions ? Visibility.Collapsed : Visibility.Visible;
        SaveReviewedPair.Visibility = !versions && _plan?.CanSavePair == true ? Visibility.Visible : Visibility.Collapsed;
        SaveReviewedPair.Content = _saved.Any(p => p.Id == _pair.Id) ? "Save as new pair" : "Save pair";
        if (!versions) SetReviewSides();
        Editor.Visibility = Visibility.Collapsed;
        Title = versions ? "Recover versions" : $"Review · {_pair.Name}";
        Group.Visibility = Rows.Visibility = Decisions.Visibility = versions ? Visibility.Collapsed : Visibility.Visible;
        Totals.Visibility = !versions && !Compact ? Visibility.Visible : Visibility.Collapsed;
        CompactTotals.Visibility = !versions && Compact ? Visibility.Visible : Visibility.Collapsed;
        Jump.Visibility = Visibility.Collapsed;
        OpenVersionFolder.Visibility = VersionList.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        PrimaryButtonText = versions ? "Restore" : "Run sync";
        SecondaryButtonText = _selectedOnly || _recoverRun is not null ? "" : "Back";
        if (versions) Overview.Text = (_recoverRun is null ? "" : $"Versions from this run of {_pair.Name}. ")
            + "Restore beside any current file. Windows keeps recycled files in the Recycle Bin.";
    }

    private void Back()
    {
        EndReview();
        _pages = new();
        Rows.ItemsSource = VersionList.ItemsSource = null;
        _versions = _confirmation = false;
        Title = "Sync folders";
        FitEditor();
        Review.Visibility = Warning.Visibility = Approve.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Status.Text = "";
        PrimaryButtonText = "Preview";
        SecondaryButtonText = "Run";
        EnableRun();
    }

    private async void OnVersions(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Recover versions", VersionsAsync);

    private async Task VersionsAsync()
    {
        _pair = _saved.First(p => p.Id == _pair.Id);
        BeginReview(true);
        await PageAsync();
    }

    private void TotalsAndWarnings()
    {
        var s = _plan!.Summary;
        ToRight.Text = $"{s.ToRight:N0}  ·  {EntryPresentation.FormatFileSize((ulong)s.BytesRight)}";
        ToLeft.Text = $"{s.ToLeft:N0}  ·  {EntryPresentation.FormatFileSize((ulong)s.BytesLeft)}";
        Deletions.Text = $"{s.DeleteLeft:N0} left  ·  {s.DeleteRight:N0} right";
        var compact = new List<string>();
        if (s.ToRight > 0) compact.Add($"→ {ToRight.Text}");
        if (s.ToLeft > 0) compact.Add($"← {ToLeft.Text}");
        if (s.Deletes > 0) compact.Add($"Delete {Deletions.Text}");
        CompactTotals.Text = string.Join("    ", compact);
        CompactTotals.Visibility = Compact && compact.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var counts = new List<string>();
        if (s.Interrupted > 0) counts.Add($"{s.Interrupted:N0} interrupted");
        if (s.Conflicts > 0) counts.Add(s.Conflicts == 1 ? "1 conflict" : $"{s.Conflicts:N0} conflicts");
        if (s.SameSize > 0) counts.Add($"{s.SameSize:N0} same size, other time");
        if (s.Replacements > 0) counts.Add(s.Replacements == 1 ? "1 replacement" : $"{s.Replacements:N0} replacements");
        if (s.Skipped > 0) counts.Add($"{s.Skipped:N0} skipped");
        if (s.Blocked > 0) counts.Add($"{s.Blocked:N0} protected");
        if (s.Unchanged > 0 || counts.Count == 0) counts.Add($"{s.Unchanged:N0} matched");
        if (_pair.CompareContents) counts.Add($"SHA-256 · {s.HashedFiles:N0} files · {EntryPresentation.FormatFileSize((ulong)s.HashedBytes)}");
        Overview.Text = string.Join("  ·  ", counts);
        var warnings = new List<string>();
        if (s.Interrupted > 0) warnings.Add("A replacement was interrupted. Check the files and saved versions.");
        if (s.EmptyWarning) warnings.Add("A side or a folder came back empty. Check that both drives are connected.");
        if (s.DeletionWarning) warnings.Add($"Deletions exceed {_pair.DeleteWarningPercent}% on one side.");
        if (_pair.Permanent && s.Replacements + s.Deletes > 0)
            warnings.Add($"{s.Replacements + s.Deletes:N0} old items will be removed permanently.");
        Warning.Text = string.Join(" ", warnings);
        Warning.Visibility = Approve.Visibility = warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Approve.IsChecked = false;
        _confirmation = false;
        PrimaryButtonText = s.Actions + s.Conflicts > 0 ? "Run sync" : Saved ? "Record matches" : "Done";
        Status.Text = s.Conflicts > 0 ? "Resolve or skip every conflict before running."
            : s.Blocked > 0 ? "Review Protected to see which folders were left alone."
            : s.Actions == 0 && !Saved ? (_selectedOnly ? "No selected items will change."
                : "No copies or deletions. Save the pair to record matches for next time.")
            : s.SameSize > 0 ? "Same size, other time is treated as matched unless you choose otherwise."
            : s.Actions > 0 ? "Check the direction of each change before running."
            : "No copies or deletions. Record matches for the next comparison.";
        EnableRun();
    }

    private void EnableRun()
    {
        if (_closed || _work is not null || _pages.Busy) return;
        if (_stale || ((_versions || _plan is not null) && !_pages.HasPage))
        {
            IsPrimaryButtonEnabled = OpenVersionFolder.IsEnabled = false;
            return;
        }
        if (Difference.Content is not null) { IsPrimaryButtonEnabled = false; return; }
        OpenVersionFolder.IsEnabled = _versions && VersionList.SelectedIndex >= 0;
        IsPrimaryButtonEnabled = _versions ? VersionList.SelectedIndex >= 0 :
            _plan is null || (_plan.Summary.Conflicts == 0 && (Approve.Visibility != Visibility.Visible || Approve.IsChecked == true));
    }

    private async void OnOpenVersionFolder(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Open version folder", OpenVersionFolderAsync);

    private async Task OpenVersionFolderAsync()
    {
        if (_pages.Busy || !_pages.HasPage || !_versions || VersionList.SelectedItem is not SyncVersion version) return;
        await WorkAsync(async token =>
        {
            var folder = await SyncPlan.VersionFolderAsync(_pair, version, token: token);
            token.ThrowIfCancellationRequested();
            if (_closed) return;
            VersionFolder = folder;
            Hide();
        });
    }

    private void OnApprove(object sender, RoutedEventArgs e) => EnableRun();
    private void OnClose(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (CloseComparison()) { args.Cancel = true; return; }
        if (_work is null || _work.IsCancellationRequested) return;
        args.Cancel = true;
        _work.Cancel();
        CloseButtonText = "Close";
        Status.Text = "Stopping… You can close this window while the drive responds.";
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await _uiActions.RunAsync("Preview or run sync", PrimaryAsync);
    }

    private async Task PrimaryAsync()
    {
        if (_closed || _work is not null) return;
        if (_pages.Busy || _stale || !IsPrimaryButtonEnabled) return;
        if (_plan is { Summary.Actions: 0, Summary.Conflicts: 0 } && !Saved)
        {
            Hide();
            return;
        }
        if (_versions && VersionList.SelectedItem is SyncVersion version)
        {
            await WorkAsync(async token =>
            {
                var restored = await SyncPlan.RestoreAsync(_pair, version.Id, expectedStored: version.Stored);
                Restored = true;
                RestoredRoots.Add(version.Root);
                token.ThrowIfCancellationRequested();
                Status.Text = $"Restored {restored}";
                await PageAsync(_pages.Offset);
            });
        }
        else if (_versions) return;
        else if (_plan is null) await WorkAsync(t => PreviewAsync(false, t));
        else if (!_confirmation && (_plan.Summary.DeletionWarning || _pair.Permanent && _plan.Summary.Replacements + _plan.Summary.Deletes > 0))
        {
            _confirmation = true;
            PrimaryButtonText = "Confirm and run";
            Status.Text = $"Confirm {_plan.Summary.Deletes:N0} deletions and {_plan.Summary.Replacements:N0} replacements.";
        }
        else if (_pages.ReadersFinished is { IsCompleted: false } pending)
        {
            await WorkAsync(async token =>
            {
                await pending.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                Accept();
            });
        }
        else Accept();
    }

    private void Accept()
    {
        Approval = new(Approve.IsChecked == true, _confirmation, _confirmation);
        Accepted = _plan;
        _plan = null;
        Hide();
    }

    private async void OnSecondary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await _uiActions.RunAsync("Back or run sync", SecondaryAsync);
    }

    private async Task SecondaryAsync()
    {
        if (_closed || _work is not null) return;
        if (CloseComparison()) return;
        if (_versions || _plan is not null) Back();
        else await WorkAsync(t => PreviewAsync(true, t));
    }
}
