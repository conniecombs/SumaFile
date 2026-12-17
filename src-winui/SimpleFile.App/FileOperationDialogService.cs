using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

internal sealed partial class FileOperationDialogService
{
    private readonly Func<ExplorerWorkspace?> _workspace;
    private readonly Func<XamlRoot> _xamlRoot;
    private readonly Func<nint> _ownerHwnd;
    private readonly Func<FileRow?> _selectedItem;
    private readonly Func<FileRow[]> _selectedEntries;
    private readonly Func<string[]?> _selectedPaths;
    private readonly Func<string, CancellationTokenSource> _beginUtilityOperation;
    private SettingsWindow? _settingsWindow;
    private readonly Action<CancellationTokenSource> _finishUtilityOperation;
    private readonly Func<CancellationTokenSource> _beginArchiveOperation;
    private readonly Action<CancellationTokenSource> _finishArchiveOperation;
    private readonly Func<string?, Task<string?>> _pickFolderAsync;
    private readonly Func<string?, Task<string?>> _pickFileAsync;
    private readonly Func<string, Func<Task>, Task> _runUiActionAsync;
    private readonly Action<string, string, InfoBarSeverity> _showMessage;
    private readonly Action<FileRow> _queuePreview;
    private readonly Func<FileEntry, FileRow> _toFileRow;
    private readonly Action _refreshView;
    private readonly Action<string?> _applyTheme;
    private readonly Action _applyKeyboardShortcuts;
    private readonly Action _applyCommandSurfaceLayout;
    private readonly Func<CancellationToken, Task> _clearRecentHistoryAsync;
    private readonly Action<Action> _dispatchToUi;
    private readonly Func<PluginManager?> _plugins;
    private readonly Func<ArchiveTransferRequest, TransferOperationViewModel?> _enqueueArchiveTransfer;

    public FileOperationDialogService(
        Func<ExplorerWorkspace?> workspace,
        Func<XamlRoot> xamlRoot,
        Func<nint> ownerHwnd,
        Func<FileRow?> selectedItem,
        Func<FileRow[]> selectedEntries,
        Func<string[]?> selectedPaths,
        Func<string, CancellationTokenSource> beginUtilityOperation,
        Action<CancellationTokenSource> finishUtilityOperation,
        Func<CancellationTokenSource> beginArchiveOperation,
        Action<CancellationTokenSource> finishArchiveOperation,
        Func<string?, Task<string?>> pickFolderAsync,
        Func<string?, Task<string?>> pickFileAsync,
        Func<string, Func<Task>, Task> runUiActionAsync,
        Action<string, string, InfoBarSeverity> showMessage,
        Action<FileRow> queuePreview,
        Func<FileEntry, FileRow> toFileRow,
        Action refreshView,
        Action<string?> applyTheme,
        Action applyKeyboardShortcuts,
        Action applyCommandSurfaceLayout,
        Func<CancellationToken, Task> clearRecentHistoryAsync,
        Action<Action> dispatchToUi,
        Func<PluginManager?> plugins,
        Func<ArchiveTransferRequest, TransferOperationViewModel?> enqueueArchiveTransfer)
    {
        _workspace = workspace;
        _xamlRoot = xamlRoot;
        _ownerHwnd = ownerHwnd;
        _selectedItem = selectedItem;
        _selectedEntries = selectedEntries;
        _selectedPaths = selectedPaths;
        _beginUtilityOperation = beginUtilityOperation;
        _finishUtilityOperation = finishUtilityOperation;
        _beginArchiveOperation = beginArchiveOperation;
        _finishArchiveOperation = finishArchiveOperation;
        _pickFolderAsync = pickFolderAsync;
        _pickFileAsync = pickFileAsync;
        _runUiActionAsync = runUiActionAsync;
        _showMessage = showMessage;
        _queuePreview = queuePreview;
        _toFileRow = toFileRow;
        _refreshView = refreshView;
        _applyTheme = applyTheme;
        _applyKeyboardShortcuts = applyKeyboardShortcuts;
        _applyCommandSurfaceLayout = applyCommandSurfaceLayout;
        _clearRecentHistoryAsync = clearRecentHistoryAsync;
        _dispatchToUi = dispatchToUi;
        _plugins = plugins;
        _enqueueArchiveTransfer = enqueueArchiveTransfer;
    }

    public Task PromptAndCreateFileAsync(PaneId pane)
        => PromptForNameAndInvokeAsync(
            pane,
            "Blank File",
            "File name",
            NewItemTemplate.EmptyFile,
            static (workspace, name, cancellationToken) => workspace.CreateFileInCurrentPaneAsync(name, cancellationToken));

    public async Task CreateNewItemFromTemplateAsync(PaneId pane, NewItemTemplate template)
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        string? createdPath = null;
        var utilityCts = _beginUtilityOperation("CreateNewItemFromTemplateAsync");
        try
        {
            workspace.ActivatePane(pane);
            createdPath = await workspace.CreateNewItemInCurrentPaneAsync(template, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _showMessage("New", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }

        if (createdPath is not null && ReferenceEquals(_workspace(), workspace))
        {
            await PromptRenameCreatedItemAsync(workspace, createdPath, template);
        }
    }

    /// <summary>
    /// The Create link dialog: kind, target (typed or browsed), name and folder, and for a symbolic link whether its
    /// target is written relative or absolute. The kind's rules show under the fields, and Create stays off with the
    /// reason while a rule is not met. A link the file service refuses opens the dialog again with its reason.
    /// </summary>
    public async Task PromptAndCreateLinkAsync(PaneId pane, string? initialTarget = null)
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        (string Kind, string Label)[] kinds = [("hard", "Hard link"), ("symbolic", "Symbolic link"), ("junction", "Junction")];
        var kindBox = new ComboBox { Header = "Kind", ItemsSource = kinds.Select(kind => kind.Label).ToList(), SelectedIndex = 1, MinWidth = 200 };
        var targetBox = new TextBox { Header = "Target", PlaceholderText = "Path to a file or folder" };
        var nameBox = new TextBox { Header = "Name", PlaceholderText = "Link name" };
        var folderBox = new TextBox { Header = "Folder", Text = workspace.Pane(pane).Path };
        var relativeBox = new RadioButtons { Header = "Target written as", SelectedIndex = 0 };
        relativeBox.Items.Add("Relative to the link's folder");
        relativeBox.Items.Add("Absolute");
        var rules = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        var whyNot = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (Application.Current.Resources.TryGetValue("SfDecorationDeletedBrush", out var warning) && warning is Brush warningBrush)
        {
            whyNot.Foreground = warningBrush;
        }

        var dialog = new ContentDialog
        {
            Title = "Create link",
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };

        // TextChanged and SelectionChanged come after the change, so what was suggested is compared, not a flag.
        var autoName = true;
        var suggestedName = "";
        var relativeChosen = false;
        var suggestedRelative = 0;
        string? refusal = null;
        string KindNow() => kinds[Math.Clamp(kindBox.SelectedIndex, 0, kinds.Length - 1)].Kind;

        var selected = _selectedItem();
        string? checking = null;
        var cached = TargetKind.Unknown;
        var ticket = 0;
        dialog.Closed += (_, _) => { ticket++; checking = null; };
        TargetKind LookAt(string path)
        {
            // A share, or a drive that is a share, is not looked at: the file service decides there.
            if (path.StartsWith(@"\\", StringComparison.Ordinal)
                || !System.IO.Path.IsPathFullyQualified(path)
                || workspace.DrivesController.FindDriveForPath(path) is { } drive && DrivePresentation.IsNetwork(drive))
            {
                return TargetKind.Unknown;
            }

            if (selected is not null && PathRules.SameListedPath(selected.Path, path))
                return selected.IsDir ? TargetKind.Folder : TargetKind.File;
            if (path == checking) return cached;
            checking = path;
            cached = TargetKind.Unknown;
            _ = CheckAsync(path, ++ticket);
            return cached;
        }

        async Task CheckAsync(string path, int expected)
        {
            // Do not probe every intermediate keystroke or wait on a volume on the XAML thread.
            await Task.Delay(150);
            if (ticket != expected || _workspace() != workspace) return;
            TargetKind result;
            try
            {
                var attributes = await PathProbe.Shared.ReadAsync(path, () => System.IO.File.GetAttributes(path), TimeSpan.FromSeconds(2));
                result = attributes.HasFlag(FileAttributes.Directory) ? TargetKind.Folder : TargetKind.File;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                result = TargetKind.Missing;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException
                or ArgumentException or NotSupportedException)
            {
                result = TargetKind.Unknown;
            }
            if (ticket != expected || _workspace() != workspace) return;
            cached = result;
            Refresh();
        }

        LinkDialogCheck Current() => LinkDialogRules.Check(
            new LinkDialogState(KindNow(), targetBox.Text, nameBox.Text, folderBox.Text, relativeBox.SelectedIndex == 0),
            LookAt,
            workspace.DrivesController.FindDriveForPath);

        void Refresh()
        {
            relativeBox.Visibility = KindNow() == "symbolic" ? Visibility.Visible : Visibility.Collapsed;
            if (!relativeChosen)
            {
                suggestedRelative = LinkDialogRules.RelativeByDefault(folderBox.Text.Trim(), targetBox.Text.Trim()) ? 0 : 1;
                relativeBox.SelectedIndex = suggestedRelative;
            }

            var check = Current();
            rules.Text = check.Rules;
            whyNot.Text = refusal ?? check.WhyNot ?? "";
            whyNot.Visibility = whyNot.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = check.CanCreate;
        }

        void ApplyTarget(string? picked)
        {
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            targetBox.Text = picked;
        }

        targetBox.TextChanged += (_, _) =>
        {
            refusal = null;
            if (autoName)
            {
                suggestedName = PathRules.Basename(targetBox.Text.Trim().TrimEnd('\\', '/'));
                nameBox.Text = suggestedName;
            }

            Refresh();
        };
        nameBox.TextChanged += (_, _) =>
        {
            autoName = nameBox.Text == suggestedName;
            refusal = null;
            Refresh();
        };
        folderBox.TextChanged += (_, _) => { refusal = null; Refresh(); };
        kindBox.SelectionChanged += (_, _) => { refusal = null; Refresh(); };
        relativeBox.SelectionChanged += (_, _) =>
        {
            relativeChosen |= relativeBox.SelectedIndex != suggestedRelative;
            refusal = null;
            Refresh();
        };

        if (!string.IsNullOrWhiteSpace(initialTarget))
        {
            kindBox.SelectedIndex = LookAt(initialTarget) == TargetKind.Folder ? 2 : LookAt(initialTarget) == TargetKind.File ? 0 : 1;
            ApplyTarget(initialTarget);
        }

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(kindBox);
        panel.Children.Add(targetBox);
        panel.Children.Add(ButtonRow(
            ("Browse file", (_, _) => _ = PickAsync(_pickFileAsync, targetBox.Text, ApplyTarget)),
            ("Browse folder", (_, _) => _ = PickAsync(_pickFolderAsync, targetBox.Text, ApplyTarget))));
        panel.Children.Add(nameBox);
        panel.Children.Add(folderBox);
        panel.Children.Add(ButtonRow(("Browse folder", (_, _) => _ = PickAsync(_pickFolderAsync, folderBox.Text, picked => folderBox.Text = picked ?? folderBox.Text))));
        panel.Children.Add(relativeBox);
        panel.Children.Add(rules);
        panel.Children.Add(whyNot);
        dialog.Content = new ScrollViewer { Content = panel };
        Refresh();

        while (true)
        {
            var result = await DialogHost.ShowAsync(dialog);
            if (result != ContentDialogResult.Primary || !ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            var check = Current();
            if (!check.CanCreate)
            {
                continue;
            }

            var utilityCts = _beginUtilityOperation("PromptAndCreateLinkAsync");
            try
            {
                var outcome = await workspace.CreateLinksAsync(
                    pane,
                    [new LinkRequest(KindNow(), check.TargetToSend, check.LinkPath)],
                    utilityCts.Token);
                if (outcome.Made.Count > 0)
                {
                    return;
                }

                // Stage 3 brings the admin prompt here for a symbolic link that needs it; until then the reason says
                // how to turn on Developer Mode.
                refusal = outcome.NotMade.FirstOrDefault()?.Message ?? "The link was not made.";
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                refusal = exception.Message;
            }
            finally
            {
                _finishUtilityOperation(utilityCts);
            }

            Refresh();
        }
    }

    private static async Task PickAsync(Func<string?, Task<string?>> pick, string start, Action<string?> apply)
    {
        var picked = await pick(start.Trim());
        if (!string.IsNullOrWhiteSpace(picked))
        {
            apply(picked);
        }
    }

    public async Task PromptAndCreateShortcutAsync(PaneId pane, string? initialTarget = null)
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        var suggestedName = workspace.SuggestedNameForNewItem(NewItemTemplate.Shortcut, pane);
        var nameBox = new TextBox
        {
            Header = "Name",
            Text = suggestedName,
            PlaceholderText = "Shortcut name",
        };
        nameBox.Select(0, NewItemTemplate.RenameSelectionLength(suggestedName, isDirectory: false));

        var targetBox = new TextBox
        {
            Header = "Target",
            PlaceholderText = "Path to a file or folder",
        };
        var argumentsBox = new TextBox
        {
            Header = "Arguments",
            PlaceholderText = "Optional",
        };
        var workingDirectoryBox = new TextBox
        {
            Header = "Start in",
            PlaceholderText = "Optional folder",
        };
        var iconBox = new TextBox
        {
            Header = "Icon",
            PlaceholderText = "Optional file",
        };

        var autoName = true;
        var updatingName = false;
        nameBox.TextChanged += (_, _) =>
        {
            if (!updatingName)
            {
                autoName = false;
            }
        };

        async Task PickTargetFileAsync()
        {
            var picked = await _pickFileAsync(targetBox.Text.Trim());
            ApplyPickedTarget(picked);
        }

        async Task PickTargetFolderAsync()
        {
            var picked = await _pickFolderAsync(targetBox.Text.Trim());
            ApplyPickedTarget(picked);
        }

        async Task PickWorkingDirectoryAsync()
        {
            var picked = await _pickFolderAsync(workingDirectoryBox.Text.Trim());
            if (!string.IsNullOrWhiteSpace(picked))
            {
                workingDirectoryBox.Text = picked;
            }
        }

        async Task PickIconAsync()
        {
            var picked = await _pickFileAsync(iconBox.Text.Trim());
            if (!string.IsNullOrWhiteSpace(picked))
            {
                iconBox.Text = picked;
            }
        }

        void ApplyPickedTarget(string? picked)
        {
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            targetBox.Text = picked;
            if (autoName || string.IsNullOrWhiteSpace(nameBox.Text))
            {
                var nextName = workspace.SuggestedShortcutNameForTarget(picked, pane);
                updatingName = true;
                nameBox.Text = nextName;
                nameBox.Select(0, NewItemTemplate.RenameSelectionLength(nextName, isDirectory: false));
                updatingName = false;
                autoName = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(initialTarget))
        {
            ApplyPickedTarget(initialTarget);
        }

        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(nameBox);
        panel.Children.Add(targetBox);
        panel.Children.Add(ButtonRow(
            ("Browse file", (_, _) => _ = PickTargetFileAsync()),
            ("Browse folder", (_, _) => _ = PickTargetFolderAsync())));
        panel.Children.Add(argumentsBox);
        panel.Children.Add(workingDirectoryBox);
        panel.Children.Add(ButtonRow(("Browse folder", (_, _) => _ = PickWorkingDirectoryAsync())));
        panel.Children.Add(iconBox);
        panel.Children.Add(ButtonRow(("Browse icon", (_, _) => _ = PickIconAsync())));

        var dialog = new ContentDialog
        {
            Title = "Create Shortcut",
            Content = panel,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };

        var result = await DialogHost.ShowAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var name = nameBox.Text.Trim();
        var targetPath = targetBox.Text.Trim();
        if (name.Length == 0 || targetPath.Length == 0)
        {
            _showMessage("Shortcut", "Shortcut name and target are required.", InfoBarSeverity.Warning);
            return;
        }

        if (!ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var utilityCts = _beginUtilityOperation("PromptAndCreateShortcutAsync");
        try
        {
            workspace.ActivatePane(pane);
            await workspace.CreateShortcutInCurrentPaneAsync(
                name,
                targetPath,
                TrimToNull(argumentsBox.Text),
                TrimToNull(workingDirectoryBox.Text),
                TrimToNull(iconBox.Text),
                utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _showMessage("Shortcut", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    private async Task PromptForNameAndInvokeAsync(
        PaneId pane,
        string title,
        string placeholderText,
        NewItemTemplate template,
        Func<ExplorerWorkspace, string, CancellationToken, Task<string>> invokeAsync)
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        var suggestedName = workspace.SuggestedNameForNewItem(template, pane);
        var textBox = new TextBox { Text = suggestedName, PlaceholderText = placeholderText };
        textBox.Select(0, NewItemTemplate.RenameSelectionLength(suggestedName, template.IsDirectory));

        var dialog = new ContentDialog
        {
            Title = title,
            Content = textBox,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };

        var result = await DialogHost.ShowAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Content is not TextBox tb)
        {
            return;
        }

        var name = tb.Text.Trim();
        if (name.Length == 0)
        {
            return;
        }

        if (!ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var utilityCts = _beginUtilityOperation("PromptForNameAndInvokeAsync");
        try
        {
            workspace.ActivatePane(pane);
            await invokeAsync(workspace, name, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _showMessage(title, exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    private async Task PromptRenameCreatedItemAsync(
        ExplorerWorkspace workspace,
        string path,
        NewItemTemplate template)
    {
        var currentName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(currentName))
        {
            return;
        }

        var tb = new TextBox { Text = currentName };
        tb.Select(0, NewItemTemplate.RenameSelectionLength(currentName, template.IsDirectory));

        var dialog = new ContentDialog
        {
            Title = template.IsDirectory ? "Name Folder" : "Name File",
            Content = tb,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Keep Name",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };

        var result = await DialogHost.ShowAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var newName = tb.Text.Trim();
        if (newName.Length == 0 || string.Equals(newName, currentName, StringComparison.Ordinal))
        {
            return;
        }

        if (!ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var utilityCts = _beginUtilityOperation("PromptRenameCreatedItemAsync");
        try
        {
            await workspace.RenameSelectedAsync(path, newName, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _showMessage("Rename", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    public async Task PromptAndRenameAsync()
    {
        var workspace = _workspace();
        if (workspace is null || _selectedItem() is not { } row)
        {
            return;
        }

        var tb = new TextBox { Text = row.Name };
        tb.SelectAll();

        var dialog = new ContentDialog
        {
            Title = "Rename",
            Content = tb,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };

        var result = await DialogHost.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(tb.Text) && tb.Text.Trim() != row.Name)
        {
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            var utilityCts = _beginUtilityOperation("PromptAndRenameAsync");
            try
            {
                await workspace.RenameSelectedAsync(row.Path, tb.Text.Trim(), utilityCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _showMessage("Rename", exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                _finishUtilityOperation(utilityCts);
            }
        }
    }

    public async Task TrashSelectedAsync()
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        var paths = _selectedPaths();
        if (paths is null || paths.Length == 0)
        {
            return;
        }

        if (PathRules.IsRecycleBinPath(workspace.Active.Path))
        {
            await DeleteSelectedAsync();
            return;
        }

        // Search and collections can span folders. Check every selected parent off the UI thread.
        var selection = await Task.Run(() => ArchivePaths.ClassifySelection(paths));
        if (!ReferenceEquals(_workspace(), workspace)) return;
        if (selection == ArchiveSelection.Mixed)
        {
            _showMessage("Separate the selection",
                "Select files inside archives separately from ordinary files. Removing archive entries is permanent. Nothing was changed.",
                InfoBarSeverity.Warning);
            return;
        }
        if (selection == ArchiveSelection.Members)
        {
            await DeleteArchiveMembersAsync(workspace, paths);
            return;
        }

        if (workspace.Settings.ConfirmDelete && !await ConfirmRecycleAsync(paths))
        {
            return;
        }

        if (!ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var utilityCts = _beginUtilityOperation("TrashSelectedAsync");
        try
        {
            await workspace.TrashSelectedAsync(paths, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (exception is IpcException ipcException && FileOperationService.IsTrashUnavailable(ipcException))
            {
                await PromptPermanentDeleteAfterTrashUnavailableAsync(paths, workspace, ipcException, utilityCts.Token);
                return;
            }

            _showMessage("Trash", exception.Message, InfoBarSeverity.Error);
            if (ReferenceEquals(_workspace(), workspace) && exception is IpcException batch)
                await FileActionResultsDialog.ReviewAsync(_xamlRoot(), FileActionKind.Recycle, batch.PathOutcomes);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    /// <summary>
    /// Deletes the selected items from the archive they are in, after a question that says what happens: they do
    /// not go to the Recycle Bin, and it cannot be undone. Always asked, with Cancel as the default.
    /// </summary>
    private async Task DeleteArchiveMembersAsync(ExplorerWorkspace workspace, string[] paths)
    {
        var what = paths.Length == 1 ? $"\"{PathRules.Basename(paths[0])}\"" : $"{paths.Length:N0} items";
        var dialog = new ContentDialog
        {
            Title = "Delete from the archive",
            Content = $"Delete {what} from the archive? Files in an archive do not go to the Recycle Bin: this cannot be undone.",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _xamlRoot(),
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || !ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var utilityCts = _beginUtilityOperation("DeleteArchiveMembersAsync");
        try
        {
            // Only this explicit command may rewrite the archive. Neither recycle command can do it.
            await workspace.DeleteArchiveMembersAsync(paths, utilityCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _showMessage("Delete", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    public async Task DeleteSelectedAsync()
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        var paths = _selectedPaths();
        if (paths is null || paths.Length == 0)
        {
            return;
        }

        var itemText = FormatItemCount(paths.Length);
        var content = paths.Length == 1
            ? $"Permanently delete this item? This cannot be undone.{Environment.NewLine}{paths[0]}"
            : $"Permanently delete {itemText}? This cannot be undone.";

        var dialog = new ContentDialog
        {
            Title = "Delete Permanently",
            Content = content,
            PrimaryButtonText = "Delete Permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _xamlRoot(),
        };

        var result = await DialogHost.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            var utilityCts = _beginUtilityOperation("DeleteSelectedAsync");
            try
            {
                await workspace.DeleteEachAsync(paths, utilityCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _showMessage("Delete", exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                _finishUtilityOperation(utilityCts);
            }
        }
    }

#if DEBUG
    /// <summary>The open Settings window, for the UI smoke.</summary>
    internal SettingsWindow? OpenSettingsWindow => _settingsWindow is { IsClosed: false } open ? open : null;
#endif

    internal Func<FileOperationService, Task>? ReloadSavedCommands { get; set; }
    private KeyboardShortcutAssignment[] _workflowKeys = [];

    internal void SetWorkflowKeys(IReadOnlyList<Workflow> recipes)
    {
        _workflowKeys = Workflow.ShortcutEntries(recipes);
        if (_settingsWindow is { IsClosed: false } editor) editor.SetWorkflowKeys(_workflowKeys);
    }

    public void CloseSettingsWindow()
    {
        if (_settingsWindow is { IsClosed: false } open)
        {
            open.Close();
        }

        _settingsWindow = null;
    }

    public async Task ShowSettingsAsync(string? initialCategory = null)
    {
        var workspace = _workspace();
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        if (_settingsWindow is { IsClosed: false } open)
        {
            open.Activate();
            return;
        }

        var settingsWindow = new SettingsWindow(initialCategory)
        {
            OwnerHwnd = _ownerHwnd(),
        };
        _settingsWindow = settingsWindow;
        settingsWindow.SetWorkflowKeys(_workflowKeys);

        var utilityCts = _beginUtilityOperation("ShowSettingsAsync");
        settingsWindow.ClearRecentHistoryAction = () => _clearRecentHistoryAsync(utilityCts.Token);
        settingsWindow.StartedWithoutPlugins = StartedWithoutPlugins;
        settingsWindow.RestartWithoutPluginsAction = RestartWithoutPlugins;
        settingsWindow.UnfinishedTransfers = UnfinishedTransfers;
        settingsWindow.ManageMemory = ManageMemory;
        settingsWindow.ManageIndex = ManageIndex;
        settingsWindow.PluginContextMenus = PluginContextMenus?.Invoke() ?? [];
        settingsWindow.SaveBeforeUpdateAction = SaveBeforeUpdate;
        settingsWindow.UpdateInstallStartedAction = UpdateInstallStarted;
        settingsWindow.CurrentSettings = () => _workspace()?.Settings;
        settingsWindow.ExportSettingsAction = async () =>
        {
            var (current, ops) = WorkspaceForSettingsFile();
            return await current.ExportSettingsAsync(await ops.GetAppVersionAsync(CancellationToken.None), CancellationToken.None);
        };
        settingsWindow.ReviewSettingsAction = json => WorkspaceForSettingsFile().Item1.ReviewSettingsImportAsync(json);
        settingsWindow.ImportSettingsAction = async (review, selectedKeys) =>
        {
            var (current, ops) = WorkspaceForSettingsFile();
            var listedWith = current.Settings.FileListKey;
            var result = await current.ApplyReviewedSettingsAsync(review, selectedKeys, await ops.GetAppVersionAsync(CancellationToken.None), CancellationToken.None);
            if (result.Applied > 0)
            {
                ApplyChangedSettings(current, listedWith);
                if (ReloadSavedCommands != null) await ReloadSavedCommands(ops);
            }

            return result;
        };
        settingsWindow.ReviewUndoAction = () => WorkspaceForSettingsFile().Item1.ReviewSettingsUndoAsync();
        settingsWindow.UndoImportAction = async (review, selected) =>
        {
            var (current, ops) = WorkspaceForSettingsFile();
            var listedWith = current.Settings.FileListKey;
            var remaining = await current.RestoreSettingsAsync(review, selected);
            if (selected.Length > 0)
            {
                ApplyChangedSettings(current, listedWith);
                if (ReloadSavedCommands != null) await ReloadSavedCommands(ops);
            }

            return remaining;
        };
        try
        {
            try
            {
                await settingsWindow.LoadSettingsAsync(fileOps, workspace.Settings, _plugins(), utilityCts.Token);
            }
            catch (OperationCanceledException)
            {
                CloseUnshown(settingsWindow);
                return;
            }
            catch (Exception exception)
            {
                CloseUnshown(settingsWindow);
                _showMessage("Settings", exception.Message, InfoBarSeverity.Error);
                return;
            }

            if (!ReferenceEquals(_workspace(), workspace) || utilityCts.IsCancellationRequested)
            {
                CloseUnshown(settingsWindow);
                return;
            }

            if (await settingsWindow.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            // What the user saved goes to the workspace there is now. A reconnect while Settings was open cancels
            // the operation that opened it and can replace the workspace; the Save was dropped without a word.
            var current = _workspace();
            if (current is null)
            {
                _showMessage(
                    "Settings",
                    "The settings were not saved: SumaFile is reconnecting to its file service. Open Settings again in a moment.",
                    InfoBarSeverity.Warning);
                return;
            }

            try
            {
                var listedWith = current.Settings.FileListKey;
                settingsWindow.ApplyTo(current.Settings);
                current.ApplyUiSettings(current.Settings, applyViewDefaultsToPanes: false);
                ApplyChangedSettings(current, listedWith);
                await current.SaveUiSettingsAsync(CancellationToken.None);
                // The transfer defaults and the log detail, which are not among the app's own UI settings.
                if (current.FileOps is { } ops)
                {
                    await settingsWindow.SaveOwnSettingsAsync(ops, CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _showMessage("Settings", $"Settings were applied but could not be saved: {exception.Message}", InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _finishUtilityOperation(utilityCts);
        }
    }

    /// <summary>
    /// Closes a Settings window that was never shown (its settings could not be loaded) and forgets it. Left as it
    /// was, every later click on Settings only activated that window.
    /// </summary>
    private void CloseUnshown(SettingsWindow settingsWindow)
    {
        if (ReferenceEquals(_settingsWindow, settingsWindow))
        {
            _settingsWindow = null;
        }

        try
        {
            settingsWindow.Close();
        }
        catch (Exception)
        {
            // Already closing.
        }
    }

    public async Task ViewSelectedArchiveAsync()
    {
        await InspectSelectionAsync(showViewer: true);
    }

    public async Task ExtractSelectedArchiveAsync()
    {
        await InspectSelectionAsync(showViewer: false);
    }

    private async Task InspectSelectionAsync(bool showViewer)
    {
        var workspace = _workspace();
        if (workspace?.FileOps is not { } operations) return;
        if (_selectedEntries() is not [var entry] || !ArchivePaths.IsArchiveFile(entry.Path))
        {
            _showMessage("Inspect archive", "Select one archive to inspect its contents.", InfoBarSeverity.Informational);
            return;
        }

        var pane = workspace.ActivePane;
        var folder = workspace.Active.Path;
        try
        {
            var review = await DialogHost.RunWithProgressAsync(
                _xamlRoot(), "Read archive", $"Reading {entry.Name}…",
                (_, token) => ArchiveReview.LoadAsync(operations, entry.Path, token));
            if (!ReferenceEquals(workspace, _workspace())) return;
            if (showViewer || review.NeedsReview)
            {
                var dialog = new ArchiveViewerDialog(_xamlRoot(), review);
                var choice = await DialogHost.ShowAsync(dialog);
                if (!ReferenceEquals(workspace, _workspace())) return;
                if (choice == ContentDialogResult.Secondary)
                {
                    await workspace.OpenNewTabAsync(pane, entry.Path);
                    return;
                }
                if (choice != ContentDialogResult.Primary || !review.CanExtract) return;
            }

            await ShowExtractDialogAsync(review, folder);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _showMessage("Inspect archive", exception.Message, InfoBarSeverity.Error);
        }
    }

    public async Task CreateArchiveAsync()
    {
        var workspace = _workspace();
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        var selected = _selectedEntries();
        if (selected.Length == 0)
        {
            return;
        }

        var dialog = new CreateArchiveDialog { XamlRoot = _xamlRoot() };
        try
        {
            var capabilities = await fileOps.GetArchiveCapabilitiesAsync().ConfigureAwait(true);
            dialog.SetArchiveFormats(capabilities.Formats);
        }
        catch
        {
            // Fall back to the built-in creatable formats; the backend still validates requests.
        }
        dialog.SelectedPaths = selected.Select(entry => entry.Path).ToArray();
        dialog.SelectedNames = selected.Select(entry => entry.Name).ToArray();
        dialog.TargetDirectory = workspace.Active.Path;
        var result = await DialogHost.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            var archivePath = Path.Combine(dialog.TargetDirectory, dialog.ArchiveName);
            var paths = dialog.SelectedPaths;
            var format = dialog.ArchiveFormat;
            var compression = dialog.CompressionPreset;
            var row = _enqueueArchiveTransfer(new ArchiveTransferRequest(
                $"Creating {Path.GetFileName(archivePath)}",
                archivePath,
                (progress, operationStarted, token) => fileOps.CreateArchiveTrackedAsync(
                    paths, archivePath, format, progress, operationStarted, token, compression),
                [dialog.TargetDirectory, archivePath]));
            if (row is not null) return;

            var archiveCts = _beginArchiveOperation();
            try
            {
                await DialogHost.RunWithProgressAsync(
                    _xamlRoot(),
                    "Create archive",
                    $"Creating {dialog.ArchiveName}…",
                    (_, token) => fileOps.CreateArchiveTrackedAsync(
                        paths, archivePath, format, new Progress<ProgressUpdate>(), null, token, compression),
                    archiveCts.Token);
                if (ReferenceEquals(_workspace(), workspace) && !archiveCts.IsCancellationRequested)
                {
                    await workspace.RefreshAffectedPanesAsync([dialog.TargetDirectory, archivePath], archiveCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _showMessage("Create archive", exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                _finishArchiveOperation(archiveCts);
            }
        }
    }

    public async Task ShowDuplicateCheckerAsync(string? folder = null)
    {
        var workspace = _workspace();
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        var path = folder ?? workspace.Active.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var isNetwork = workspace.Active.PathIsNetwork;
        var options = DuplicateCheckerOptions.Parse(await ReadSettingAsync(fileOps, DuplicateCheckerOptions.SettingKey), isNetwork);
        var dialog = new DuplicateCheckerDialog { PickFolderAsync = _pickFolderAsync };
        dialog.ConfigureForPath(path, isNetwork, options);
        dialog.PreviewRequested += (_, filePath) =>
        {
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            _queuePreview(_toFileRow(new FileEntry
            {
                Name = Path.GetFileName(filePath),
                Path = filePath,
            }));
        };
        dialog.OpenRequested += async (_, filePath) =>
        {
            await _runUiActionAsync(
                "Open",
                () => ReferenceEquals(_workspace(), workspace)
                    ? fileOps.OpenFileAsync(filePath)
                    : Task.CompletedTask);
        };
        dialog.RevealRequested += async (_, filePath) =>
        {
            await _runUiActionAsync(
                "Reveal in folder",
                () => ReferenceEquals(_workspace(), workspace)
                    ? fileOps.RevealInFolderAsync(filePath)
                    : Task.CompletedTask);
        };

        try
        {
            await RunScanDialogAsync(
                workspace,
                fileOps,
                dialog,
                "Duplicate checker",
                (scanDialog, progress, token) => fileOps.DuplicateCheckAsync(
                    scanDialog.Folders.FirstOrDefault() ?? path,
                    scanDialog.ScanOptions,
                    progress: progress,
                    ct: token),
                (scanDialog, _, token) => scanDialog.RequestedAction is { } action && scanDialog.Results is { CanAct: true } results
                    ? ActOnDuplicatesAsync(action, results.ToVerify(checkContent: false), workspace, fileOps, token)
                    : Task.CompletedTask,
                exception =>
                {
                    if (exception is IpcException ipcException && FileOperationService.IsTrashUnavailable(ipcException))
                    {
                        _showMessage(
                            "Recycle Bin unavailable",
                            FileOperationService.TrashUnavailableMessage(ipcException),
                            InfoBarSeverity.Warning);
                    }
                    else
                    {
                        _showMessage("Duplicate checker", exception.Message, InfoBarSeverity.Error);
                    }
                });
        }
        finally
        {
            // The options, the protected folders and the window's size are kept for the next scan.
            try
            {
                await fileOps.SetSettingAsync(DuplicateCheckerOptions.SettingKey, dialog.CurrentOptions.ToJson());
            }
            catch (Exception exception) when (exception is IpcException or IOException or OperationCanceledException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>
    /// Moves the given paths into a folder with the transfer engine (conflicts asked as in any move). Set by the main
    /// window, which owns the Transfers window.
    /// </summary>
    public Func<string[], string, Task>? MoveToFolderAsync { get; set; }

    /// <summary>
    /// Makes the file lists follow the settings. Its argument is true when the order of names or the way sizes and
    /// dates are written changed: the folders on screen are then listed again.
    /// </summary>
    public Action<bool>? ApplyFileListChoices { get; set; }

    /// <summary>True when this SumaFile was started without plugins.</summary>
    public bool StartedWithoutPlugins { get; set; }

    /// <summary>Starts SumaFile again without plugins and closes this one.</summary>
    public Action? RestartWithoutPlugins { get; set; }

    /// <summary>The running and waiting transfers; Settings asks before an update stops them.</summary>
    public Func<XamlRoot, Task>? ManageMemory { get; set; }
    public Func<XamlRoot, Func<Task<string?>>, Task>? ManageIndex { get; set; }
    public Func<(int Active, int Queued)>? UnfinishedTransfers { get; set; }

    /// <summary>The plugins' right-click menu groups, for the Context menus page of Settings.</summary>
    public Func<IReadOnlyList<PluginContextMenuGroup>>? PluginContextMenus { get; set; }

    /// <summary>Saves the layout, the settings and the window placement before the update's setup ends the app.</summary>
    public Func<Task>? SaveBeforeUpdate { get; set; }

    /// <summary>The update's setup is running: transfers are to be stopped as on close, not cancelled.</summary>
    public Action? UpdateInstallStarted { get; set; }

    /// <summary>What follows every change of the settings the app runs with: a Save in Settings, an import, an undo.</summary>
    /// <param name="current">The workspace whose settings changed.</param>
    /// <param name="listedWith">Its <see cref="UiSettings.FileListKey"/> from before the change.</param>
    private void ApplyChangedSettings(ExplorerWorkspace current, string listedWith)
    {
        _applyTheme(current.Settings.Theme);
        _applyKeyboardShortcuts();
        _applyCommandSurfaceLayout();
        ApplyFileListChoices?.Invoke(!string.Equals(listedWith, current.Settings.FileListKey, StringComparison.Ordinal));
    }

    private (ExplorerWorkspace Workspace, FileOperationService FileOps) WorkspaceForSettingsFile() =>
        _workspace() is { FileOps: { } ops } current
            ? (current, ops)
            : throw new InvalidOperationException("SumaFile is reconnecting to its file service. Try again in a moment.");

    private static async Task<string?> ReadSettingAsync(ISettingsBackend settings, string key)
    {
        try
        {
            return await settings.GetSettingAsync(key);
        }
        catch (Exception exception) when (exception is IpcException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the duplicate checker's Apply asked for. Every group with a selection is first checked by the file service:
    /// the initial check screens by size and time. The service hashes every target and a keeper as it removes or
    /// links the files. Groups that fail are left as they are and named. The action is then taken
    /// on the others: the Recycle Bin, a move into a folder, a permanent delete, or hard links.
    /// </summary>
    private async Task ActOnDuplicatesAsync(
        string action,
        DuplicateGroupToCheck[] groups,
        ExplorerWorkspace workspace,
        FileOperationService fileOps,
        CancellationToken token)
    {
        if (groups.Length == 0 || action is not ("recycle" or "move" or "delete" or "hardlink"))
        {
            return;
        }

        var passed = await CheckDuplicatesAsync(groups, fileOps, token);
        if (passed.Count == 0 || !ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        // What an action goes by is checked a second time once the user has confirmed it: a file can change, or the
        // last kept copy go, while a folder picker or a dialog is open.
        async Task<string[]> StillAsScannedAsync()
        {
            var still = await CheckDuplicatesAsync(passed, fileOps, token);
            return ReferenceEquals(_workspace(), workspace)
                ? [.. still.SelectMany(group => group.ActOn).Select(file => file.Path)]
                : [];
        }

        async Task<int> RemoveConfirmedAsync(string[] confirmed, bool permanent)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return 0;
            }

            var selected = DuplicateResults.ConfirmedTargets(passed, confirmed);
            if (selected.Length == 0) return 0;
            var count = selected.Sum(group => group.ActOn.Count);
            var title = permanent ? "Delete duplicate files" : "Recycle duplicate files";
            try
            {
                return await DialogHost.RunWithProgressAsync(
                    _xamlRoot(), title,
                    $"Checking contents and attached data before removing {count:N0} files. Cancel stops further removals.",
                    (_, actionToken) => workspace.RemoveDuplicatesAsync(selected, permanent, actionToken),
                    token, showAfterMilliseconds: 180);
            }
            catch (DuplicateRemovalCancelledException stopped)
            {
                var verb = permanent ? "Deleted permanently" : "Recycled";
                var summary = $"Stopped. {verb} {stopped.Completed:N0} of {stopped.Requested:N0}.";
                if (!permanent && stopped.Completed > 0) summary += $" Undo is available for {stopped.Undoable:N0}.";
                if (stopped.Failure is { } reason) summary += " " + reason;
                _showMessage(title, summary, InfoBarSeverity.Warning);
                if (ReferenceEquals(_workspace(), workspace))
                    await FileActionResultsDialog.ReviewAsync(_xamlRoot(),
                        permanent ? FileActionKind.Delete : FileActionKind.Recycle, stopped.PathOutcomes);
                throw;
            }
            catch (DeleteStoppedException failed)
            {
                if (ReferenceEquals(_workspace(), workspace))
                    await FileActionResultsDialog.ReviewAsync(_xamlRoot(), FileActionKind.Delete, failed.PathOutcomes);
                throw;
            }
            catch (IpcException failed) when (!FileOperationService.IsTrashUnavailable(failed))
            {
                if (ReferenceEquals(_workspace(), workspace))
                    await FileActionResultsDialog.ReviewAsync(_xamlRoot(), FileActionKind.Recycle, failed.PathOutcomes);
                throw;
            }
        }

        switch (action)
        {
            case "move":
                // The transfer dialog takes paths, so do the content check before handing those paths over.
                foreach (var group in passed)
                {
                    foreach (var file in group.ActOn.Concat(group.Keep))
                    {
                        file.CheckContent = true;
                    }
                }

                if (MoveToFolderAsync is not null
                    && await _pickFolderAsync(null) is { Length: > 0 } destination
                    && await StillAsScannedAsync() is { Length: > 0 } toMove)
                {
                    await MoveToFolderAsync(toMove, destination);
                }

                return;
            case "delete":
                await DeleteDuplicatesPermanentlyAsync(
                    passed.Sum(group => group.ActOn.Count), StillAsScannedAsync, paths => RemoveConfirmedAsync(paths, true), workspace);
                return;
            case "hardlink":
                await ReplaceDuplicatesWithHardLinksAsync(passed, workspace, fileOps, token);
                return;
        }

        if (workspace.Settings.ConfirmDelete
            && !await ConfirmRecycleAsync([.. passed.SelectMany(group => group.ActOn).Select(file => file.Path)]))
        {
            return;
        }

        var trash = await StillAsScannedAsync();
        if (trash.Length == 0)
        {
            return;
        }

        try
        {
            // Through the workspace so the pane refreshes and the trash is undoable.
            await RemoveConfirmedAsync(trash, false);
        }
        catch (IpcException ipcException) when (FileOperationService.IsTrashUnavailable(ipcException))
        {
            await PromptPermanentDeleteAfterTrashUnavailableAsync(trash, workspace, ipcException, token,
                async () =>
                {
                    // While the second question was open the last keeper could have gone, or a previously
                    // refused group could have become eligible. Never extend the original confirmation.
                    var eligible = await StillAsScannedAsync();
                    return await RemoveConfirmedAsync(trash.Intersect(eligible, StringComparer.Ordinal).ToArray(), true);
                });
        }
    }

    /// <summary>
    /// Asks the file service whether each group is still as the scan found it, says so when some are not, and gives
    /// back the groups that are.
    /// </summary>
    private async Task<List<DuplicateGroupToCheck>> CheckDuplicatesAsync(
        IReadOnlyList<DuplicateGroupToCheck> groups,
        FileOperationService fileOps,
        CancellationToken token)
    {
        var checks = await DialogHost.RunWithProgressAsync(
            _xamlRoot(), "Check duplicate files", $"Checking {groups.Count:N0} groups against the scan…",
            async (_, actionToken) =>
            {
                var verified = await fileOps.DuplicateVerifyAsync([.. groups], actionToken);
                actionToken.ThrowIfCancellationRequested();
                return verified;
            }, token, showAfterMilliseconds: 180);
        var (passed, reasons) = DuplicateResults.Passing(groups, checks);
        if (reasons.Count > 0)
        {
            var groupsText = reasons.Count == 1 ? "One group was" : $"{reasons.Count} groups were";
            _showMessage(
                "Duplicate checker",
                $"{groupsText} left as they were, as the files are not as the scan found them: {reasons[0]}.",
                InfoBarSeverity.Warning);
        }

        return passed;
    }

    private async Task DeleteDuplicatesPermanentlyAsync(
        int count,
        Func<Task<string[]>> stillAsScanned,
        Func<string[], Task<int>> removeConfirmed,
        ExplorerWorkspace workspace)
    {
        var itemText = count == 1 ? "this copy" : $"these {count:N0} copies";
        var confirm = new ContentDialog
        {
            Title = "Delete permanently",
            Content = $"Delete {itemText} permanently? They do not go to the Recycle Bin, and this cannot be undone. One copy of each file stays.",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _xamlRoot(),
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || !ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        // Checked again now that the answer is in: nothing is deleted on the word of the check before the dialog.
        var paths = await stillAsScanned();
        if (paths.Length == 0)
        {
            return;
        }

        try
        {
            var deleted = await removeConfirmed(paths);
            _showMessage("Deleted permanently", $"Deleted {deleted:N0} copies.", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (DeleteStoppedException stopped)
        {
            _showMessage("Delete", $"{stopped.Deleted:N0} copies were deleted; then: {stopped.Message}", InfoBarSeverity.Error);
        }
        catch (Exception exception)
        {
            _showMessage("Delete", exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task ReplaceDuplicatesWithHardLinksAsync(
        IReadOnlyList<DuplicateGroupToCheck> groups,
        ExplorerWorkspace workspace,
        FileOperationService fileOps,
        CancellationToken token)
    {
        var count = groups.Sum(group => group.ActOn.Count);
        var confirm = new ContentDialog
        {
            Title = "Replace with hard links",
            Content = $"Replace {count:N0} copies with hard links to the retained file? All names will share its contents, permissions and timestamps. "
                + "Editing any name changes the same file. This cannot be undone. "
                + "Copies must be on the same NTFS drive. Files with different data streams or extended attributes are skipped.",
            PrimaryButtonText = "Replace",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _xamlRoot(),
        };
        if (await DialogHost.ShowAsync(confirm) != ContentDialogResult.Primary || !ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        var receipts = new List<PathOutcome>(count);
        async Task<int> LinkGroupsAsync(IProgress<string> progress, CancellationToken token)
        {
            var replaced = 0;
            string? stop = null;
            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                var paths = group.ActOn.Select(file => file.Path).ToArray();
                if (token.IsCancellationRequested || !ReferenceEquals(_workspace(), workspace)) stop ??= "cancelled";
                if (stop is not null)
                {
                    receipts.AddRange(paths.Select(path => new PathOutcome { Path = path, Error = stop }));
                    continue;
                }
                progress.Report($"Checking group {index + 1:N0} of {groups.Count:N0}. Replaced {replaced:N0} of {count:N0} copies.");
                try
                {
                    // Keep every receipt, including a refusal after earlier groups succeeded.
                    var outcomes = await fileOps.DuplicateHardLinkAsync(group, token);
                    var rows = FileActionResults.Match(paths,
                        [.. outcomes.Select(item => new PathOutcome { Path = item.Path, Error = item.Error })]);
                    replaced += rows.Count(item => item.Done);
                    receipts.AddRange(rows);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    stop = "cancelled";
                    receipts.AddRange(paths.Select(path => new PathOutcome { Path = path, Error = stop }));
                }
                catch (Exception error) when (error is IpcException or IOException)
                {
                    stop = "Not attempted because an earlier request failed.";
                    var reason = $"No confirmed result. Refresh before retrying. {error.Message}";
                    receipts.AddRange(paths.Select(path => new PathOutcome { Path = path, Error = reason }));
                }
            }
            return replaced;
        }

        var replaced = await DialogHost.RunWithProgressAsync(
            _xamlRoot(), "Replace with hard links", "Checking file contents and attached data…", LinkGroupsAsync,
            token, showAfterMilliseconds: 180);
        if (!ReferenceEquals(_workspace(), workspace)) return;
        var message = $"Replaced {replaced:N0} of {count:N0} copies with hard links.";
        if (replaced < count)
        {
            var failures = receipts.Where(item => !item.Done && item.Error != "cancelled").ToArray();
            message += failures.Length == 0 ? " Stopped." : " " + FileActionResults.SummarizeFailures(failures);
        }
        _showMessage("Replace with hard links", message, replaced == count ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        await workspace.RefreshAffectedPanesAsync([.. receipts.Select(item => item.Path)], CancellationToken.None);
        if (ReferenceEquals(_workspace(), workspace) && replaced < count)
            await FileActionResultsDialog.ReviewAsync(_xamlRoot(), FileActionKind.HardLink, receipts);
    }

    public async Task ShowDiskCleanupAsync()
    {
        var workspace = _workspace();
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        var path = workspace.Active.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var dialog = new DiskCleanupDialog { XamlRoot = _xamlRoot(), Directory = path };
        dialog.RevealRequested += async (_, filePath) =>
        {
            await _runUiActionAsync(
                "Reveal in folder",
                () => ReferenceEquals(_workspace(), workspace)
                    ? fileOps.RevealInFolderAsync(filePath)
                    : Task.CompletedTask);
        };
        await RunScanDialogAsync(
            workspace,
            fileOps,
            dialog,
            "Large files and duplicates",
            (scanDialog, progress, token) => fileOps.DiskCleanupAsync(
                path,
                scanDialog.ThresholdBytes,
                progress,
                token),
            async (scanDialog, result, token) =>
            {
                if (!scanDialog.TrashRequested || scanDialog.PathsToTrash is not [var selected])
                {
                    return;
                }

                var review = CleanupSelection.FromScan(result, selected);
                if (review.Duplicate is { } group)
                {
                    await ActOnDuplicatesAsync("recycle", [group], workspace, fileOps, token);
                    return;
                }

                string[] trash = [selected];
                if (workspace.Settings.ConfirmDelete && !await ConfirmRecycleAsync(trash))
                {
                    return;
                }

                async Task CheckLargeFileAsync()
                {
                    await Task.Run(review.RequireUnchangedLargeFile, token);
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_workspace(), workspace)) throw new OperationCanceledException(token);
                }

                try
                {
                    await CheckLargeFileAsync();
                    await workspace.RemoveCleanupFileAsync(review, permanent: false, token);
                }
                catch (IpcException ipcException) when (FileOperationService.IsTrashUnavailable(ipcException))
                {
                    await PromptPermanentDeleteAfterTrashUnavailableAsync(trash, workspace, ipcException, token,
                        async () =>
                        {
                            await CheckLargeFileAsync();
                            return await workspace.RemoveCleanupFileAsync(review, permanent: true, token);
                        });
                }
            });

        if (dialog.DuplicateFinderRequested && ReferenceEquals(_workspace(), workspace))
        {
            await ShowDuplicateCheckerAsync(path);
        }
    }

    public async Task SetColorLabelAsync()
    {
        var workspace = _workspace();
        if (workspace is null)
        {
            return;
        }

        var selected = _selectedEntries();
        if (selected.Length == 0)
        {
            return;
        }

        var paths = selected.Select(row => row.Path).ToArray();
        if (ArchivePaths.IsInsideArchivePath(workspace.Active.Path) || PathRules.IsRecycleBinPath(workspace.Active.Path))
        {
            _showMessage("Edit labels", "Select items outside archives and the Recycle Bin.", InfoBarSeverity.Informational);
            return;
        }
        var operation = _beginUtilityOperation(nameof(SetColorLabelAsync));
        try
        {
            var token = operation.Token;
            while (ReferenceEquals(_workspace(), workspace))
            {
                await workspace.RefreshLabelsAsync(token);
                var labels = workspace.FileTags;
                var selection = await Task.Run(() => new LabelSelection(paths, labels, token), token);
                if (!ReferenceEquals(_workspace(), workspace)) return;
                var dialog = new TagPickerDialog(_xamlRoot(), selection, workspace.AllTags, selected[0].Name);
                var result = await DialogHost.ShowAsync(dialog, token);
                if (!ReferenceEquals(_workspace(), workspace)) return;
                if (result == ContentDialogResult.Secondary)
                {
                    await DialogHost.ShowAsync(new LabelsDialog(_xamlRoot(), workspace), token);
                    continue;
                }
                if (result == ContentDialogResult.Primary)
                {
                    await workspace.ApplyLabelChangesAsync(dialog.Planned, token);
                    if (ReferenceEquals(_workspace(), workspace)) _refreshView();
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _showMessage("Edit labels", error.Message, InfoBarSeverity.Error); }
        finally { _finishUtilityOperation(operation); }
    }

    private async Task ShowExtractDialogAsync(ArchiveReview review, string folder)
    {
        var info = review.Info;
        var workspace = _workspace();
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null)
        {
            return;
        }

        var dialog = new ExtractArchiveDialog
        {
            XamlRoot = _xamlRoot(),
            BrowseFolderAsync = _pickFolderAsync,
        };
        dialog.ArchiveData = info;
        dialog.SetBaseDirectory(folder);
        var result = await DialogHost.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            if (!ReferenceEquals(_workspace(), workspace))
            {
                return;
            }

            var destination = dialog.Destination;
            if (string.IsNullOrWhiteSpace(destination) || !review.CanExtract) return;
            var row = _enqueueArchiveTransfer(new ArchiveTransferRequest(
                $"Extracting {Path.GetFileName(info.Path)}",
                destination,
                (progress, operationStarted, token) => review.ExtractAsync(
                    fileOps, destination, progress, operationStarted, token),
                [destination]));
            if (row is not null) return;

            var archiveCts = _beginArchiveOperation();
            try
            {
                await DialogHost.RunWithProgressAsync(
                    _xamlRoot(),
                    "Extract archive",
                    $"Extracting {Path.GetFileName(info.Path)} to {dialog.Destination}…",
                    (_, token) => review.ExtractAsync(fileOps, destination, new Progress<ProgressUpdate>(), null, token),
                    archiveCts.Token);
                if (ReferenceEquals(_workspace(), workspace) && !archiveCts.IsCancellationRequested)
                {
                    await workspace.RefreshAffectedPanesAsync([dialog.Destination], archiveCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _showMessage("Extract archive", exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                _finishArchiveOperation(archiveCts);
            }
        }
    }

    private async Task PromptPermanentDeleteAfterTrashUnavailableAsync(
        string[] paths,
        ExplorerWorkspace workspace,
        IpcException exception,
        CancellationToken cancellationToken,
        Func<Task<int>>? removeReviewed = null)
    {
        if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_workspace(), workspace)) return;
        var itemText = paths.Length == 1 ? "this item" : $"{paths.Length} items";
        var dialog = new ContentDialog
        {
            Title = "Recycle Bin unavailable",
            Content = $"{FileOperationService.TrashUnavailableMessage(exception)}{Environment.NewLine}{Environment.NewLine}Permanently delete {itemText} instead? This cannot be undone.",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _xamlRoot(),
        };

        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            _showMessage("Recycle Bin unavailable", "Nothing was permanently deleted.", InfoBarSeverity.Warning);
            return;
        }

        if (!ReferenceEquals(_workspace(), workspace))
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deleted = removeReviewed is null
                ? await workspace.DeleteEachAsync(paths, cancellationToken)
                : await removeReviewed();
            _showMessage("Deleted permanently", $"Deleted {deleted:N0} of {paths.Length:N0} items.",
                deleted == paths.Length ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException)
        {
        }
        catch (DeleteStoppedException stopped)
        {
            _showMessage("Delete", $"Deleted {stopped.Deleted:N0} of {paths.Length:N0} items. {stopped.Message}", InfoBarSeverity.Error);
        }
        catch (Exception deleteException)
        {
            _showMessage("Delete", deleteException.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// The one Recycle Bin confirmation (selection and Duplicate Finder): names the item, and
    /// Enter confirms because the move can be undone. Permanent delete keeps Cancel as default.
    /// </summary>
    private async Task<bool> ConfirmRecycleAsync(string[] paths)
    {
        var content = paths.Length == 1
            ? $"Move \"{PathRules.Basename(paths[0])}\" to the Recycle Bin?"
            : $"Move {paths.Length:N0} items to the Recycle Bin?";
        var dialog = new ContentDialog
        {
            Title = "Move to Recycle Bin",
            Content = content,
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _xamlRoot(),
        };
        return await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private static string FormatItemCount(int count) =>
        count == 1 ? "this item" : $"{count} items";

    private static StackPanel ButtonRow(params (string Text, RoutedEventHandler Click)[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        foreach (var (text, click) in buttons)
        {
            var button = new Button { Content = text };
            button.Click += click;
            row.Children.Add(button);
        }

        return row;
    }

    private static string? TrimToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    internal static bool IsScanCancellation(Exception error)
    {
        return error is OperationCanceledException
            || error is IpcException { Code: Protocol.ErrApplication, Message: "cancelled" or "canceled" };
    }
}
