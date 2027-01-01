using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal static class EngineConflictDialog
{
    internal static async Task<bool> ReviewAsync(XamlRoot root, EngineConflictReview review, Func<bool> stillCurrent)
    {
        void CheckPanes()
        {
            if (!stillCurrent())
                throw new InvalidOperationException("A pane or selection changed. Check both folders and try again.");
        }

        CheckPanes();
        var canKeep = review.Alternatives.Count == review.Existing.Count && review.Existing.Count > 0;
        var remaining = review.NewFiles switch
        {
            0 => "",
            1 => "The other file will be copied separately.",
            var count => $"The other {count} files will be copied independently.",
        };
        var warning = canKeep
            ? "Choose Keep both to save each new copy under the name shown, or Skip to leave it out. " +
                "Existing files stay untouched. " + remaining
            : "Some files have no available alternate name. Skip leaves the existing files untouched. " + remaining;
        if (review.CanReplace) warning = warning.TrimEnd() + " To replace this file instead, review the change first.";
        var listed = canKeep
            ? review.Existing.Select((path, i) => $"Existing file\n{path}\nNew copy\n{review.Alternatives[i]}")
            : review.Existing;
        var content = ReviewContent(warning.TrimEnd(), listed);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = review.Existing.Count == 1 ? "A file already exists" : $"{review.Existing.Count} files already exist",
            Content = content,
            PrimaryButtonText = review.NewFiles == 0 ? "Skip existing" : "Skip and copy others",
            SecondaryButtonText = canKeep ? "Keep both" : "",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        // This button opens a separate confirmation. Closing either dialog
        // by any other route can never turn a Skip into a replacement.
        var requested = false;
        if (review.CanReplace)
        {
            var replace = new Button { Content = "Review replacement…" };
            replace.Click += (_, _) => { requested = true; dialog.Hide(); };
            content.Children.Add(replace);
        }

        var answer = await DialogHost.ShowIfFreeAsync(dialog);
        CheckPanes();
        if (requested)
        {
            if (answer != ContentDialogResult.None || !review.CanReplace) return false;
            var confirmed = await ConfirmReplacementAsync(root, review.ReplaceSource!, review.Existing.Single());
            CheckPanes();
            review.Replace = confirmed;
            return confirmed;
        }
        review.KeepBoth = canKeep && answer == ContentDialogResult.Secondary;
        return review.KeepBoth || answer == ContentDialogResult.Primary;
    }

    private static async Task<bool> ConfirmReplacementAsync(XamlRoot root, string source, string destination)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Replace the existing file?",
            Content = ReviewContent(
                "The new copy will take the existing file’s name. " +
                (LocalCopyScope.OutsideProfileVolume(BackgroundTransfers.Profile, destination)
                    ? "Keep the .sumafile-*.original file in the destination folder for Undo. "
                    : "The engine keeps the original in the profile for Undo. ") +
                "If interrupted, keep the profile and both folders together. Review the transfer before trying again.",
                [$"Copy from\n{source}", $"Replace\n{destination}"]),
            PrimaryButtonText = "Replace file",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogHost.ShowIfFreeAsync(dialog) == ContentDialogResult.Primary;
    }

    internal static StackPanel ReviewContent(string warning, IEnumerable<string> entries)
    {
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 210,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = string.Join("\n\n", entries),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        });
        return content;
    }
}
