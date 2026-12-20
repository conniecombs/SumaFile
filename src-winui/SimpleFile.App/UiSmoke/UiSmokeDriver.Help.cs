#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSettingsLifetimeAsync(List<object> results)
    {
        var host = _files.SettingsHost;
        var opening = host.ShowSettingsAsync();
        try
        {
            await SmokeWaitAsync(() => host.OpenSettingsWindow is { IsShown: true }, "a Settings window");
            var first = host.OpenSettingsWindow!;
            await host.ShowSettingsAsync("Shortcuts").WaitAsync(TimeSpan.FromSeconds(5));
            SmokeAssert(ReferenceEquals(first, host.OpenSettingsWindow) && !opening.IsCompleted,
                "Opening Settings twice replaced the first window.");
            host.CloseSettingsWindow();
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            SmokeAssert(first.IsClosed && host.OpenSettingsWindow is null, "The owner left Settings open.");
        }
        finally { host.CloseSettingsWindow(); }

        var menus = host.PluginContextMenus;
        SettingsWindow? failed = null;
        try
        {
            host.PluginContextMenus = () =>
            {
                failed = host.OpenSettingsWindow;
                throw new InvalidOperationException("Settings fixture failed before launch");
            };
            await host.ShowSettingsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            SmokeAssert(failed is { IsClosed: true, IsShown: false } && host.OpenSettingsWindow is null,
                "A failed Settings launch left a hidden window behind.");
            SmokeAssert(_layout.MessageBar.IsOpen && _layout.MessageBar.Message.Contains("Settings fixture failed"),
                "Settings launch failure was not reported.");
            _layout.MessageBar.IsOpen = false;
        }
        finally
        {
            host.PluginContextMenus = menus;
            host.CloseSettingsWindow();
        }

        var retry = host.ShowSettingsAsync("Shortcuts");
        try
        {
            await SmokeWaitAsync(() => host.OpenSettingsWindow is { IsShown: true, Content: FrameworkElement { IsLoaded: true } },
                "reopen after a failed Settings launch");
            host.OpenSettingsWindow!.Close();
            await retry.WaitAsync(TimeSpan.FromSeconds(5));
            SmokeAssert(host.OpenSettingsWindow is null, "A user-closed window remained current.");
        }
        finally { host.CloseSettingsWindow(); }
        results.Add(new { scenario = "settings-lifetime", singleInstance = true, closed = true, failedLaunch = true, reopened = true });
    }

    private async Task SmokeHelpAsync(string root, List<object> results)
    {
        await SmokeSettingsLifetimeAsync(results);
        await _commands.RunAppCommandAsync(CommandIds.KeyboardHelp);
        try
        {
            await SmokeWaitAsync(() => _tools.Help?.Content is FrameworkElement { IsLoaded: true }, "keyboard help window");
            var window = _tools.Help!;
            var page = (FrameworkElement)window.Content;
            var search = (TextBox)page.FindName("Search");
            var keys = (ListView)page.FindName("KeysList");
            var topics = (ListView)page.FindName("Topics");
            var open = (Button)page.FindName("OpenAction");
            var count = keys.Items.Count;
            SmokeAssert(count == KeyboardShortcutMap.Defaults.Count, $"Missing shortcuts. Found {count}.");
            search.Text = "ctrl + alt + i";
            await SmokeWaitAsync(() => keys.Items.Count == 1 && keys.Items[0] is KeyboardShortcutAssignment { Id: "file.view" },
                "find one shortcut by keys");
            search.Text = "never-matches-anything";
            await SmokeWaitAsync(() => keys.Items.Count == 0 && ((TextBlock)page.FindName("Empty")).Visibility == Visibility.Visible,
                "empty shortcut result");
            search.Text = "file";
            await Task.Delay(150);
            await SmokeCaptureAsync(page, Path.Combine(root, "shortcuts.png"));
            await _commands.RunAppCommandAsync(CommandIds.TaskGuide);
            SmokeAssert(_tools.Help == window, "Task guide opened a second help window.");
            await SmokeWaitAsync(() => topics.Visibility == Visibility.Visible && topics.Items.Count > 10, "task guide topics");
            var total = topics.Items.Count;
            search.Text = "numbered SHA-256";
            await SmokeWaitAsync(() => topics.SelectedItem is HelpResult { Topic.Command: "file-parts" }
                && open.ActualWidth > 0, "find instructions for numbered files");
            search.Text = "";
            await SmokeWaitAsync(() => topics.Items.Count == total, "reset topic filter");
            topics.SelectedItem = topics.Items.OfType<HelpResult>().Single(t => t.Action.Id == "transfer-to");
            var heading = (TextBlock)page.FindName("TitleText");
            await SmokeWaitAsync(() => heading.Text == "Copy to several folders", "read copy instructions");
            await Task.Delay(150);
            await SmokeHoldWindowAsync(window);
            await SmokeCaptureAsync(page, Path.Combine(root, "task-guide.png"));
            SecondaryWindowChrome.Resize(window, 510, 620);
            await SmokeWaitAsync(() => Grid.GetRow((ScrollViewer)page.FindName("Reading")) == 1, "compact help layout");
            var compact = (ComboBox)page.FindName("CompactTopics");
            SmokeAssert(compact.Visibility == Visibility.Visible && compact.SelectedItem == topics.SelectedItem,
                "Compact guide lost the selected topic.");
            compact.SelectedItem = compact.Items.OfType<HelpResult>().Single(t => t.Action.Id == "file-parts");
            await SmokeWaitAsync(() => heading.Text == "Send a file in parts", "choose a compact guide topic");
            await Task.Delay(160);
            await SmokeCaptureAsync(page, Path.Combine(root, "task-guide-compact.png"));
            SmokeInvoke(open);
            await SmokeWaitAsync(() => _tools.PartsWindows.Count == 1 && _tools.PartsWindows.Single().AppWindow.IsVisible
                && _tools.PartsWindows.Single().Content is FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 },
                "open tool from task guide");
            await SmokeHoldWindowAsync(_tools.PartsWindows.Single());
            _tools.PartsWindows.Single().RequestClose();
            await SmokeWaitAsync(() => _tools.PartsWindows.Count == 0, "return to task guide");
            SmokeInvoke((Button)page.FindName("EditKeys"));
            await SmokeWaitAsync(() => _files.SettingsHost.OpenSettingsWindow is { IsShown: true, Content: FrameworkElement panel }
                && panel.FindName("ShortcutsPanel") is FrameworkElement { Visibility: Visibility.Visible }, "open shortcut settings");
            SmokeAssert(!_files.SettingsHost.OpenSettingsWindow!.HasUnsavedChanges, "Help changed settings.");
            await SmokeShortcutEditorAsync(_files.SettingsHost.OpenSettingsWindow!, root, results);
            await SmokeReviewSettingsAsync(root, results);
            results.Add(new { scenario = "help", shortcuts = count, topics = total, compact = true, settings = true });
        }
        finally
        {
            _files.SettingsHost.CloseSettingsWindow();
            _tools.Help?.Close();
            await SmokeWaitAsync(() => _tools.Help is null && _files.SettingsHost.OpenSettingsWindow is null, "close help");
        }
    }

    private async Task SmokeShortcutEditorAsync(SettingsWindow editor, string root, List<object> results)
    {
        var panel = (FrameworkElement)editor.Content;
        var search = (TextBox)panel.FindName("ShortcutSearchBox");
        var rows = (ListView)panel.FindName("ShortcutsList");
        var recorder = (TextBox)panel.FindName("ShortcutRecorderBox");
        var add = (Button)panel.FindName("ShortcutAddButton");
        var status = (TextBlock)panel.FindName("ShortcutRecorderStatusText");
        var save = (Button)panel.FindName("SaveButton");
        var resetAll = (Button)panel.FindName("ShortcutResetAllButton");
        var path = rows.Items.OfType<ShortcutEditorRow>().Single(item => item.Id == "path.focus");

        search.Text = "join split";
        await SmokeWaitAsync(() => rows.Items.Count == 1 && rows.SelectedItem is ShortcutEditorRow { Id: "command.file-parts" },
            "locate an unassigned command by two words");
        var parts = (ShortcutEditorRow)rows.SelectedItem;
        recorder.Text = "Ctrl+4";
        await SmokeWaitAsync(() => !add.IsEnabled && status.Text.Contains("Reserved"), "reject a fixed key");
        recorder.Text = "Ctrl+L";
        await SmokeWaitAsync(() => add.IsEnabled && (string)add.Content == "Reassign" && status.Text.Contains(path.Label),
            "identify the previous shortcut owner");
        await SmokeHoldWindowAsync(editor);
        await SmokeCaptureAsync(panel, Path.Combine(root, "shortcut-reassign.png"));
        SmokeInvoke(add);
        await SmokeWaitAsync(() => parts.ShortcutText == "Ctrl+L" && path.ShortcutText == "Alt+D", "reassign one key");
        search.Text = "alt + d";
        await SmokeWaitAsync(() => rows.Items.Count == 1 && rows.SelectedItem == path, "find the alternate binding");
        SmokeInvoke((Button)panel.FindName("ShortcutResetButton"));
        await SmokeWaitAsync(() => path.IssueText.Contains("Ctrl+L"), "reset exposed a conflicting binding");
        SmokeInvoke(save);
        await SmokeWaitAsync(() => !editor.IsClosed && search.Text == "" && rows.SelectedItem == path
            && ((TextBlock)panel.FindName("ShortcutIssueText")).Text.Contains("Resolve before saving"),
            "block a conflicting save and select the affected command");
        SmokeInvoke(resetAll);
        await SmokeWaitAsync(() => !editor.HasUnsavedChanges && path.IssueText == "", "restore default keyboard map");

        rows.SelectedItem = parts;
        rows.ScrollIntoView(parts);
        await SmokeWaitWithinAsync(() => Task.FromResult(rows.SelectedItem == parts && recorder.IsEnabled),
            TimeSpan.FromSeconds(4), () => "Select a command after resetting bindings.");
        recorder.Text = "Ctrl+Alt+Y";
        await SmokeWaitWithinAsync(() => Task.FromResult(add.IsEnabled && (string)add.Content == "Add"),
            TimeSpan.FromSeconds(4), () => $"Record a fresh shortcut. Selection {((ShortcutEditorRow?)rows.SelectedItem)?.Id}, " +
                $"keys '{recorder.Text}', action '{add.Content}', message '{status.Text}'.");
        SmokeInvoke(add);
        await SmokeWaitAsync(() => parts.ShortcutText == "Ctrl+Alt+Y", "bind an unassigned command");
        SmokeInvoke(save);
        await SmokeWaitAsync(() => editor.IsClosed && _commands.ShortcutLabelFor("file-parts") == "Ctrl+Alt+Y"
            && _layout.RootGrid.KeyboardAccelerators.Any(k => k.Key == Windows.System.VirtualKey.Y &&
                k.Modifiers == (Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Menu)),
            "activate the saved key in this session");
        await _commands.RunAppCommandAsync(CommandIds.KeyboardHelp);
        var help = (FrameworkElement)_tools.Help!.Content;
        var keys = (ListView)help.FindName("KeysList");
        ((TextBox)help.FindName("Search")).Text = "Ctrl+Alt+Y";
        await SmokeWaitAsync(() => keys.Items.Count == 1 && keys.Items[0] is KeyboardShortcutAssignment { Id: "command.file-parts" },
            "show the new assignment in the open help window");
        await _commands.RunKeyboardShortcutAsync("command.file-parts");
        await SmokeWaitAsync(() => _tools.PartsWindows.Count == 1, "run the newly assigned command");
        _tools.PartsWindows.Single().RequestClose();
        await SmokeWaitAsync(() => _tools.PartsWindows.Count == 0, "close the command window");
        var reopen = _files.SettingsHost.ShowSettingsAsync("Shortcuts");
        await SmokeWaitAsync(() => _files.SettingsHost.OpenSettingsWindow is { IsShown: true }, "reopen shortcut settings");
        var again = (FrameworkElement)_files.SettingsHost.OpenSettingsWindow!.Content;
        SmokeInvoke((Button)again.FindName("ShortcutResetAllButton"));
        await SmokeWaitAsync(() => _files.SettingsHost.OpenSettingsWindow?.HasUnsavedChanges == true, "reset saved binding");
        SmokeInvoke((Button)again.FindName("SaveButton"));
        await reopen;
        SmokeAssert(_commands.ShortcutLabelFor("file-parts") == "", "Default bindings did not come back.");
        results.Add(new { scenario = "custom-shortcut", command = parts.Id, reassigned = true, protectedReset = true, dispatched = true });
    }
}
#endif
