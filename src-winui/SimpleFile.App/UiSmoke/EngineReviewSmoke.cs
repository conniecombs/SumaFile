#if SUMAFILE_PILOT_DESKTOP
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SimpleFile.App;

// Exercise the actual dialog controls on the isolated pilot desktop. Wait
// for the expected prompt so a closing dialog can never answer the next one.
internal sealed class EngineReviewSmoke(XamlRoot root, Action invalidatePane)
{
    private enum Prompt { Folder, CreateFolder, Move, Conflict, Replacement }

    internal Task CreateFolderAsync(Task request, bool confirm, string source, string target) =>
        InvokeAsync(request, Prompt.CreateFolder, confirm ? "PrimaryButton" : "CloseButton", dialog =>
        {
            if (dialog.PrimaryButtonText != "Create folder" || dialog.CloseButtonText != "Cancel" ||
                Paths(dialog) != $"Selected folder {source}\nNew folder {target}" ||
                dialog.Content is not StackPanel panel ||
                panel.Children.OfType<TextBlock>().Single().Text is not { } warning ||
                !warning.Contains("one empty folder") || !warning.Contains("no Undo"))
                throw new IOException("The folder review omitted the exact paths, scope or Undo warning.");
        });

    internal Task FolderAsync(Task request, bool confirm) =>
        InvokeAsync(request, Prompt.Folder, confirm ? "PrimaryButton" : "CloseButton", dialog =>
        {
            if (dialog.Content is not string text || !text.Contains("hidden files") ||
                !text.Contains(@"input\source") || !text.Contains(@"output\target\source"))
                throw new IOException("The review omitted the selected folders or the hidden file warning.");
        });

    internal Task MoveAsync(Task request, bool confirm, bool stale, string[] paths, bool folder) =>
        InvokeAsync(request, Prompt.Move, confirm ? "PrimaryButton" : "CloseButton", dialog =>
        {
            if (dialog.PrimaryButtonText != (paths.Length == 1 ? "Move file" : $"Move {paths.Length} files") ||
                Paths(dialog) != string.Join("\n\n", paths) ||
                dialog.Content is not StackPanel panel ||
                panel.Children.OfType<TextBlock>().Single().Text is not { } warning ||
                folder && (!warning.Contains("hidden and system files") || !warning.Contains("source folders stay in place")) ||
                paths.Length > 1 && !warning.Contains("Some may move even if others fail") ||
                !warning.Contains("removes the file from input") || !warning.Contains("No existing file will be replaced"))
                throw new IOException("The move dialog omitted its exact paths or removal warning.");
            if (stale) invalidatePane();
        });

    internal async Task ConflictAsync(Task request, string target, bool confirm, bool stale, bool keepBoth, string? replaceFrom)
    {
        var action = !confirm ? "CloseButton" : keepBoth ? "SecondaryButton" : "PrimaryButton";
        await InvokeAsync(request, Prompt.Conflict, replaceFrom is null ? action : "Review replacement…", dialog =>
        {
            var alternate = Path.Combine(Path.GetDirectoryName(target)!, "explorer-smoke (2).bin");
            if (dialog.PrimaryButtonText is not ("Skip existing" or "Skip and copy others") ||
                dialog.SecondaryButtonText != "Keep both" ||
                Paths(dialog) != $"Existing file\n{target}\nNew copy\n{alternate}")
                throw new IOException("The review did not identify both choices and their exact paths.");
            if (stale && replaceFrom is null) invalidatePane();
        });
        if (replaceFrom is null) return;
        await InvokeAsync(request, Prompt.Replacement, action, dialog =>
        {
            if (Paths(dialog) != $"Copy from\n{replaceFrom}\n\nReplace\n{target}")
                throw new IOException("The replacement confirmation omitted the exact pair.");
            if (stale) invalidatePane();
        });
    }

    private static string Paths(ContentDialog dialog) =>
        dialog.Content is StackPanel panel && panel.Children.OfType<ScrollViewer>().Single().Content is TextBlock paths
            ? paths.Text : throw new IOException("Missing review paths.");

    private async Task InvokeAsync(Task request, Prompt prompt, string buttonName, Action<ContentDialog> validate)
    {
        var timeout = Environment.TickCount64 + 10000;
        while (Environment.TickCount64 < timeout && !request.IsCompleted)
        {
            var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
                .Select(popup => popup.Child).OfType<ContentDialog>().FirstOrDefault(item => item.IsLoaded && Matches(item));
            if (dialog is not null && FindButton(dialog) is { IsEnabled: true } button)
            {
                if (dialog.DefaultButton != ContentDialogButton.Close) throw new IOException("Review must default to Cancel.");
                validate(dialog);
                var peer = new ButtonAutomationPeer(button);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                return;
            }
            await Task.Delay(25);
        }
        if (request.IsCompleted) await request;
        throw new IOException($"The {prompt} review did not show {buttonName}.");

        bool Matches(ContentDialog dialog) => prompt switch
        {
            Prompt.Folder => dialog.Content is string,
            Prompt.CreateFolder => Equals(dialog.Title, "Create matching folder?"),
            Prompt.Move => dialog.Content is StackPanel && dialog.PrimaryButtonText.StartsWith("Move ", StringComparison.Ordinal),
            Prompt.Conflict => dialog.PrimaryButtonText is "Skip existing" or "Skip and copy others",
            Prompt.Replacement => dialog.PrimaryButtonText == "Replace file",
            _ => false,
        };

        Button? FindButton(DependencyObject node)
        {
            if (node is Button child && (buttonName == "Review replacement…"
                ? Equals(child.Content, buttonName)
                : child.Name == buttonName && VisualTreeHelper.GetParent(child) is Grid { Name: "CommandSpace" }))
                return child;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindButton(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
            return null;
        }
    }
}
#endif
