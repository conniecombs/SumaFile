using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

/// <summary>
/// The duplicate checker: its options, the scan's progress and its results. What is selected, and the rules that
/// select, are <see cref="DuplicateResults"/>'s (SimpleFile.Core); this window shows them and passes the user's
/// choice back to <see cref="FileOperationDialogService"/>, which checks the files again and acts.
/// </summary>
public sealed partial class DuplicateCheckerDialog : Window, IScanDialog<DuplicateCheckResult>
{
    private const int DefaultWidth = 900;
    private const int DefaultHeight = 680;
    private const int FoldersInMenus = 12;

    private TaskCompletionSource<ContentDialogResult>? _resultSource;
    private ContentDialogResult _result = ContentDialogResult.None;
    private bool _closed;
    private bool _isNetwork;
    private DuplicateCheckerOptions _options = new();

    public DuplicateCheckerDialog()
    {
        InitializeComponent();
        SecondaryWindowChrome.Apply(
            this,
            title: null,
            DefaultWidth,
            DefaultHeight,
            cancel: OnCancelAccelerator,
            primary: OnPrimaryAccelerator);

        Closed += OnWindowClosed;
        LimitDepthCheck_Changed(this, new RoutedEventArgs());
    }

    public string Directory { get; set; } = string.Empty;

    /// <summary>The scan's options as the window shows them now, and its size when it closed.</summary>
    public DuplicateCheckerOptions CurrentOptions => _closed ? _options : ReadOptions();

    /// <summary>The folders to scan: one on each line of the folder box, each once.</summary>
    public string[] Folders =>
    [
        .. FoldersTextBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    public DuplicateScanOptions ScanOptions => ReadOptions().ToScanOptions(Folders, _isNetwork);

    public DuplicateCheckResult? Result { get; private set; }

    /// <summary>The results and what is selected in them; null until a scan has finished.</summary>
    public DuplicateResults? Results { get; private set; }

    /// <summary>The action chosen with Apply: <c>recycle</c>, <c>move</c>, <c>delete</c> or <c>hardlink</c>; null when none was.</summary>
    public string? RequestedAction { get; private set; }

    public bool IsScanning { get; private set; }
    public bool ScanWasCancelled { get; private set; }

    /// <summary>Asks for a folder; set by the dialog service, which owns the main window's picker.</summary>
    public Func<string?, Task<string?>>? PickFolderAsync { get; set; }

    public event EventHandler? ScanCancelled;
    public event EventHandler<string>? PreviewRequested;
    public event EventHandler<string>? OpenRequested;
    public event EventHandler<string>? RevealRequested;

    /// <summary>
    /// Fills the window from the saved options, with <paramref name="directory"/> as the folder to scan, and gives
    /// it the size it had when it was last closed.
    /// </summary>
    public void ConfigureForPath(string directory, bool isNetwork, DuplicateCheckerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Directory = directory;
        _isNetwork = isNetwork;
        _options = options;
        FoldersTextBox.Text = directory;
        MinSizeInput.Value = options.MinSizeKb;
        IncludeEmptyCheck.IsChecked = options.IncludeEmpty;
        MaxSizeInput.Value = options.MaxSizeMb;
        Choose(FileTypesBox, options.FileTypes);
        CustomExtensionsTextBox.Text = options.CustomExtensions;
        ExcludePatternsTextBox.Text = options.SkipPatterns;
        SkipExtensionsTextBox.Text = options.SkipExtensions;
        Choose(MatchByBox, options.MatchBy);
        SkipHiddenCheck.IsChecked = options.SkipHidden;
        FollowLinksCheck.IsChecked = options.FollowLinks;
        AcrossFoldersCheck.IsChecked = options.AcrossFoldersOnly;
        LimitDepthCheck.IsChecked = options.LimitDepth;
        MaxDepthInput.Value = options.MaxDepth;
        PartialHashInput.Value = options.QuickCheckKb;
        Choose(NetworkModeBox, options.NetworkMode);
        UseCacheCheck.IsChecked = options.UseCache;
        Choose(SortBox, options.Sort);
        Choose(ActionBox, options.Action);
        if (options.WindowWidth >= 600 && options.WindowHeight >= 480)
        {
            SecondaryWindowChrome.Resize(this, (int)options.WindowWidth, (int)options.WindowHeight);
        }

        FileTypesBox_SelectionChanged(this, null!);
        FoldersTextBox_TextChanged(this, null!);
        BindFolderPath();
    }

    public void ShowConfiguration()
    {
        IsScanning = false;
        ScanWasCancelled = false;
        RequestedAction = null;
        Title = "Find Duplicates";
        WindowTitleText.Text = "Find Duplicates";
        PhaseConfig.Visibility = Visibility.Visible;
        PhaseScan.Visibility = Visibility.Collapsed;
        PhaseResults.Visibility = Visibility.Collapsed;
        StartScanButton.IsEnabled = Folders.Length > 0;
        BindFolderPath();
    }

    public void ShowScanning()
    {
        IsScanning = true;
        Title = "Finding Duplicates";
        WindowTitleText.Text = "Finding Duplicates";
        ScanProgress.IsIndeterminate = true;
        ScanProgress.Value = 0;
        ScanStatusText.Text = "Preparing scan";
        ScanCurrentItem.Text = string.Join("; ", Folders);
        CancelScanButton.IsEnabled = true;
        PhaseConfig.Visibility = Visibility.Collapsed;
        PhaseScan.Visibility = Visibility.Visible;
        PhaseResults.Visibility = Visibility.Collapsed;
    }

    public void ShowResults(DuplicateCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        IsScanning = false;
        Result = result;
        if (Results is not null)
        {
            Results.SelectionChanged -= OnSelectionChanged;
        }

        Results = new DuplicateResults(result, _options.ProtectedFolders);
        Results.SelectionChanged += OnSelectionChanged;
        Title = "Duplicate Results";
        WindowTitleText.Text = "Duplicate Results";
        PhaseConfig.Visibility = Visibility.Collapsed;
        PhaseScan.Visibility = Visibility.Collapsed;
        PhaseResults.Visibility = Visibility.Visible;
        SummaryGroups.Text = Results.GroupCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        SummaryFiles.Text = Results.FileCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        SummaryReclaimable.Text = EntryPresentation.FormatCompactFileSize(Results.ReclaimableBytes);
        ShowNote(result);
        SelectMenuButton.IsEnabled = Results.CanAct;
        ProtectMenuButton.IsEnabled = Results.CanAct;
        ActionBox.IsEnabled = Results.CanAct;
        BuildFolderMenus();
        ShowRows();
        OnSelectionChanged(this, EventArgs.Empty);
    }

    public void UpdateProgress(ProgressUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Total > 0)
        {
            ScanProgress.IsIndeterminate = false;
            ScanProgress.Maximum = update.Total;
            ScanProgress.Value = Math.Min(update.Current, update.Total);
            ScanStatusText.Text = $"{update.Current:N0} of {update.Total:N0}";
        }
        else
        {
            ScanProgress.IsIndeterminate = true;
            ScanStatusText.Text = update.Current > 0
                ? $"{update.Current:N0} files found"
                : string.IsNullOrWhiteSpace(update.Status)
                    ? "Scanning files"
                    : update.Status;
        }

        if (!string.IsNullOrWhiteSpace(update.CurrentItem))
        {
            ScanCurrentItem.Text = update.CurrentItem;
        }
    }

    public Task<ContentDialogResult> ShowScanHostAsync()
    {
        if (_closed)
        {
            return Task.FromResult(_result);
        }

        _resultSource = new TaskCompletionSource<ContentDialogResult>();
        Activate();
        return _resultSource.Task;
    }

    public void CloseScanHost()
    {
        if (!_closed)
        {
            Close();
        }
    }

    private DuplicateCheckerOptions ReadOptions()
    {
        static double Number(NumberBox box, double fallback) => double.IsNaN(box.Value) ? fallback : box.Value;
        var options = _options;
        options.MinSizeKb = Math.Max(0, Number(MinSizeInput, 1));
        options.IncludeEmpty = IncludeEmptyCheck.IsChecked == true;
        options.MaxSizeMb = Math.Max(0, Number(MaxSizeInput, 0));
        options.FileTypes = Chosen(FileTypesBox, "all");
        options.CustomExtensions = CustomExtensionsTextBox.Text;
        options.SkipPatterns = ExcludePatternsTextBox.Text;
        options.SkipExtensions = SkipExtensionsTextBox.Text;
        options.MatchBy = Chosen(MatchByBox, "content");
        options.SkipHidden = SkipHiddenCheck.IsChecked == true;
        options.FollowLinks = FollowLinksCheck.IsChecked == true;
        options.AcrossFoldersOnly = AcrossFoldersCheck.IsChecked == true && AcrossFoldersCheck.IsEnabled;
        options.LimitDepth = LimitDepthCheck.IsChecked == true;
        options.MaxDepth = (int)Math.Max(0, Math.Floor(Number(MaxDepthInput, 4)));
        options.QuickCheckKb = Math.Clamp(Number(PartialHashInput, 64), 4, DuplicateCheckerOptions.MaxQuickCheckKb);
        options.NetworkMode = Chosen(NetworkModeBox, "auto");
        options.UseCache = UseCacheCheck.IsChecked == true;
        options.Sort = Chosen(SortBox, "reclaimable");
        options.Action = Chosen(ActionBox, "recycle");
        if (Results is not null)
        {
            options.ProtectedFolders = [.. Results.ProtectedFolders];
        }

        return options;
    }

    private static void Choose(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, tag)) ?? box.Items.FirstOrDefault();

    private static string Chosen(ComboBox box, string fallback) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private void OnLoaded(object sender, RoutedEventArgs e) => BindFolderPath();

    private void BindFolderPath()
    {
        var folders = Folders;
        FolderPathText.Text = folders.Length switch
        {
            0 => "No folder chosen",
            1 => folders[0],
            _ => $"{folders[0]} and {folders.Length - 1} more",
        };
        ToolTipService.SetToolTip(FolderPathText, string.Join(Environment.NewLine, folders));
    }

    private void FoldersTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var several = Folders.Length > 1;
        AcrossFoldersCheck.IsEnabled = several;
        if (StartScanButton is not null && PhaseConfig.Visibility == Visibility.Visible)
        {
            StartScanButton.IsEnabled = Folders.Length > 0;
        }

        BindFolderPath();
    }

    private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (PickFolderAsync is null || await PickFolderAsync(Folders.FirstOrDefault()) is not { Length: > 0 } folder)
        {
            return;
        }

        FoldersTextBox.Text = string.Join(Environment.NewLine, [.. Folders, folder]);
    }

    private void FileTypesBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomExtensionsTextBox is not null)
        {
            CustomExtensionsTextBox.Visibility = Chosen(FileTypesBox, "all") == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void StartScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (Folders.Length == 0)
        {
            return;
        }

        ReadOptions();
        _result = ContentDialogResult.Primary;
        StartScanButton.IsEnabled = false;
        _resultSource?.TrySetResult(_result);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseWithResult(ContentDialogResult.None);

    // Escape: cancel a running scan or close the window.
    private void OnCancelAccelerator()
    {
        if (IsScanning)
        {
            RequestScanCancel();
        }

        CloseWithResult(ContentDialogResult.None);
    }

    // Ctrl+Enter: start the scan on the options page, or apply the action on the results page.
    private void OnPrimaryAccelerator()
    {
        if (PhaseConfig.Visibility == Visibility.Visible && StartScanButton.IsEnabled)
        {
            StartScanButton_Click(this, new RoutedEventArgs());
        }
        else if (PhaseResults.Visibility == Visibility.Visible && ApplyButton.IsEnabled)
        {
            ApplyButton_Click(this, new RoutedEventArgs());
        }
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        RequestScanCancel();
        CloseWithResult(ContentDialogResult.None);
    }

    private void LimitDepthCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (MaxDepthInput is not null)
        {
            MaxDepthInput.IsEnabled = LimitDepthCheck?.IsChecked == true;
        }
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (Results is not { CanAct: true, SelectedCount: > 0 })
        {
            return;
        }

        RequestedAction = Chosen(ActionBox, "recycle");
        CloseWithResult(ContentDialogResult.Primary);
    }

    private void ActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ApplyButton is null)
        {
            return;
        }

        ApplyButton.Content = Chosen(ActionBox, "recycle") switch
        {
            "move" => "Move…",
            "delete" => "Delete",
            "hardlink" => "Replace",
            _ => "Move to Recycle Bin",
        };
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        // What the controls say, while they are there to ask.
        ReadOptions();
        // The size it is opened at next time, in layout units.
        var scale = SecondaryWindowChrome.ScaleFor(this);
        if (scale > 0)
        {
            _options.WindowWidth = AppWindow.Size.Width / scale;
            _options.WindowHeight = AppWindow.Size.Height / scale;
        }

        _closed = true;
        if (IsScanning)
        {
            RequestScanCancel();
        }

        _resultSource?.TrySetResult(_result);
    }

    private void RequestScanCancel()
    {
        if (ScanWasCancelled)
        {
            return;
        }

        ScanWasCancelled = true;
        CancelScanButton.IsEnabled = false;
        ScanStatusText.Text = "Cancelling scan";
        ScanCancelled?.Invoke(this, EventArgs.Empty);
    }

    private void CloseWithResult(ContentDialogResult result)
    {
        _result = result;
        _resultSource?.TrySetResult(result);
        CloseScanHost();
    }

    // ---------------------------------------------------------------------------------------------------------
    // Results
    // ---------------------------------------------------------------------------------------------------------

    private void ShowNote(DuplicateCheckResult result)
    {
        var lines = new List<string>();
        var severity = InfoBarSeverity.Informational;
        if (Results is { CanAct: false })
        {
            severity = InfoBarSeverity.Warning;
            lines.Add(result.MatchBy == "name"
                ? "These files have the same name; nothing was read, so they may differ. Scan by contents to act on them."
                : "These files have the same size and name; nothing was read, so they may differ. Scan by contents to act on them.");
        }

        if (result.CachedFiles > 0)
        {
            lines.Add($"{result.CachedFiles:N0} copies were known from an earlier scan and were not read again. They are read before anything is done to them.");
        }

        if (result.SkippedFiles > 0)
        {
            lines.Add($"{result.SkippedFiles:N0} files or folders could not be read, or are online only in a cloud folder, and are not in the results.");
        }

        ResultsNote.Severity = severity;
        ResultsNote.Message = string.Join(" ", lines);
        ResultsNote.IsOpen = lines.Count > 0;
    }

    private void ShowRows()
    {
        if (Results is null)
        {
            return;
        }

        var sort = Chosen(SortBox, "reclaimable") switch
        {
            "size" => DuplicateSort.FileSize,
            "copies" => DuplicateSort.Copies,
            "name" => DuplicateSort.Name,
            "folder" => DuplicateSort.Folder,
            _ => DuplicateSort.ReclaimableSpace,
        };
        GroupsList.ItemsSource = Results.Rows(sort, FilterTextBox.Text);
    }

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        if (Results is null)
        {
            return;
        }

        SummarySelected.Text = Results.SelectedCount == 0
            ? "None"
            : $"{EntryPresentation.FormatCompactFileSize(Results.SelectedBytes)} in {Results.SelectedCount:N0}";
        ApplyButton.IsEnabled = Results.CanAct && Results.SelectedCount > 0;
    }

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e) => ShowRows();

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowRows();

    private void FileCheckbox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: DuplicateFileItem file } box && Results is not null)
        {
            if (!Results.SetSelected(file, box.IsChecked == true))
            {
                box.IsChecked = file.IsSelected;
            }
        }
    }

    private void KeepNewest_Click(object sender, RoutedEventArgs e) => Results?.Keep(DuplicateKeepRule.Newest);

    private void KeepOldest_Click(object sender, RoutedEventArgs e) => Results?.Keep(DuplicateKeepRule.Oldest);

    private void KeepShortest_Click(object sender, RoutedEventArgs e) => Results?.Keep(DuplicateKeepRule.ShortestPath);

    private void GlobalClear_Click(object sender, RoutedEventArgs e) => Results?.Clear();

    private async void SelectMatching_Click(object sender, RoutedEventArgs e)
    {
        if (Results is null || Content.XamlRoot is null)
        {
            return;
        }

        var pattern = NamedTextBox("Pattern");
        pattern.PlaceholderText = "*.tmp or *\\Downloads\\*";
        var dialog = new ContentDialog
        {
            Title = "Select files that match",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "A name or path, with * for any text and ? for one character. One copy of every group stays.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    pattern,
                },
            },
            PrimaryButtonText = "Select",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            Results.SelectMatching(pattern.Text);
        }
    }

    private static TextBox NamedTextBox(string name)
    {
        var box = new TextBox();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>The scanned folders and those with the most copies, for "Keep the copies in" and "Protect".</summary>
    private void BuildFolderMenus()
    {
        if (Results is null)
        {
            return;
        }

        var folders = Results.FoldersByCount(FoldersInMenus);
        KeepInFolderMenu.Items.Clear();
        foreach (var folder in folders)
        {
            var item = new MenuFlyoutItem { Text = folder };
            item.Click += (_, _) => Results?.Keep(DuplicateKeepRule.InFolder, folder);
            KeepInFolderMenu.Items.Add(item);
        }

        var other = new MenuFlyoutItem { Text = "Another folder…" };
        other.Click += async (_, _) =>
        {
            if (PickFolderAsync is not null && await PickFolderAsync(Folders.FirstOrDefault()) is { Length: > 0 } folder)
            {
                Results?.Keep(DuplicateKeepRule.InFolder, folder);
            }
        };
        KeepInFolderMenu.Items.Add(other);
        BuildProtectMenu(folders);
    }

    private void BuildProtectMenu(IReadOnlyList<string> folders)
    {
        ProtectMenu.Items.Clear();
        if (Results is null)
        {
            return;
        }

        foreach (var folder in folders)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = folder,
                IsChecked = Results.ProtectedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase),
            };
            item.Click += (_, _) => SetProtected(folder, item.IsChecked);
            ProtectMenu.Items.Add(item);
        }

        foreach (var folder in Results.ProtectedFolders.Where(folder => !folders.Contains(folder, StringComparer.OrdinalIgnoreCase)))
        {
            var item = new ToggleMenuFlyoutItem { Text = folder, IsChecked = true };
            item.Click += (_, _) => SetProtected(folder, item.IsChecked);
            ProtectMenu.Items.Add(item);
        }

        ProtectMenu.Items.Add(new MenuFlyoutSeparator());
        var other = new MenuFlyoutItem { Text = "Protect another folder…" };
        other.Click += async (_, _) =>
        {
            if (PickFolderAsync is not null && await PickFolderAsync(Folders.FirstOrDefault()) is { Length: > 0 } folder)
            {
                SetProtected(folder, true);
            }
        };
        ProtectMenu.Items.Add(other);
    }

    private void SetProtected(string folder, bool isProtected)
    {
        if (Results is null)
        {
            return;
        }

        var folders = Results.ProtectedFolders.Where(existing => !PathRules.PathsEqual(existing, folder)).ToList();
        if (isProtected)
        {
            folders.Add(folder);
        }

        Results.SetProtectedFolders(folders);
        _options.ProtectedFolders = folders;
        BuildProtectMenu(Results.FoldersByCount(FoldersInMenus));
    }

    private void GroupRow_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: DuplicateGroupItem group } element || Results is not { CanAct: true })
        {
            return;
        }

        var menu = new MenuFlyout();
        Add(menu, "Keep the newest copy here", () => Results.Keep(DuplicateKeepRule.Newest, only: group));
        Add(menu, "Keep the oldest copy here", () => Results.Keep(DuplicateKeepRule.Oldest, only: group));
        Add(menu, "Clear this group", () => Results.Clear(group));
        ShowMenu(menu, element, args);
    }

    private void FileRow_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: DuplicateFileItem file } element)
        {
            return;
        }

        var menu = new MenuFlyout();
        Add(menu, "Preview", () => PreviewRequested?.Invoke(this, file.Path));
        Add(menu, "Open", () => OpenRequested?.Invoke(this, file.Path));
        Add(menu, "Show in folder", () => RevealRequested?.Invoke(this, file.Path));
        if (Results is { CanAct: true })
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(menu, "Keep only this copy", () => Results.KeepOnly(file));
            Add(menu, "Protect this folder", () => SetProtected(file.Folder, true));
        }

        ShowMenu(menu, element, args);
    }

    private static void Add(MenuFlyout menu, string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static void ShowMenu(MenuFlyout menu, FrameworkElement element, ContextRequestedEventArgs args)
    {
        if (args.TryGetPosition(element, out var point))
        {
            menu.ShowAt(element, point);
        }
        else
        {
            menu.ShowAt(element);
        }

        args.Handled = true;
    }

    private void FileRow_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DuplicateFileItem file })
        {
            PreviewRequested?.Invoke(this, file.Path);
            e.Handled = true;
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (Results is null)
        {
            return;
        }

        var picker = new FileSavePicker { SuggestedFileName = "duplicates" };
        picker.FileTypeChoices.Add("CSV", [".csv"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is not { } file)
        {
            return;
        }

        try
        {
            // With a byte order mark, so that a spreadsheet reads the names as UTF-8.
            await File.WriteAllTextAsync(file.Path, Results.ToCsv(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ResultsNote.Severity = InfoBarSeverity.Error;
            ResultsNote.Message = $"The list could not be saved: {exception.Message}";
            ResultsNote.IsOpen = true;
        }
    }
}

/// <summary>A group's line or a file's line, by what the row is.</summary>
public sealed partial class DuplicateRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? GroupTemplate { get; set; }
    public DataTemplate? FileTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is DuplicateGroupItem ? GroupTemplate : FileTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
