#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// Exercise Hello's panel lifecycle in the real window with bounded waits.
    /// <list type="number">
    /// <item>Its toggle command shows <c>hello-panel</c> docked on the right, with Hello's body, and never reaches Hello's
    /// command handler.</item>
    /// <item>The resize grip grows the saved width by 40, clamped, and the region follows.</item>
    /// <item><c>show-bottom</c>, through <c>IPluginHost.Panels</c>, shows <c>hello-bottom</c> and hides the right panel.</item>
    /// <item>Detach opens one <see cref="PluginPanelWindow"/>, tracked by Hello's window host, with a new body whose
    /// <c>HelloGrip</c> is a <see cref="Grid"/> subclass from Hello's load context.</item>
    /// <item>The window's Dock closes it and docks a new body.</item>
    /// <item>A dialog on the detached window's XamlRoot, then Disable: the window closes, the gate is free and no panel
    /// is shown. Then Enable.</item>
    /// <item>The panel opens docked again, and Close hides it: <c>IsVisible</c> is false.</item>
    /// <item>The pinned Plugins entry toggles the panel and reads "Show/Hide Hello panel" after each rebuild.
    /// The ordinary command shows the panel. An entry from the previous plugin instance cannot toggle it.</item>
    /// </list>
    /// Between steps 1 and 2, a second show and a second body load for the same presentation create no second body.
    /// </summary>
    private async Task<(string Panels, string[] PinMenus)> SmokePluginPanelsAsync(PluginManager manager, string markerDirectory)
    {
        const string panelId = "hello-panel";
        const string bottomId = "hello-bottom";
        const string toggleCommand = "plugin:" + SmokeHelloId + ":toggle-panel";
        const string showBottomCommand = "plugin:" + SmokeHelloId + ":show-bottom";
        const string rightId = "PluginPanel." + SmokeHelloId + "." + panelId;
        const string bottomChromeId = "PluginPanel." + SmokeHelloId + "." + bottomId;
        const string windowId = "PluginPanelWindow." + SmokeHelloId + "." + panelId;
        var panelLog = Path.Combine(markerDirectory, "panel.txt");
        var dialogLog = Path.Combine(markerDirectory, "dialog.txt");
        var commandsLog = Path.Combine(markerDirectory, "commands.log");
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace is not available");

        static Task WaitAsync(Func<bool> condition, Func<string> describe) =>
            SmokeWaitWithinAsync(() => Task.FromResult(condition()), TimeSpan.FromSeconds(10), describe);
        static string IdOf(object? element) => element is DependencyObject item ? AutomationProperties.GetAutomationId(item) : "";
        static FrameworkElement? BodyOf(FrameworkElement? chrome) => chrome is null
            ? null
            : SmokeLogicalDescendants<ContentPresenter>(chrome)
                .FirstOrDefault(item => IdOf(item) == IdOf(chrome) + ".Body")?.Content as FrameworkElement;
        static bool IsHelloBody(FrameworkElement? body) => body is not null
            && SmokeLogicalDescendants<TextBlock>(body).Any(text => IdOf(text) == "Hello.PanelBody");
        static T? Find<T>(FrameworkElement root, string automationId) where T : FrameworkElement =>
            SmokeLogicalDescendants<T>(root).FirstOrDefault(item => IdOf(item) == automationId);
        FrameworkElement? RightBody() => BodyOf(_pluginUi.PluginPanelRightRegion.Child as FrameworkElement);
        string Describe() =>
            $"shown {(_pluginUi.ShownPluginPanel is { } shown ? PluginPanelLayout.Key(shown) : "none")}, window {(_pluginUi.PluginPanelWindow is null ? "none" : "open")}, "
            + $"right {_pluginUi.PluginPanelRightRegion.Visibility}/{IdOf(_pluginUi.PluginPanelRightRegion.Child)}, "
            + $"bottom {_pluginUi.PluginPanelBottomRegion.Visibility}/{IdOf(_pluginUi.PluginPanelBottomHost.Child)}, "
            + $"panel.txt '{SmokeLastLine(panelLog)}'";
        bool NothingShown() => _pluginUi.ShownPluginPanel is null && _pluginUi.PluginPanelWindow is null
            && _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelRightRegion.Child is null
            && _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelBottomHost.Child is null;

        SmokeAssert(NothingShown(), "A plugin panel is shown before the panel check: " + Describe());

        MenuFlyoutItem? ToggleEntry() => _commands.ClassicMenuEntry(toggleCommand, pinned: true);
        string DescribeToggle() => ToggleEntry() is { Tag: ClassicMenuInvocation invocation } entry
            ? $"plugin pin '{AutomationProperties.GetName(entry)}', checked {invocation.Item.IsChecked}"
            : "no plugin pin";
        void AssertToggle(bool shown, string when) => SmokeAssert(ToggleEntry() is ToggleMenuFlyoutItem
                { IsEnabled: true, Visibility: Visibility.Visible, Tag: ClassicMenuInvocation invocation } entry
                && invocation.Item is { Id: toggleCommand, IsPinned: true, Action: ClassicMenuAction.TogglePanel }
                && entry.IsChecked == shown && invocation.Item.IsChecked == shown && invocation.PluginEpoch.HasValue
                && AutomationProperties.GetName(entry) == (shown ? "Hide Hello panel" : "Show Hello panel")
                && entry.Text == AutomationProperties.GetName(entry)
                && (entry.Text == invocation.Item.Label || ToolTipService.GetToolTip(entry) as string == entry.Text)
                && !_commands.PrimaryToolbarActionElements.ContainsKey(toggleCommand),
            $"{when}: {DescribeToggle()}, expected {(shown ? "Hide" : "Show")} Hello panel");
        void RebuildCommands()
        {
            _commands.InvalidateToolbar();
            _commands.ApplyCommandSurfaceLayout();
        }

        var originalPin = ToggleEntry() ?? throw new InvalidOperationException("Missing Hello panel pin");
        AssertToggle(false, "Before any panel is shown");
        RebuildCommands();
        AssertToggle(false, "After a command rebuild with no panel shown");

        // 1. The toggle command from RunAppCommandAsync shows the right panel, and only the host handles it.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Visible
            && IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && SmokeLastLine(panelLog) == panelId + ":False", () => "hello-panel docked: " + Describe());
        SmokeAssert(_pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed, "The bottom region is shown with the right panel");
        var panels = _pluginUi.CreatePluginPanels(SmokeHelloId);
        SmokeAssert(panels.IsVisible(panelId) && !panels.IsVisible(bottomId), "IsVisible does not report hello-panel alone");
        SmokeAssert(!File.Exists(commandsLog) || !File.ReadAllLines(commandsLog).Contains(toggleCommand),
            "Hello's command handler received the panel command");
        AssertToggle(true, "With hello-panel shown");
        RebuildCommands();
        AssertToggle(true, "After a command rebuild with hello-panel shown");
        _commands.ApplyCommandSurfaceLayout();
        AssertToggle(true, "After a command refresh with hello-panel shown");

        // Once per presentation: showing the shown panel again and a second load for this presentation (as a show
        // during a running load would start) neither call Hello's CreatePanel nor replace the body.
        int DockedBodies() => File.Exists(panelLog) ? File.ReadAllLines(panelLog).Count(line => line == panelId + ":False") : 0;
        var bodiesBefore = DockedBodies();
        var bodyBefore = RightBody();
        var ordinary = _commands.ClassicMenuEntry(toggleCommand) ?? throw new InvalidOperationException("Missing Hello command");
        SmokeAssert(ordinary is { IsEnabled: true, Tag: ClassicMenuInvocation
                { Item.Id: toggleCommand, Item.IsPinned: false, Item.Action: ClassicMenuAction.Dispatch } },
            "The ordinary Hello panel command must show the panel.");
        await _commands.InvokeClassicEntryAsync(ordinary);
        SmokeAssert(panels.IsVisible(panelId), "The ordinary Plugins command hid the panel.");
        await _pluginUi.ShowPluginPanelAsync(SmokeHelloId, panelId);
        var shownChrome = _pluginUi.PluginPanelChromes[PluginPanelLayout.Key(_pluginUi.ShownPluginPanel!)];
        await _pluginUi.LoadPluginPanelBodyAsync(shownChrome, shownChrome.Presentation, detached: false);
        await SmokeDrainAsync(TimeSpan.FromSeconds(10));
        SmokeAssert(DockedBodies() == bodiesBefore && ReferenceEquals(RightBody(), bodyBefore),
            $"A second show or body load of the same presentation built another body: panel.txt has {DockedBodies()} docked "
            + $"bodies, expected {bodiesBefore}; body replaced {!ReferenceEquals(RightBody(), bodyBefore)}");

        // 2. The resize path the grips use: the saved width grows by 40, clamped, and the region follows.
        var widthBefore = _pluginUi.CurrentPluginPanelRightWidth();
        var expectedWidth = UiSettings.NormalizePluginPanelRightWidth(
            PluginPanelLayout.ClampRightWidth(widthBefore + 40, _layout.PanesAndPanelGrid.ActualWidth));
        _pluginUi.ResizePluginPanelBy(40);
        SmokeAssert(Math.Abs(workspace.Settings.PluginPanelRightWidth - expectedWidth) < 0.01,
            $"PluginPanelRightWidth is {workspace.Settings.PluginPanelRightWidth} after +40 from {widthBefore}, expected {expectedWidth}");
        SmokeAssert(Math.Abs(_pluginUi.PluginPanelRightColumn.Width.Value - expectedWidth) < 0.01,
            $"The right panel column is {_pluginUi.PluginPanelRightColumn.Width.Value}, expected {expectedWidth}");
        await WaitAsync(() => Math.Abs(_pluginUi.PluginPanelRightRegion.ActualWidth - expectedWidth) < 1,
            () => $"right region width {_pluginUi.PluginPanelRightRegion.ActualWidth}, expected {expectedWidth}");

        // 3. show-bottom goes through IPluginHost.Panels: the bottom panel shows and the right one hides.
        await _commands.RunAppCommandAsync(showBottomCommand);
        await WaitAsync(() => _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Visible
            && IdOf(_pluginUi.PluginPanelBottomHost.Child) == bottomChromeId
            && IsHelloBody(BodyOf(_pluginUi.PluginPanelBottomHost.Child as FrameworkElement))
            && SmokeLastLine(panelLog) == bottomId + ":False", () => "hello-bottom docked: " + Describe());
        SmokeAssert(_pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed && _pluginUi.PluginPanelRightRegion.Child is null,
            "The right region still shows a panel next to the bottom one");
        SmokeAssert(panels.IsVisible(bottomId) && !panels.IsVisible(panelId), "IsVisible does not report hello-bottom alone");
        SmokeAssert(Math.Abs(_pluginUi.PluginPanelBottomRegion.Height - _pluginUi.CurrentPluginPanelBottomHeight()) < 0.01,
            $"The bottom region is {_pluginUi.PluginPanelBottomRegion.Height} high, expected {_pluginUi.CurrentPluginPanelBottomHeight()}");
        var bottomChrome = (FrameworkElement)_pluginUi.PluginPanelBottomHost.Child!;
        SmokeAssert(Find<Button>(bottomChrome, bottomChromeId + ".Detach") is null, "The non-detachable bottom panel offers Detach");

        // 4. Show hello-panel again and detach it: one tracked window with a new body; the right region is empty.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && _pluginUi.PluginPanelBottomRegion.Visibility == Visibility.Collapsed, () => "hello-panel docked again: " + Describe());
        var dockedChrome = (FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!;
        var detach = Find<Button>(dockedChrome, rightId + ".Detach");
        SmokeAssert(detach is not null && AutomationProperties.GetName(detach) == "Detach Hello panel",
            $"{rightId}.Detach is missing or named '{(detach is null ? "" : AutomationProperties.GetName(detach))}'");
        await WaitAsync(() => detach!.IsLoaded, () => "Detach button loaded");
        SmokeInvoke(detach!);
        PluginPanelWindow? window = null;
        await WaitAsync(() => (window = _pluginUi.PluginPanelWindow) is { IsClosed: false } && IsHelloBody(BodyOf(window.Chrome.Root))
            && SmokeLastLine(panelLog) == panelId + ":True", () => "hello-panel window: " + Describe());
        var host = _pluginUi.PluginWindowHostFor(SmokeHelloId) ?? throw new InvalidOperationException("Hello has no window host");
        SmokeAssert(host.OpenWindows.Count == 1 && ReferenceEquals(host.OpenWindows[0], window),
            $"Hello's window host tracks {host.OpenWindows.Count} windows, expected the panel window alone");
        SmokeAssert(window!.Title == "Hello panel", $"The panel window is titled '{window.Title}'");
        SmokeAssert(IdOf(window.Content) == windowId, $"The panel window's content is {IdOf(window.Content)}");
        SmokeAssert(_pluginUi.PluginPanelRightRegion.Child is null && _pluginUi.PluginPanelRightRegion.Visibility == Visibility.Collapsed,
            "The right region still holds the detached panel");
        SmokeAssert(panels.IsVisible(panelId), "IsVisible is false for the detached panel");
        var windowBody = BodyOf(window.Chrome.Root)!;
        var grip = Find<Grid>(windowBody, "Hello.PanelGrip");
        SmokeAssert(grip is not null, "Hello.PanelGrip is missing from the detached body");
        var gripType = grip!.GetType();
        var gripContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(gripType.Assembly);
        SmokeAssert(gripType.IsSubclassOf(typeof(Grid)) && gripType.FullName == "SimpleFile.Tests.Fixtures.HelloPlugin.HelloGrip",
            $"Hello.PanelGrip is a {gripType.FullName}, not Hello's Grid subclass");
        SmokeAssert(gripContext is not null && !ReferenceEquals(gripContext, System.Runtime.Loader.AssemblyLoadContext.Default),
            $"HelloGrip was loaded into the {gripContext?.Name ?? "unknown"} load context, not the plugin's");

        // 5. The window's Dock closes it and docks a new body.
        var dock = Find<Button>(window.Chrome.Root, windowId + ".Detach");
        SmokeAssert(dock is not null && AutomationProperties.GetName(dock) == "Dock Hello panel",
            $"{windowId}.Detach is missing or named '{(dock is null ? "" : AutomationProperties.GetName(dock))}'");
        await WaitAsync(() => dock!.IsLoaded, () => "Dock button loaded");
        var detachedWindow = window;
        SmokeInvoke(dock!);
        await WaitAsync(() => detachedWindow.IsClosed && _pluginUi.PluginPanelWindow is null && host.OpenWindows.Count == 0
            && IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && SmokeLastLine(panelLog) == panelId + ":False", () => "hello-panel docked after Dock: " + Describe());
        SmokeAssert(!ReferenceEquals(RightBody(), windowBody), "Dock reused the window's body element");

        // 6. Detach again, open a dialog on the window's XamlRoot, then Disable: the window closes and the gate is free.
        detach = Find<Button>((FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!, rightId + ".Detach");
        await WaitAsync(() => detach!.IsLoaded, () => "Detach button loaded again");
        SmokeInvoke(detach!);
        PluginPanelWindow? again = null;
        await WaitAsync(() => (again = _pluginUi.PluginPanelWindow) is { IsClosed: false } && IsHelloBody(BodyOf(again.Chrome.Root))
            && host.OpenWindows.Count == 1, () => "hello-panel window again: " + Describe());
        var detachedAgain = again!;
        var dialogButton = Find<Button>(BodyOf(detachedAgain.Chrome.Root)!, "Hello.PanelDialog");
        SmokeAssert(dialogButton is not null, "Hello.PanelDialog is missing");
        await WaitAsync(() => dialogButton!.IsLoaded && dialogButton.XamlRoot is not null, () => "Hello.PanelDialog loaded");
        SmokeInvoke(dialogButton!);
        await SmokeOpenDialogAsync(dialogButton!.XamlRoot!, "Hello panel dialog");
        SmokeAssert(DialogHost.IsDialogOpen, "The panel dialog does not hold the dialog gate");
        SmokeAssert(_window.Content?.XamlRoot is not { } mainRoot
            || !VisualTreeHelper.GetOpenPopupsForXamlRoot(mainRoot).Select(popup => popup.Child).OfType<ContentDialog>()
                .Any(item => Equals(item.Title, "Hello panel dialog")),
            "The detached panel's dialog opened on the main window");

        await manager.DisableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitAsync(() => detachedAgain.IsClosed && host.OpenWindows.Count == 0 && !DialogHost.IsDialogOpen && NothingShown(),
            () => $"after the disable: window closed {detachedAgain.IsClosed}, tracked {host.OpenWindows.Count}, "
                + $"dialog gate held {DialogHost.IsDialogOpen}, " + Describe());
        SmokeAssert(!panels.IsVisible(panelId), "IsVisible is true after the disable");
        await WaitAsync(() => SmokeLastLine(dialogLog) == "panel:None", () => $"dialog.txt ends '{SmokeLastLine(dialogLog)}'");
        await manager.EnableAsync(SmokeHelloId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitAsync(() => _pluginUi.PluginPanels.Any(panel => panel.PluginId == SmokeHelloId && panel.PanelId == panelId),
            () => "Hello's panels after the re-enable: " + string.Join(", ", _pluginUi.PluginPanels.Select(PluginPanelLayout.Key)));
        var record = manager.Plugins.FirstOrDefault(item => item.Id == SmokeHelloId);
        SmokeAssert(record?.State == PluginState.Enabled, $"Hello is {record?.State} after re-enable: {record?.Error}");
        await WaitAsync(() => ToggleEntry() is { } rebuilt && AutomationProperties.GetName(rebuilt) == "Show Hello panel",
            () => "Hello's pin after the re-enable: " + DescribeToggle());
        AssertToggle(false, "After the re-enable");
        await _commands.InvokeClassicEntryAsync(originalPin);
        SmokeAssert(NothingShown(), "A pin captured before plugin replacement opened the new panel.");
        _layout.MessageBar.IsOpen = false;

        // 7. Shown again it opens docked, not in a window; Close hides it.
        await _commands.RunAppCommandAsync(toggleCommand);
        await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
            && _pluginUi.PluginPanelWindow is null, () => "hello-panel docked after the re-enable: " + Describe());
        SmokeAssert((_pluginUi.PluginWindowHostFor(SmokeHelloId)?.OpenWindows.Count ?? 0) == 0, "A panel window is open after the re-enable");
        // A plugin can retain an old service while its queued requests are still outstanding.
        // Even when the IDs match, that service must not modify the new runtime's panel.
        var retired = panels;
        panels = _pluginUi.CreatePluginPanels(SmokeHelloId);
        SmokeAssert(!retired.IsVisible(panelId), "A retired runtime can see the new panel.");
        retired.Hide(panelId);
        var rejected = false;
        try { await retired.ShowAsync(bottomId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (InvalidOperationException) { rejected = true; }
        SmokeAssert(rejected && panels.IsVisible(panelId) && IsHelloBody(RightBody()),
            "A retired runtime changed the replacement panel.");
        SmokeAssert(panels.IsVisible(panelId), "IsVisible is false for the shown panel");
        var close = Find<Button>((FrameworkElement)_pluginUi.PluginPanelRightRegion.Child!, rightId + ".Close");
        SmokeAssert(close is not null && AutomationProperties.GetName(close) == "Close Hello panel",
            $"{rightId}.Close is missing or named '{(close is null ? "" : AutomationProperties.GetName(close))}'");
        await WaitAsync(() => close!.IsLoaded, () => "Close button loaded");
        SmokeInvoke(close!);
        await WaitAsync(NothingShown, () => "after Close: " + Describe());
        SmokeAssert(!panels.IsVisible(panelId), "IsVisible is true after Close");
        AssertToggle(false, "After Close");

        // 8. Reopen the native menu and use its Toggle peer in both layouts.
        var menu = SmokeMenu();
        var menuHost = (Border)menu.Parent;
        var originalWidth = menuHost.Width;
        var pinMenus = new List<string>();
        try
        {
            foreach (var width in new[] { 1280, 520 })
            {
                var collapsed = await SmokeSetMenuWidthAsync(menu, width);
                await SmokeInvokePanelPinAsync(menu, toggleCommand, shown: false);
                await WaitAsync(() => IdOf(_pluginUi.PluginPanelRightRegion.Child) == rightId && IsHelloBody(RightBody())
                    && panels.IsVisible(panelId), () => "hello-panel from its Plugins pin: " + Describe());
                AssertToggle(true, "After the pin showed hello-panel");
                await SmokeInvokePanelPinAsync(menu, toggleCommand, shown: true);
                await WaitAsync(NothingShown, () => "after the pin hid hello-panel: " + Describe());
                AssertToggle(false, "After the pin hid hello-panel");
                pinMenus.Add(collapsed ? "compact" : "wide");
            }
        }
        finally { menuHost.Width = originalWidth; }
        SmokeAssert(!File.Exists(commandsLog) || !File.ReadAllLines(commandsLog).Contains(toggleCommand),
            "Hello's command handler received the panel command from Plugins");
        return (panelId + "," + bottomId, pinMenus.ToArray());
    }
}
#endif
