#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeTabOptionsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var before = workspace.CaptureLayout();
        const PaneId pane = PaneId.Primary;
        var studio = Directory.CreateDirectory(Path.Combine(root, "Studio packages")).FullName;
        var batch = Directory.CreateDirectory(Path.Combine(studio, "December batch")).FullName;
        var proofs = Directory.CreateDirectory(Path.Combine(root, "Proofs")).FullName;
        await workspace.NavigatePaneAsync(pane, studio);
        if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        await workspace.NavigatePaneAsync(PaneId.Secondary, proofs, activate: false);
        var id = workspace.Primary.ActiveTabId!;
        Button? ButtonFor(string target) => _navigation.PrimaryTabHost.Children.OfType<Border>()
            .Where(b => _navigation.TabId(b.Tag) == target)
            .Select(b => (Button)((Panel)b.Child).Children[0]).FirstOrDefault();
        await SmokeWaitAsync(() => ButtonFor(id) is { IsLoaded: true } button &&
            AutomationProperties.GetName(button).Contains("Studio packages"), "active studio tab");
        var select = ButtonFor(id)!;
        var menu = (MenuFlyout)select.ContextFlyout;
        menu.ShowAt(select);
        await SmokeWaitAsync(() => menu.IsOpen, "customize tab menu");
        var edit = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "Customize tab…");
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(edit).GetPattern(PatternInterface.Invoke)).Invoke();
        menu.Hide();
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Customize tab");
        ((TextBox)dialog.FindName("Alias")).Text = "Final delivery";
        ((CheckBox)dialog.FindName("LockFolder")).IsChecked = true;
        var teal = ((StackPanel)dialog.FindName("Palette")).Children.OfType<ToggleButton>()
            .Single(button => Equals(button.Tag, "#0D9488"));
        ((IToggleProvider)new ToggleButtonAutomationPeer(teal).GetPattern(PatternInterface.Toggle)).Toggle();
        await SmokeWaitAsync(() => ((TextBlock)dialog.FindName("Choice")).Text.Contains("Teal"), "tab color");
        await Task.Delay(250);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "tab-options.png"));
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        await SmokeWaitAsync(() => ButtonFor(id) is { } button && AutomationProperties.GetName(button).Contains("Final delivery")
            && workspace.Primary.Tabs.Single(item => item.Id == id).Options is { Locked: true, Color: "#0D9488" }, "named locked tab");
        await workspace.NavigatePaneAsync(pane, batch);
        await SmokeWaitAsync(() => workspace.Primary.Path == batch && workspace.Primary.ActiveTabId != id &&
            workspace.Primary.HasCompleteSnapshot && _panes.PrimaryPane.TabFinder.IsLoaded, "opening a child from a locked tab");
        SmokeAssert(workspace.Primary.Tabs.Single(item => item.Id == id).Path == studio, "Browsing replaced the locked tab.");
        var layout = workspace.CaptureLayout();
        await workspace.ApplyLayoutAsync(layout);
        var opening = _commands.RunAppCommandAsync("find-tab");
        dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Find open tab");
        var filter = (TextBox)dialog.FindName("Query");
        var matches = (ListView)dialog.FindName("Matches");
        filter.Text = "right proofs";
        await SmokeWaitAsync(() => matches.SelectedItem is OpenTabRow row && row.Path == proofs, "right pane tab");
        filter.Text = "definitely-not-a-tab";
        await SmokeWaitAsync(() => !dialog.IsPrimaryButtonEnabled && matches.Items.Count == 0, "unknown tab");
        filter.Text = "";
        await SmokeWaitAsync(() => matches.Items.Count >= 3, "all open tabs");
        await Task.Delay(150);
        await SmokeCaptureAsync(dialog, Path.Combine(root, "find-tab.png"));
        filter.Text = "left teal deliv";
        await SmokeWaitAsync(() => matches.Items.Count == 1 && matches.SelectedItem is OpenTabRow row && row.Path == studio,
            "locked tab by color and name");
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        await opening;
        SmokeAssert(workspace.Primary.ActiveTabId == id && workspace.Primary.Path == studio, "Tab search did not switch folders.");
        SmokeInvoke(_panes.PrimaryPane.TabFinder);
        dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Find open tab");
        ((TextBox)dialog.FindName("Query")).Text = "right proofs";
        await SmokeWaitAsync(() => ((ListView)dialog.FindName("Matches")).Items.Count == 1, "right tab from menu");
        SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        await SmokeWaitAsync(() => workspace.ActivePane == PaneId.Secondary && workspace.Active.Path == proofs, "cross-pane switch");
        await workspace.ApplyLayoutAsync(before);
        results.Add(new { scenario = "tab-options", name = true, color = true, lockKeepsFolder = true,
            layout = true, crossPaneSearch = true, emptyResultsDisabled = true });
    }
}
#endif
