using SimpleFile.PluginHost.Install;
using SimpleFile.PluginHost.Loading;

namespace SimpleFile.PluginHost;

public sealed partial class PluginManager
{
    /// <summary>
    /// Installs a <c>.sfplugin</c> into <paramref name="pluginsRoot"/> (<see cref="PluginPackageInstaller.Install(string, string, Action{string}?)"/>),
    /// clearing the plugin's stored approval once the package is staged and before its files go into place, then
    /// rescans. So the installed plugin asks for consent again even when its <c>plugin.json</c> is byte for byte the one
    /// the user approved: the approval is keyed on that file's hash, but the code beside it may differ. Returns the
    /// installed folder. An approvals file that cannot be written fails the install and leaves the previous version.
    /// When the staged files cannot be put in place, the previous version stays and its approval is put back.
    /// </summary>
    public async Task<string> InstallPackageAsync(string sfpluginPath, string pluginsRoot, CancellationToken ct)
    {
        string folder;
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            folder = await Task.Run(() => PluginPackageInstaller.Install(sfpluginPath, pluginsRoot, ForgetApprovalUntilInstalled), ct)
                .ConfigureAwait(false);
            PluginActivator.RetireFolder(folder);
        }
        finally
        {
            _ops.Release();
        }

        await RescanAsync(ct).ConfigureAwait(false);
        return folder;
    }

    /// <summary>
    /// Removes a plugin folder the user installed (<see cref="PluginPackageInstaller.Remove(string, string, Action{string}?)"/>),
    /// clearing its stored approval first, then rescans; a later install of the same id asks for consent again. The
    /// caller disables a running plugin first, as Settings does.
    /// </summary>
    public async Task RemovePackageAsync(string pluginFolder, string pluginsRoot, CancellationToken ct)
    {
        PluginInstallException? removalError = null;
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                await Task.Run(() => PluginPackageInstaller.Remove(pluginFolder, pluginsRoot, ForgetApproval), ct)
                    .ConfigureAwait(false);
            }
            catch (PluginInstallException e) when (!Directory.Exists(pluginFolder))
            {
                // A loaded native library can keep files in the retired directory until exit.
                // The plugin is already out of discovery, so also remove its commands now.
                removalError = e;
            }
            PluginActivator.RetireFolder(pluginFolder);
        }
        finally { _ops.Release(); }

        await RescanAsync(ct).ConfigureAwait(false);
        if (removalError != null) throw removalError;
    }

    /// <summary>Removes the stored approval of <paramref name="pluginId"/>; throws when the approvals file cannot be read.</summary>
    private void ForgetApproval(string pluginId) => _approvals.Remove(pluginId);

    /// <summary>As <see cref="ForgetApproval"/>; the answer puts the removed approval back as it was.</summary>
    private Action? ForgetApprovalUntilInstalled(string pluginId)
    {
        var removed = _approvals.Take(pluginId);
        return removed is null ? null : () => _approvals.Restore(pluginId, removed);
    }

    public async Task<string> InstallReviewedPackageAsync(CatalogPackage reviewed, string pluginsRoot,
        string? replaceManifestHash, CancellationToken ct)
    {
        string folder;
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = Plugins.FirstOrDefault(record => record.Id == reviewed.Manifest.Id);
            if (previous is { IsBundledId: true })
                throw new PluginInstallException("Plugins that ship with SumaFile are updated with the app.");
            if (previous is { State: PluginState.Enabled or PluginState.Faulted or PluginState.LoadFailed })
                throw new PluginInstallException("Disable the installed plugin in Settings before replacing it.");
            if (previous != null && (string.IsNullOrEmpty(replaceManifestHash) || previous.ManifestHash != replaceManifestHash))
                throw new PluginInstallException("The installed plugin changed. Refresh the marketplace first.");
            folder = await Task.Run(() => PluginMarketplace.Install(reviewed, pluginsRoot, replaceManifestHash,
                ForgetApprovalUntilInstalled, ct), ct).ConfigureAwait(false);
            PluginActivator.RetireFolder(folder);
        }
        finally { _ops.Release(); }
        await RescanAsync(ct).ConfigureAwait(false);
        return folder;
    }
}
