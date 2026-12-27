using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal static class EngineFolderDialog
{
    internal static async Task<bool> ConfirmAsync(XamlRoot root, EngineFolderReview review)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Create matching folder?",
            Content = EngineConflictDialog.ReviewContent(
                "Creates one empty folder with the output parent's permissions. Files, subfolders and folder settings " +
                "stay in input. Existing items are protected. Folder creation has no Undo.",
                [$"Selected folder {review.Source}\nNew folder {review.Destination}"]),
            PrimaryButtonText = "Create folder",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogHost.ShowIfFreeAsync(dialog) == ContentDialogResult.Primary;
    }

    internal static async Task<bool> ConfirmFilesAsync(XamlRoot root, ExplorerEngineRoute engine,
        string source, string target)
    {
        var review = new ContentDialog
        {
            XamlRoot = root,
            Title = "Copy folder contents?",
            Content = $"From input{source[engine.Input.Length..]}\nTo output{target[engine.Output.Length..]}\n\n" +
                "This includes hidden files. All matching folders must already exist. Folder settings stay unchanged.\n\n" +
                $"Copy up to {ExplorerEngineRoute.SelectionLimit} files across up to {ExplorerEngineRoute.FolderLimit} folders. " +
                "Empty branches and links are unsupported. Existing files stay untouched. Only new copies can be undone.",
            PrimaryButtonText = "Copy files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogHost.ShowIfFreeAsync(review) == ContentDialogResult.Primary;
    }

    internal static async Task<bool> ConfirmTreeAsync(XamlRoot root, EngineTreeReview plan, bool move = false)
    {
        var folders = plan.NewFolders.Count;
        var files = plan.Sources.Count;
        var entries = new[] { $"From\n{plan.Source}", $"To\n{plan.Destination}" }
            .Concat(plan.NewFolders.Select(path => $"Create folder\n{path}"))
            .Concat(plan.Sources.Select(path => move ? $"File to move\n{path}" : $"Copy file\n{path}"));
        var note = folders == 0 ? "Existing folders keep their settings. " :
            "New folders inherit permissions from their parent. They have no Undo and remain if a later step stops. ";
        if (move) note += "Review the files next. Nothing will be created or moved until you confirm the move.";
        else if (files > 0) note += "Hidden files are included. Existing files stay protected. Each copy has its own result.";
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = move ? "Create folders for this move?" : files == 0 ? "Create matching folders?" : "Copy folder contents?",
            Content = EngineConflictDialog.ReviewContent($"New folders {folders} · Files {files}\n\n{note}", entries),
            PrimaryButtonText = move ? "Review move" : files == 0 ? "Create folders" : folders == 0 ? "Copy files" : "Create and copy",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogHost.ShowIfFreeAsync(dialog) == ContentDialogResult.Primary;
    }
}
