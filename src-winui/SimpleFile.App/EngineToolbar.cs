using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

// The isolated Explorer exposes only the commands handled by RunEngineCommandAsync.
internal static class EngineToolbar
{
    internal const string EngineFolderCommand = "copy-folder-contents";
    internal const string EngineMoveCommand = "move-engine-files";
    internal const string EngineMoveFolderCommand = "move-folder-contents";
    internal const string CreateFolderCommand = "create-matching-folder";

    internal static ScrollViewer Build(bool createFolders, Func<string, string, string> shortcut, Action<string, string> run)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(10, 6, 10, 6) };
        foreach (var (id, label) in new[]
        {
            ("go-up", "Up"), ("refresh", "Refresh"), ("copy", "Copy"), ("paste", "Paste"),
            ("copy-to-pane", "Copy to other pane"), (CreateFolderCommand, "Create matching folder"),
            (EngineFolderCommand, "Copy folder contents"),
            (EngineMoveCommand, "Move to other pane"), (EngineMoveFolderCommand, "Move folder contents"),
            ("transfers", "Transfers")
        })
        {
            var button = new Button { Content = label, Style = MainWindow.ChromeStyle("SfGhostButtonStyle") };
            if (id is CreateFolderCommand or EngineFolderCommand or EngineMoveCommand or EngineMoveFolderCommand)
            {
                var help = id switch
                {
                    CreateFolderCommand => "Create one empty folder with the selected name in the right pane. No files are copied.",
                    EngineMoveCommand => $"Review moving up to {ExplorerEngineRoute.SelectionLimit} files to the right pane. " +
                        "Each successful move removes that file from input. Existing files stay untouched.",
                    EngineMoveFolderCommand when createFolders => $"Review creating missing folders and moving up to {ExplorerEngineRoute.SelectionLimit} files, " +
                        "including hidden files. Source folders stay in place.",
                    EngineMoveFolderCommand => $"Review moving up to {ExplorerEngineRoute.SelectionLimit} files, including hidden files, " +
                        "into matching folders that already exist in the right pane. Source folders stay in place.",
                    _ when createFolders => "Review creating missing folders and copying files, including hidden files, to the right pane.",
                    _ => "Copy files, including hidden files, into an existing folder of the same name in the right pane. " +
                        "All matching subfolders must already exist.",
                };
                ToolTipService.SetToolTip(button, help);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, help);
            }
            else ToolTipService.SetToolTip(button, shortcut(label, id));
            button.Click += (_, _) => run(label, id);
            actions.Children.Add(button);
        }
        return new ScrollViewer
        {
            Content = actions, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }
}
