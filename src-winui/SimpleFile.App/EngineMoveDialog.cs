using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal static class EngineMoveDialog
{
    internal static async Task<bool> ConfirmAsync(XamlRoot root, IReadOnlyList<EngineMoveItem> files, bool folderContents)
    {
        var warning = (folderContents ? "This includes hidden and system files. All source folders stay in place. " : "") +
            "Each successful move removes the file from input. No existing file will be replaced. " +
            (files.Any(file => file.Verified)
                ? "SumaFile verifies each copy on the other drive and keeps the original for Undo. " +
                  "This uses space on both drives. Keep both connected and preserve .sumafile-* files. "
                : "") +
            (files.Count > 1 ? "Files move independently. Some may move even if others fail or are cancelled. " : "") +
            "Once a file starts moving, it cannot be paused or cancelled.";
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = files.Count == 1 ? "Move one file?" : $"Move {files.Count} files?",
            Content = EngineConflictDialog.ReviewContent(warning, files.Select(file => $"From {file.Source}\nTo {file.Destination}")),
            PrimaryButtonText = files.Count == 1 ? "Move file" : $"Move {files.Count} files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogHost.ShowIfFreeAsync(dialog) == ContentDialogResult.Primary;
    }
}
