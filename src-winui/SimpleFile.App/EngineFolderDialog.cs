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
}
