using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly PluginIntegrationController _pluginIntegration;

    private PluginIntegrationController CreatePluginIntegration() =>
        new(DispatcherQueue, _uiActions, _panelHost, _pluginSidebar,
            new PluginSessionContext(this), new PluginWindowActions(this));

    private sealed class PluginSessionContext(MainWindow owner) : IPluginSessionContext
    {
        public ExplorerWorkspace? Workspace => owner._workspace;
        public TransferManagerViewModel? Transfers => owner._transfer;
        public ISimpleFileIpc? Client => owner._backend?.Client;
        public IReadOnlyList<string> SelectedPaths => owner.SelectedPaths ?? [];
        public bool StartedWithoutPlugins => MainWindow.StartedWithoutPlugins;
    }

    private sealed class PluginWindowActions(MainWindow owner) : IPluginWindowActions
    {
        public XamlRoot? Root => owner.Content?.XamlRoot;
        public Task<string?> PickFolderAsync() => owner.PickFolderAsync(null);
        public void ShowMessage(string title, string message, InfoBarSeverity severity) => owner.ShowMessage(title, message, severity);
        public void RefreshStatusCenter() => owner.RefreshStatusCenter();
        public void HideStatusCenter() => owner.StatusCenterButton.Flyout?.Hide();
        public Task RefreshArchiveCapabilitiesAsync() => owner.RefreshArchiveCapabilitiesAsync();
        public void ApplyCommandSurfaceLayout() => owner.ApplyCommandSurfaceLayout();
        public void AttachCommandCatalogEvents() => owner.AttachCommandCatalogEvents();
        public void DetachCommandCatalogEvents() => owner.DetachCommandCatalogEvents();
        public void RetireProviderPanes(IReadOnlyList<PluginRecord> enabled) => owner.RetireProviderPanes(enabled);
    }

    private IReadOnlyList<PluginContextMenuGroup> _pluginMenus => _pluginIntegration.Menus;
    private static PluginIntegrationController.PendingPluginScan PreparePluginScan() =>
        PluginIntegrationController.PreparePluginScan();
    private void WarmPluginRendering() => _pluginIntegration.WarmPluginRendering();
    private Task InitializePluginsAsync(FileOperationService fileOps, StartupTimer timer,
        PluginIntegrationController.PendingPluginScan pending) => _pluginIntegration.InitializePluginsAsync(fileOps, timer, pending);
    private void OnPluginWorkspaceInitialized() => _pluginIntegration.OnPluginWorkspaceInitialized();
    private void RefreshPluginWorkspace() => _pluginIntegration.RefreshPluginWorkspace();
    private void QueuePluginConsentPrompts() => _pluginIntegration.QueuePluginConsentPrompts();
    private void ApplySettingsCommandSurfaceLayout() => _pluginIntegration.ApplySettingsCommandSurfaceLayout();
    private Task ShowMarketplaceAsync() => _pluginIntegration.ShowMarketplaceAsync();
    private Task RunPluginCommandAsync(string hostCommandId) => _pluginIntegration.RunPluginCommandAsync(hostCommandId);
    private IEnumerable<StatusCenterTaskRow> PluginStatusRows() => _pluginIntegration.PluginStatusRows();
    private void ClosePluginWindows() => _pluginIntegration.ClosePluginWindows();
    private Task DisposePluginsAsync() => _pluginIntegration.DisposePluginsAsync();
}
