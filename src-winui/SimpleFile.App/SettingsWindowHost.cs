using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

/// <summary>Owns one modeless Settings window, from loading through applying its result.</summary>
internal sealed class SettingsWindowHost(
    Func<ExplorerWorkspace?> workspaceNow,
    Func<nint> ownerHwnd,
    UtilityOperationRegistry operations,
    Action<string, string, InfoBarSeverity> showMessage,
    Action<string?> applyTheme,
    Action applyKeyboardShortcuts,
    Action applyCommandSurfaceLayout,
    Func<CancellationToken, Task> clearRecentHistory,
    Func<PluginManager?> plugins)
{
    private SettingsWindow? _current;
    internal SettingsWindow? OpenSettingsWindow => _current is { IsClosed: false } open ? open : null;

    internal Func<FileOperationService, Task>? ReloadSavedCommands { get; set; }
    private KeyboardShortcutAssignment[] _workflowKeys = [];

    internal void SetWorkflowKeys(IReadOnlyList<Workflow> recipes)
    {
        _workflowKeys = Workflow.ShortcutEntries(recipes);
        if (OpenSettingsWindow is { } editor) editor.SetWorkflowKeys(_workflowKeys);
    }

    public void CloseSettingsWindow() => OpenSettingsWindow?.Close();

    public async Task ShowSettingsAsync(string? initialCategory = null)
    {
        if (OpenSettingsWindow is { } open)
        {
            // Activating while loading could expose an empty editor.
            if (open.IsShown) open.Activate();
            return;
        }
        if (workspaceNow() is not { FileOps: { } fileOps } workspace) return;

        var operation = operations.Begin(nameof(ShowSettingsAsync));
        SettingsWindow? editor = null;
        try
        {
            editor = new SettingsWindow(initialCategory);
            _current = editor;
            editor.OwnerHwnd = ownerHwnd();
            Configure(editor, operation.Token);
            await editor.LoadSettingsAsync(fileOps, workspace.Settings, plugins(), operation.Token);
            if (editor.IsClosed || operation.IsCancellationRequested || !ReferenceEquals(workspaceNow(), workspace)
                || !ReferenceEquals(_current, editor)) return;

            if (await editor.ShowAsync() == ContentDialogResult.Primary) await SaveAsync(editor);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            showMessage("Settings", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            // A user can reopen Settings while an old load or save is completing.
            if (ReferenceEquals(_current, editor)) _current = null;
            try
            {
                if (editor is { IsClosed: false }) editor.Close();
            }
            finally { operations.Finish(operation); }
        }
    }

    private void Configure(SettingsWindow settingsWindow, CancellationToken token)
    {
        settingsWindow.SetWorkflowKeys(_workflowKeys);
        settingsWindow.ClearRecentHistoryAction = () => clearRecentHistory(token);
        settingsWindow.StartedWithoutPlugins = StartedWithoutPlugins;
        settingsWindow.RestartWithoutPluginsAction = RestartWithoutPlugins;
        settingsWindow.UnfinishedTransfers = UnfinishedTransfers;
        settingsWindow.ManageMemory = ManageMemory;
        settingsWindow.ManageIndex = ManageIndex;
        settingsWindow.PluginContextMenus = PluginContextMenus?.Invoke() ?? [];
        settingsWindow.SaveBeforeUpdateAction = SaveBeforeUpdate;
        settingsWindow.UpdateInstallStartedAction = UpdateInstallStarted;
        settingsWindow.CurrentSettings = () => workspaceNow()?.Settings;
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
    }

    private async Task SaveAsync(SettingsWindow settingsWindow)
    {
        // A reconnect cancels the opening operation while the editor can still be visible.
        // A confirmed save belongs to the current workspace and has its own lifetime.
        var current = workspaceNow();
        if (current is null)
        {
            showMessage(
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
            showMessage("Settings", $"Settings were applied but could not be saved: {exception.Message}", InfoBarSeverity.Warning);
        }
    }

    /// <summary>
    /// Makes the file lists follow the settings. Its argument is true when the order of names or the way sizes and
    /// dates are written changed: the folders on screen are then listed again.
    /// </summary>
    public Action<bool>? ApplyFileListChoices { get; set; }

    /// <summary>True when this SumaFile was started without plugins.</summary>
    public bool StartedWithoutPlugins { get; set; }

    /// <summary>Starts SumaFile again without plugins and closes this one.</summary>
    public Action? RestartWithoutPlugins { get; set; }

    public Func<XamlRoot, Task>? ManageMemory { get; set; }
    public Func<XamlRoot, Func<Task<string?>>, Task>? ManageIndex { get; set; }
    /// <summary>Settings checks for running and waiting transfers before installing an update.</summary>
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
        applyTheme(current.Settings.Theme);
        applyKeyboardShortcuts();
        applyCommandSurfaceLayout();
        ApplyFileListChoices?.Invoke(!string.Equals(listedWith, current.Settings.FileListKey, StringComparison.Ordinal));
    }

    private (ExplorerWorkspace Workspace, FileOperationService FileOps) WorkspaceForSettingsFile() =>
        workspaceNow() is { FileOps: { } ops } current
            ? (current, ops)
            : throw new InvalidOperationException("SumaFile is reconnecting to its file service. Try again in a moment.");
}
