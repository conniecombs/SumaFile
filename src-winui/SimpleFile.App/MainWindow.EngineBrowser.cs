using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;
using static SimpleFile.App.EngineToolbar;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    // In this window there is one writer. Do not bind the ordinary toolbar,
    // workflow scheduler, shell menus, drop handlers, preview or plugin host
    // and then try to keep every individual callback disabled.
    private const string EngineCommandUnavailable = "Use the toolbar to copy or move files from input to output.";
    private ExplorerFolderSession? _engineFolders;
    private readonly Dictionary<PaneId, TextBlock> _engineAddresses = new();
    private bool EngineBrowserClosed { get; set; }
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
        ClassicMenuHost.Child = EngineToolbar.Build(_engineRoute?.Browser is not null, WithShortcutSuffix,
            (label, id) => _ = RunUiActionAsync(label, () => RunAppCommandAsync(id)));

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
        if (EngineBrowserClosed) return;
        var client = backend.Client ?? throw new IOException("No browser service.");
        var fileOps = new FileOperationService(client, OperationJournal.CreateDefault());
        var layout = engine.InitialLayout;
        var workspace = new ExplorerWorkspace(backend, fileOps) { InitialWindowLayout = layout };
        var folders = _engineFolders = new(workspace, layout, engine.HoldFolder, SetStatusText);
        await folders.OpenAsync(backend, fileOps, client, DispatchToUi);
        if (folders.Closed) return;
        var transfers = new TransferManagerViewModel();
        await engine.RestoreActiveAsync(transfers, CancellationToken.None);
        if (EngineBrowserClosed) return;
        _workspace = workspace;
        _transfer = transfers;
        ColumnLayoutHost.Attach(workspace.PrimaryColumns, workspace.SecondaryColumns);
        workspace.Changed += OnWorkspaceChanged;
        SyncFromWorkspace();
        SetStatusText(transfers.Operations.Count == 0
            ? $"Select up to {ExplorerEngineRoute.SelectionLimit} files in input. Copy and Paste work only inside this window."
            : "Reconnected to the copy engine. Open Transfers to follow earlier work.");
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
        if (_engineFolders is not { } folders) return;
        await folders.NavigateAsync(pane, path);
        if (!folders.Closed) SyncFromWorkspace();
    }

    private bool EngineFoldersReady(ExplorerWorkspace workspace) =>
        ReferenceEquals(_workspace, workspace) && _engineFolders?.CanReview() == true;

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
            ? "Select one input folder. Use Create matching folder for a missing output folder."
            : $"Select up to {ExplorerEngineRoute.SelectionLimit} input files. For one folder, use Copy folder contents or Move folder contents.");
        return false;
    }

    // Do not delegate unknown, contributed or future commands to AppCommands.
    private async Task RunEngineCommandAsync(string id)
    {
        if (_engineRoute is not { } engine || _workspace is not { } workspace || EngineBrowserClosed) return;
        if (id != "transfers" && _engineFolders is not { Connected: true }) return;
        if (_engineFolders is { Navigating: true }) { SetStatusText("Wait for this folder to finish opening."); return; }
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
            case CreateFolderCommand:
                await CreateEngineFolderAsync(engine, workspace);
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
