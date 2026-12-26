using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    // In this window there is one writer. Do not bind the ordinary toolbar,
    // workflow scheduler, shell menus, drop handlers, preview or plugin host
    // and then try to keep every individual callback disabled.
    private const string EngineCommandUnavailable = "Use the toolbar to copy or move files from input to output.";
    private const string EngineFolderCommand = "copy-folder-contents";
    private const string EngineMoveCommand = "move-engine-files";
    private const string EngineMoveFolderCommand = "move-folder-contents";
    private readonly Dictionary<PaneId, IDisposable> _engineFolders = new();
    private readonly Dictionary<PaneId, TextBlock> _engineAddresses = new();
    private bool _engineNavigating;
    private bool _engineBrowserClosed;
    private bool _confirmingEngineClose;

    private void AttachEngineControls()
    {
        AppWindow.Closing += ConfirmEngineQueueClose;
        // Its resize callback would rebuild navigable ancestors and drop targets
        // even without the ordinary workspace refresh.
        _breadcrumbs.Close();
        TitleReleaseText.Text += " · Engine transfers";
        PrimaryToolbarPanel.Visibility = SidebarPanel.Visibility = SidebarDivider.Visibility =
            PreviewPanel.Visibility = PreviewRail.Visibility = PreviewDivider.Visibility =
            StatusCenterButton.Visibility = PreviewToggleButton.Visibility = Visibility.Collapsed;
        SidebarColumn.MinWidth = PreviewColumn.MinWidth = 0;
        SidebarColumn.Width = SidebarDividerColumn.Width = PreviewColumn.Width = PreviewDividerColumn.Width = new GridLength(0);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(10, 6, 10, 6) };
        foreach (var (id, label) in new[]
        {
            ("go-up", "Up"), ("refresh", "Refresh"), ("copy", "Copy"), ("paste", "Paste"),
            ("copy-to-pane", "Copy to other pane"), (EngineFolderCommand, "Copy folder contents"),
            (EngineMoveCommand, "Move to other pane"), (EngineMoveFolderCommand, "Move folder contents"),
            ("transfers", "Transfers")
        })
        {
            var button = new Button { Content = label, Style = ChromeStyle("SfGhostButtonStyle") };
            if (id is EngineFolderCommand or EngineMoveCommand or EngineMoveFolderCommand)
            {
                var help = id switch
                {
                    EngineMoveCommand => $"Review moving up to {ExplorerEngineRoute.SelectionLimit} files to the right pane. " +
                        "Each successful move removes that file from input. Existing files stay untouched.",
                    EngineMoveFolderCommand => $"Review moving up to {ExplorerEngineRoute.SelectionLimit} files, including hidden files, " +
                        "into matching folders that already exist in the right pane. Source folders stay in place.",
                    _ => "Copy files, including hidden files, into an existing folder of the same name in the right pane. " +
                        "All matching subfolders must already exist.",
                };
                ToolTipService.SetToolTip(button, help);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, help);
            }
            else ToolTipService.SetToolTip(button, WithShortcutSuffix(label, id));
            button.Click += (_, _) => _ = RunUiActionAsync(label, () => RunAppCommandAsync(id));
            actions.Children.Add(button);
        }
        ClassicMenuHost.Child = new ScrollViewer
        {
            Content = actions, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        AttachPaneActivationHandlers();
        foreach (var pane in new[] { PrimaryPane, SecondaryPane })
        {
            pane.EditPathButton.Visibility = Visibility.Collapsed;
            var address = new TextBlock();
            _engineAddresses.Add(pane.Pane, address);
            pane.BreadcrumbHost.Children.Add(address);
            pane.FileList.CanDragItems = pane.FileList.AllowDrop = false;
            pane.DetailsFileList.AllowDrop = false;
            pane.DetailsFileList.MarqueeList.CanDragItems = pane.DetailsFileList.MarqueeList.AllowDrop = false;
            pane.FileList.ContextFlyout = null;
            pane.DetailsViewportChanged += (_, _) => QueueViewportReport();
            pane.FileList.GotFocus += (_, _) => _workspace?.ActivatePane(pane.Pane);
            pane.DetailsFileList.GotFocus += (_, _) => _workspace?.ActivatePane(pane.Pane);
        }
        PrimaryPane.DetailsSelectionChanged += OnPrimaryDetailsSelectionChanged;
        SecondaryPane.DetailsSelectionChanged += OnSecondaryDetailsSelectionChanged;
        PrimaryPane.FileSelectionChanged += OnPrimarySelectionChanged;
        SecondaryPane.FileSelectionChanged += OnSecondarySelectionChanged;
        PrimaryPane.DetailsRowInvoked += OnPrimaryDetailsRowInvoked;
        SecondaryPane.DetailsRowInvoked += OnSecondaryDetailsRowInvoked;
        PrimaryPane.FileDoubleTapped += OnPrimaryFileDoubleTapped;
        SecondaryPane.FileDoubleTapped += OnSecondaryFileDoubleTapped;
    }

    private void ConfirmEngineQueueClose(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_confirmingEngineClose) { args.Cancel = true; return; }
        if (_transfer is not { QueuedCount: > 0 }) return;
        args.Cancel = true;
        _ = RunUiActionAsync("Close Explorer", async () =>
        {
            _confirmingEngineClose = true;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = "Close with transfers waiting?",
                    Content = "Transfers still waiting in Explorer when you close will be dropped. The engine continues transfers it has accepted.",
                    PrimaryButtonText = "Close Explorer",
                    CloseButtonText = "Keep open",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary) return;
                sender.Closing -= ConfirmEngineQueueClose;
                Close();
            }
            finally { _confirmingEngineClose = false; }
        });
    }

    private async Task StartEngineBrowserAsync(ExplorerEngineRoute engine)
    {
        var backend = _backend = CreateBrowserSession();
        await backend.StartAsync();
        if (_engineBrowserClosed) return;
        var client = backend.Client ?? throw new IOException("No browser service.");
        var fileOps = new FileOperationService(client, OperationJournal.CreateDefault());
        var layout = engine.InitialLayout;
        var workspace = new ExplorerWorkspace(backend, fileOps) { InitialWindowLayout = layout };
        foreach (var pane in new[] { PaneId.Primary, PaneId.Secondary })
        {
            var pin = await Task.Run(() => engine.HoldFolder(pane == PaneId.Primary ? engine.Input : engine.Output));
            if (_engineBrowserClosed) { pin.Dispose(); return; }
            _engineFolders.Add(pane, pin);
        }
        // Apply these two roots directly. Never restore a user layout, start
        // ordinary recovery, or fall back to the home folder on failure.
        await workspace.ApplyLayoutAsync(layout);
        if (_engineBrowserClosed) return;
        if (workspace.Primary.Path != engine.Input || workspace.Secondary.Path != engine.Output ||
            !workspace.DualPaneEnabled || workspace.Primary.OpenProblem is not null || workspace.Secondary.OpenProblem is not null)
            throw new IOException(workspace.Primary.OpenProblem?.Message ?? workspace.Secondary.OpenProblem?.Message ??
                "The engine folders could not be opened.");
        var transfers = new TransferManagerViewModel();
        await engine.RestoreActiveAsync(transfers, CancellationToken.None);
        if (_engineBrowserClosed) return;
        _workspace = workspace;
        _transfer = transfers;
        ColumnLayoutHost.Attach(workspace.PrimaryColumns, workspace.SecondaryColumns);
        workspace.Changed += OnWorkspaceChanged;
        SyncFromWorkspace();
        SetStatusText(transfers.Operations.Count == 0
            ? $"Select up to {ExplorerEngineRoute.SelectionLimit} files in input. Copy and Paste work only inside this window."
            : "Reconnected to the copy engine. Open Transfers to follow earlier work.");
    }

    private void ReleaseEngineFolders()
    {
        _engineBrowserClosed = true;
        foreach (var pin in _engineFolders.Values) pin.Dispose();
        _engineFolders.Clear();
    }

    private void SyncEnginePanes(ExplorerWorkspace workspace)
    {
        SyncRows(workspace);
        ApplyDualPaneLayout();
        ApplyFileListViewPresentation();
        ApplyColumnWidths();
        HighlightActivePane();
        foreach (var pane in new[] { PrimaryPane, SecondaryPane })
        {
            var state = workspace.Pane(pane.Pane);
            var address = _engineAddresses[pane.Pane];
            var root = pane.Pane == PaneId.Primary ? _engineRoute!.Input : _engineRoute!.Output;
            // Keep the meaningful path visible even with a long staging prefix.
            address.Text = LocalCopyScope.IsFolder(root, state.Path)
                ? Path.GetFileName(root) + state.Path[root.Length..] : state.Path;
            ToolTipService.SetToolTip(address, state.Path);
            SelectRow(pane.Pane, state.SelectedPath);
        }
        UpdateEmptyStates();
        UpdateSelectionStatus();
        QueueViewportReport();
    }

    private async Task NavigateEngineFolderAsync(PaneId pane, string path)
    {
        if (_engineRoute is not { } engine || _workspace is not { } workspace || _engineNavigating) return;
        var root = pane == PaneId.Primary ? engine.Input : engine.Output;
        if (!LocalCopyScope.IsFolder(root, path)) { SetStatusText(EngineCommandUnavailable); return; }
        _engineNavigating = true;
        IDisposable? pin = null;
        try
        {
            pin = await Task.Run(() => engine.HoldFolder(path));
            if (_engineBrowserClosed) return;
            await workspace.NavigatePaneAsync(pane, path, HistoryMode.ReplaceCurrent);
            if (_engineBrowserClosed) return;
            if (workspace.Pane(pane).Path == path)
            {
                _engineFolders[pane].Dispose();
                _engineFolders[pane] = pin;
                pin = null;
                if (workspace.Pane(pane).OpenProblem is { } problem) SetStatusText(problem.Message);
            }
            else SetStatusText(workspace.ErrorMessage ?? "The folder could not be opened.");
            SyncFromWorkspace();
        }
        finally
        {
            pin?.Dispose();
            _engineNavigating = false;
        }
    }

    // A failed listing can still carry the requested path. It must not
    // become a valid source or destination solely because its name matches.
    private bool EngineFoldersReady(ExplorerWorkspace workspace)
    {
        if (_engineBrowserClosed) return false;
        if (!_engineNavigating && workspace.Primary.HasCompleteSnapshot && workspace.Secondary.HasCompleteSnapshot)
            return true;
        SetStatusText("Wait for both folders to load or refresh the folder that failed.");
        return false;
    }

    private bool CanCopyEngineSelection(ExplorerWorkspace workspace, IReadOnlyList<FileRow> rows, bool folderContents = false)
    {
        if (!EngineFoldersReady(workspace)) return false;
        // SelectedRows can omit placeholders from a virtual listing. Never
        // copy just the loaded subset of the user's selection.
        var list = PrimaryDetailsFileList.Visibility == Visibility.Visible ? PrimaryDetailsFileList.MarqueeList : PrimaryFileList;
        var countAllowed = folderContents ? rows.Count == 1 : rows.Count is > 0 and <= ExplorerEngineRoute.SelectionLimit;
        if (workspace.ActivePane == PaneId.Primary && !_rangeLoads.ContainsKey(PaneId.Primary)
            && countAllowed && list.SelectedItems.Count == rows.Count
            && rows.All(row => row.IsDir == folderContents && !row.IsSymlink && !row.IsPending &&
                Path.GetDirectoryName(row.Path) == workspace.Primary.Path))
            return true;
        SetStatusText(folderContents
            ? "Select one folder in input. The right pane must contain a folder with the same name and matching subfolders."
            : $"Select up to {ExplorerEngineRoute.SelectionLimit} input files. For one folder, use Copy folder contents or Move folder contents.");
        return false;
    }

    // Do not delegate unknown, contributed or future commands to AppCommands.
    private async Task RunEngineCommandAsync(string id)
    {
        if (_engineRoute is not { } engine || _workspace is not { } workspace || _engineBrowserClosed) return;
        if (_engineNavigating) { SetStatusText("Wait for this folder to finish opening."); return; }
        var pane = workspace.ActivePane;
        switch (id)
        {
            case "open-folder": await OpenSelectedFile(pane); break;
            case "go-up":
                if (workspace.Active.Path != (pane == PaneId.Primary ? engine.Input : engine.Output) &&
                    Path.GetDirectoryName(workspace.Active.Path) is { } parent)
                    await NavigateEngineFolderAsync(pane, parent);
                break;
            case "switch-pane":
                workspace.SwitchActivePane();
                var view = workspace.ActivePane == PaneId.Primary ? PrimaryPane : SecondaryPane;
                (view.DetailsFileList.Visibility == Visibility.Visible ? view.DetailsFileList.MarqueeList : view.FileList)
                    .Focus(FocusState.Keyboard);
                break;
            case "refresh":
                if (workspace.Active.OpenProblem is not null) await NavigateEngineFolderAsync(pane, workspace.Active.Path);
                else await workspace.RefreshAsync(pane);
                break;
            case "copy": await CopyToClipboard(); break;
            case "paste": await PasteFromClipboard(); break;
            case "copy-to-pane":
                if (CanCopyEngineSelection(workspace, ActiveSelectedRows))
                    await CopyOrMoveToOtherPaneAsync(move: false);
                break;
            case EngineFolderCommand:
                await CopyEngineFolderAsync(engine, workspace);
                break;
            case EngineMoveCommand:
                await MoveEngineFilesAsync(engine, workspace);
                break;
            case EngineMoveFolderCommand:
                await MoveEngineFilesAsync(engine, workspace, folderContents: true);
                break;
            case "transfers": ShowTransferProgressWindow(); break;
            default: SetStatusText(EngineCommandUnavailable); break;
        }
    }

    private Task HandleEngineKeyAsync(KeyRoutedEventArgs e)
    {
        if (_workspace is null || DialogHost.IsDialogOpen || IsKeyDown(VirtualKey.Shift)) return Task.CompletedTask;
        if (e.Key == VirtualKey.A && IsKeyDown(VirtualKey.Control) && !IsKeyDown(VirtualKey.Menu) && IsFileListFocused())
        {
            e.Handled = true;
            SelectAllActiveFileList();
            return Task.CompletedTask;
        }
        var shortcut = (IsKeyDown(VirtualKey.Control), IsKeyDown(VirtualKey.Menu), e.Key) switch
        {
            (true, true, VirtualKey.C) => "pane.copyToOther",
            (true, false, VirtualKey.C) => "file.copy",
            (true, false, VirtualKey.V) => "file.paste",
            (false, true, VirtualKey.Up) or (false, false, VirtualKey.Back) => "nav.parent",
            (false, false, VirtualKey.F5) => "directory.refresh",
            (false, false, VirtualKey.Enter) when IsFileListFocused() => "file.open",
            (false, false, VirtualKey.Tab) when IsFileListFocused() => "pane.switch",
            _ => null,
        };
        if (shortcut is null) return Task.CompletedTask;
        e.Handled = true;
        return RunKeyboardShortcutAsync(shortcut);
    }
}
