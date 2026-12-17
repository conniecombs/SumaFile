using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private async Task EditMetadataAsync()
    {
        const string title = "Edit dates and attributes";
        if (_workspace is not { } workspace) return;
        var paths = ActiveSelectedRows.Select(item => item.Path).ToArray();
        if (paths.Length == 0 || ArchivePaths.IsInsideArchivePath(workspace.Active.Path)
            || PathRules.IsRecycleBinPath(workspace.Active.Path))
        {
            ShowMessage(title, "Select one or more ordinary files or folders.", InfoBarSeverity.Informational);
            return;
        }

        var operation = BeginUtilityOperation(nameof(EditMetadataAsync));
        try
        {
            var sources = await DialogHost.RunWithProgressAsync(Content.XamlRoot, "Read dates and attributes",
                $"Reading {paths.Length:N0} selected items…", (progress, token) =>
                    Task.Run(() => MetadataSource.ReadSelection(paths, token, progress), token), operation.Token);
            if (operation.IsCancellationRequested || !ReferenceEquals(_workspace, workspace)) return;

            var review = new MetadataDialog(Content.XamlRoot, sources);
            if (await DialogHost.ShowAsync(review, operation.Token) != ContentDialogResult.Primary
                || !ReferenceEquals(_workspace, workspace) || review.Plan.Length == 0) return;

            var count = await DialogHost.RunWithProgressAsync(Content.XamlRoot, title, "Checking the reviewed selection…",
                (progress, token) => workspace.Undo.EditMetadataAsync(review.Plan, token, progress), operation.Token);
            if (!ReferenceEquals(_workspace, workspace)) return;
            SetStatusText(count == 1 ? "Updated 1 item" : $"Updated {count:N0} items");
            await workspace.RefreshAffectedPanesAsync(paths, operation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowMessage(title, error.Message, InfoBarSeverity.Error); }
        finally { FinishUtilityOperation(operation); }
    }
}
