using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private OpenWithPreferences _openWithPreferences = new();
    private readonly Dictionary<string, IReadOnlyList<OpenWithApplication>> _openWithDiscoveryCache = new(StringComparer.OrdinalIgnoreCase);

    private async Task LoadOpenWithPreferencesAsync(FileOperationService fileOps, CancellationToken cancellationToken)
    {
        try
        {
            var json = await fileOps.GetSettingAsync(OpenWithPreferences.SettingsKey, cancellationToken);
            _openWithPreferences = OpenWithPreferences.FromJson(json);
        }
        catch
        {
            _openWithPreferences = new OpenWithPreferences();
        }
    }

    private async Task SaveOpenWithPreferencesAsync(FileOperationService fileOps, CancellationToken cancellationToken)
    {
        await fileOps.SetSettingAsync(OpenWithPreferences.SettingsKey, _openWithPreferences.ToJson(), cancellationToken);
    }

    private IReadOnlyList<OpenWithApplication> OpenWithApplicationsForPath(string path)
    {
        if (OpenWithPolicy.IsDeniedTargetPath(path))
        {
            return [];
        }

        var extension = OpenWithPreferences.NormalizeExtension(Path.GetExtension(path));
        if (!_openWithDiscoveryCache.TryGetValue(extension, out var discovered))
        {
            discovered = OpenWithApplicationDiscovery.ApplicationsForPath(path);
            _openWithDiscoveryCache[extension] = discovered;
        }

        return _openWithPreferences.ComposeMenuApplications(extension, discovered);
    }

    private async Task OpenSelectedWithApplicationAsync(string? applicationPath)
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        if (workspace is null
            || fileOps is null
            || ActiveSelectedRow is not { IsDir: false } row
            || string.IsNullOrWhiteSpace(applicationPath))
        {
            return;
        }

        var application = OpenWithApplicationsForPath(row.Path)
            .FirstOrDefault(app => string.Equals(app.ApplicationPath, applicationPath.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? OpenWithApplication.FromPath(applicationPath);

        await LaunchOpenWithApplicationAsync(workspace, fileOps, row, application, favoriteChoice: null, showError: null);
    }

    private async Task ShowOpenWithChooserAsync()
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        if (workspace is null || fileOps is null || ActiveSelectedRow is not { IsDir: false } row)
        {
            return;
        }

        if (OpenWithPolicy.IsDeniedTargetPath(row.Path))
        {
            ShowMessage("Open with", "Open with can't launch .exe, .bat or script files directly. Use Open instead.", InfoBarSeverity.Warning);
            return;
        }

        var chooser = new OpenWithChooser(Content.XamlRoot, PickOpenWithApplicationAsync,
            (application, favorite, showError) =>
                LaunchOpenWithApplicationAsync(workspace, fileOps, row, application, favorite, showError));
        await chooser.ShowAsync(row, OpenWithApplicationsForPath(row.Path));
    }

    private async Task<bool> LaunchOpenWithApplicationAsync(
        ExplorerWorkspace workspace,
        FileOperationService fileOps,
        FileRow row,
        OpenWithApplication application,
        bool? favoriteChoice,
        Action<string>? showError)
    {
        if (!ReferenceEquals(_workspace, workspace))
        {
            return false;
        }

        var utilityCts = BeginUtilityOperation("LaunchOpenWithApplicationAsync");
        try
        {
            await SaveViewIconSizeNowAsync();
            await fileOps.OpenFileWithAsync(row.Path, application.ApplicationPath.Trim(), utilityCts.Token);
            _openWithPreferences.RecordRecent(row.Extension, application);
            if (favoriteChoice == true)
            {
                _openWithPreferences.PinForExtension(row.Extension, application);
            }
            else if (favoriteChoice == false)
            {
                _openWithPreferences.UnpinForExtension(row.Extension, application);
            }

            await SaveOpenWithPreferencesAsync(fileOps, utilityCts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (showError is null)
            {
                ShowMessage("Open with", exception.Message, InfoBarSeverity.Error);
            }
            else
            {
                showError(exception.Message);
            }

            return false;
        }
        finally
        {
            FinishUtilityOperation(utilityCts);
        }
    }

    private async Task<string?> PickOpenWithApplicationAsync()
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder,
        };
        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add(".com");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }
}
