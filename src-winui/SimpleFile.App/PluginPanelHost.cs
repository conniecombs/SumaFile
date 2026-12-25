using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Contributions;
using SimpleFile.PluginSdk;

namespace SimpleFile.App;

internal sealed record PluginPanelViews(
    Grid PanesAndPanelGrid, Grid FilePaneShell, Border RightRegion, ColumnDefinition RightColumn,
    ColumnDefinition RightGripColumn, PaneResizeGrip RightGrip, Grid BottomRegion, Border BottomHost);

/// <summary>
/// Owns the visible plugin panel and its presentation. The manifest supplies the chrome. Each dock or
/// detach requests a new body from the provider. A hidden panel keeps no plugin element.
/// </summary>
internal sealed class PluginPanelHost(
    PluginPresentationContext context,
    PluginPanelViews views,
    IReadOnlyDictionary<string, FrameworkElement> toolbarActions,
    Action RefreshToolbarVisibility,
    Action<Button, bool, string, string> SetToggleChromeState,
    Func<string, PluginWindowHost?> PluginWindowHostFor,
    Action<string, IPluginFileSession> openProviderPane)
{
    private PluginBodyLoadQueue _pluginBodyLoads => context.BodyLoads;

    internal bool HasDockedPanel => DockedPluginPanel is not null;
    internal IReadOnlyList<PluginPanel> Panels => _pluginPanels;
    internal PluginPanel? PanelForCommand(string commandId) => PluginPanelLayout.ForCommand(_pluginPanels, commandId);

#if DEBUG
    internal IReadOnlyDictionary<string, PluginPanelChrome> Chromes => _pluginPanelChromes;
    internal PluginPanelWindow? DetachedWindow => _pluginPanelWindow;
    internal PluginPanel? Shown => _shownPluginPanel;
    internal Task ProbeBodyLoadAsync(PluginPanelChrome chrome, int presentation, bool detached, PluginPanelWindow? window) =>
        LoadPluginPanelBodyAsync(chrome, presentation, detached, window);
#endif

    private const string PluginPanelRightPlacement = "right";
    private const double PluginPanelGripWidth = 8;

    /// <summary>The enabled plugins' panels, from the last contribution render.</summary>
    private IReadOnlyList<PluginPanel> _pluginPanels = [];

    /// <summary>The docked chrome of each panel shown so far, by <see cref="PluginPanelLayout.Key"/>; built on first use.</summary>
    private readonly Dictionary<string, PluginPanelChrome> _pluginPanelChromes = new(StringComparer.Ordinal);

    /// <summary>The one shown panel, docked or detached; null when none is.</summary>
    private PluginPanel? _shownPluginPanel;

    /// <summary>The shown panel's window while it is detached.</summary>
    private PluginPanelWindow? _pluginPanelWindow;

    /// <summary>
    /// <see cref="PluginPanelLayout.StateKey"/> of the shown panel. The UI thread writes it whenever a panel is shown or
    /// hidden; <see cref="PluginPanelsService.IsVisible"/> reads it from any thread.
    /// </summary>
    private volatile string? _shownPluginPanelStateKey;

    private bool _pluginPanelGripDragging;
    private bool _pluginPanelGripMoved;
    private double _pluginPanelGripStartPosition;
    private double _pluginPanelGripStartSize;

    /// <summary>The shown panel while it is docked; null when none is shown or it is in its window.</summary>
    private PluginPanel? DockedPluginPanel => _pluginPanelWindow is null ? _shownPluginPanel : null;

    /// <summary>
    /// Records the enabled plugins' panels and hides the shown panel when its plugin or epoch left. Called from
    /// <c>ApplyPluginContributions</c>, so also inside the startup span: it builds no element.
    /// </summary>
    internal void SyncPluginPanels(IReadOnlyList<PluginRecord> enabled)
    {
        var wanted = PluginContributionAdapter.Panels(enabled);
        _pluginPanels = wanted;
        if (_shownPluginPanel is { } shown && PluginPanelLayout.StillWanted(wanted, PluginPanelLayout.Key(shown)) is null)
        {
            HidePluginPanel();
        }

        ForgetUnwantedPluginPanelChromes(wanted);
        RefreshPluginPanelToggleButtons();
    }

    /// <summary>Drops the chrome of every panel whose plugin or epoch left, with any body load still queued for it.</summary>
    private void ForgetUnwantedPluginPanelChromes(IReadOnlyList<PluginPanel> wanted)
    {
        var keep = wanted.Select(PluginPanelLayout.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _pluginPanelChromes.Keys.Where(key => !keep.Contains(key)).ToList())
        {
            if (_pluginPanelChromes.Remove(key, out var chrome))
            {
                ReleasePluginPanelChrome(chrome);
                chrome.Removed = true;
            }
        }
    }

    /// <summary>
    /// Shows the panel: hides any other shown panel, docked or detached, then docks this one in its placement's region,
    /// or activates its window when it is detached. Builds the chrome on first use and queues the body load at low
    /// priority, so a panel's first activation never runs inline inside a host pass (#82).
    /// </summary>
    /// <exception cref="InvalidOperationException">The plugin declares no such panel, or it is not enabled.</exception>
    internal Task ShowPluginPanelAsync(string pluginId, string panelId)
    {
        var panel = _pluginPanels.FirstOrDefault(item =>
            string.Equals(item.PluginId, pluginId, StringComparison.Ordinal)
            && string.Equals(item.PanelId, panelId, StringComparison.Ordinal));
        if (panel is null || context.Manager() is null)
        {
            return Task.FromException(new InvalidOperationException($"Plugin '{pluginId}' has no panel '{panelId}'."));
        }

        PluginPanelChrome chrome;
        PluginPanelWindow? detached = null;
        if (_shownPluginPanel is { } shown && string.Equals(PluginPanelLayout.Key(shown), PluginPanelLayout.Key(panel), StringComparison.Ordinal))
        {
            // Never place the chrome twice: that would unload a live body. A refused dispatcher request
            // leaves an empty presentation eligible for a retry on the next Show.
            detached = _pluginPanelWindow;
            chrome = detached?.Chrome ?? DockedPluginPanelChrome(panel);
            detached?.Activate();
        }
        else
        {
            HidePluginPanel();
            chrome = DockedPluginPanelChrome(panel);
            _shownPluginPanel = panel;
            PlacePluginPanelChrome(chrome);
            PublishShownPluginPanel();
        }

        // Once per presentation: not when a body is there, nor while this presentation's load runs (the queue no
        // longer holds its key then, so it would accept a second request).
        if (PluginPanelLayout.NeedsBodyLoad(chrome.Body.Content is not null, chrome.Presentation, chrome.LoadingPresentation))
        {
            var presentation = chrome.Presentation;
            var key = PluginPanelLayout.BodyLoadKey(panel);
            if (!_pluginBodyLoads.IsPending(key))
                _pluginBodyLoads.Request(key, () => LoadPluginPanelBodyAsync(
                    chrome, presentation, detached is not null, detached));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The toolbar button's action: hides the panel <paramref name="hostCommandId"/> toggles when it is shown (docked or
    /// detached), and shows it otherwise. A command that toggles no panel runs as a plugin command.
    /// </summary>
    internal Task TogglePluginPanelAsync(string hostCommandId)
    {
        if (PanelForCommand(hostCommandId) is not { } panel)
        {
            return context.RunCommandAsync(hostCommandId);
        }

        if (IsPluginPanelShown(panel))
        {
            HidePluginPanel();
            return Task.CompletedTask;
        }

        return ShowPluginPanelAsync(panel.PluginId, panel.PanelId);
    }

    /// <summary>Hides the shown panel, docked or detached, and drops its body: a hidden panel keeps no element.</summary>
    internal void HidePluginPanel()
    {
        var shown = _shownPluginPanel;
        _shownPluginPanel = null;
        if (shown is not null)
        {
            _pluginBodyLoads.Forget(PluginPanelLayout.BodyLoadKey(shown));
            if (_pluginPanelChromes.TryGetValue(PluginPanelLayout.Key(shown), out var chrome))
            {
                ReleasePluginPanelChrome(chrome);
            }
        }

        ClearPluginPanelRegions();
        if (_pluginPanelWindow is { } window)
        {
            // Cleared first, so the window's Closed handler finds nothing left to hide.
            _pluginPanelWindow = null;
            ReleasePluginPanelWindow(window);
            if (!window.IsClosed)
            {
                try
                {
                    window.Close();
                }
                catch (Exception exception)
                {
                    PluginIntegrationController.AppendPluginLog(window.Panel.PluginId, $"[warn] Closing panel '{window.Panel.PanelId}''s window failed: {exception.Message}");
                }
            }
        }

        PublishShownPluginPanel();
    }

    /// <summary>Hides the panel with this <see cref="PluginPanelLayout.StateKey"/> when it is the shown one; else nothing.</summary>
    private void HidePluginPanelIfShown(string stateKey)
    {
        if (_shownPluginPanel is { } shown && string.Equals(PluginPanelLayout.StateKey(shown), stateKey, StringComparison.Ordinal))
        {
            HidePluginPanel();
        }
    }

    /// <summary>
    /// Moves the docked, detachable panel into a new <see cref="PluginPanelWindow"/>, tracked by the plugin's window
    /// host. The docked body is dropped and the plugin is asked again with <c>Detached</c> true, because a WinUI element
    /// cannot move to another window.
    /// </summary>
    private Task DetachPluginPanelAsync()
    {
        if (DockedPluginPanel is not { Detachable: true } panel)
        {
            return Task.CompletedTask;
        }

        _pluginBodyLoads.Forget(PluginPanelLayout.BodyLoadKey(panel));
        if (_pluginPanelChromes.TryGetValue(PluginPanelLayout.Key(panel), out var docked))
        {
            ReleasePluginPanelChrome(docked);
        }

        ClearPluginPanelRegions();
        var stateKey = PluginPanelLayout.StateKey(panel);
        var window = new PluginPanelWindow(
            panel,
            () => _ = context.Actions.RunAsync("Plugin panel", DockPluginPanelAsync),
            () => HidePluginPanelIfShown(stateKey));
        window.Closed += (_, _) => OnPluginPanelWindowClosed(window);
        _pluginPanelWindow = window;
        PublishShownPluginPanel();

        // The current runtime's host. Before the plugin's first activation there may be none yet, or only the sealed one
        // of a retired runtime; the body load then tracks the window once the activation created the runtime's host.
        if (PluginWindowHostFor(panel.PluginId) is { IsSealed: false } host)
        {
            window.TrackedByHost = true;
            host.TrackHostWindow(window);
        }

        if (window.IsClosed)
        {
            return Task.CompletedTask;
        }

        window.Activate();
        _pluginBodyLoads.Request(PluginPanelLayout.BodyLoadKey(panel), () => LoadPluginPanelBodyAsync(window.Chrome, window.Chrome.Presentation, detached: true, window));
        return Task.CompletedTask;
    }

    /// <summary>Closes the detached panel's window and docks the panel again, with a new body (<c>Detached</c> false).</summary>
    private Task DockPluginPanelAsync()
    {
        if (_pluginPanelWindow is not { } window || _shownPluginPanel is not { } panel)
        {
            return Task.CompletedTask;
        }

        _pluginPanelWindow = null;
        _pluginBodyLoads.Forget(PluginPanelLayout.BodyLoadKey(panel));
        ReleasePluginPanelWindow(window);
        window.CloseForDock();

        var chrome = DockedPluginPanelChrome(panel);
        PlacePluginPanelChrome(chrome);
        PublishShownPluginPanel();
        var presentation = chrome.Presentation;
        _pluginBodyLoads.Request(PluginPanelLayout.BodyLoadKey(panel), () => LoadPluginPanelBodyAsync(chrome, presentation, detached: false));
        return Task.CompletedTask;
    }

    /// <summary>
    /// A panel window closed: by its Close button, the title-bar X, Alt+F4, the window host's teardown or the main
    /// window's close. Unless it closed for docking, that hides the panel.
    /// </summary>
    private void OnPluginPanelWindowClosed(PluginPanelWindow window)
    {
        ReleasePluginPanelWindow(window);
        if (window.ClosingForDock || !ReferenceEquals(window, _pluginPanelWindow))
        {
            return;
        }

        _pluginPanelWindow = null;
        try
        {
            HidePluginPanel();
        }
        catch (Exception exception)
        {
            // The main window may be closing too; its regions go with it.
            PluginIntegrationController.AppendPluginLog(window.Panel.PluginId, $"[warn] Hiding panel '{window.Panel.PanelId}' failed: {exception.Message}");
        }
    }

    // The plugin may still be activating when the main window closes. Its detached panel may
    // therefore have no runtime window host to close it yet.
    internal void CloseDetachedPanel()
    {
        if (_pluginPanelWindow is null) return;
        try
        {
            HidePluginPanel();
        }
        catch (Exception exception)
        {
            PluginIntegrationController.AppendPluginLog("host", $"[warn] Closing the plugin panel's window failed: {exception.Message}");
        }
    }

    /// <summary>Forgets every panel; part of stopping the plugins.</summary>
    internal void ClearPluginPanels()
    {
        try
        {
            HidePluginPanel();
            foreach (var chrome in _pluginPanelChromes.Values)
            {
                ReleasePluginPanelChrome(chrome);
                chrome.Removed = true;
            }
        }
        catch (Exception exception)
        {
            // The window may already be closing; the panels go with it.
            PluginIntegrationController.AppendPluginLog("host", $"[warn] Clearing the plugin panels failed: {exception.Message}");
        }

        _pluginPanelChromes.Clear();
        _pluginPanels = [];
        _shownPluginPanel = null;
        _pluginPanelWindow = null;
        _shownPluginPanelStateKey = null;
    }

    /// <summary>True when <paramref name="commandId"/> toggles the panel that is shown now, docked or detached.</summary>
    internal bool IsPluginPanelShownForCommand(string commandId) =>
        PanelForCommand(commandId) is { } panel && IsPluginPanelShown(panel);

    private bool IsPluginPanelShown(PluginPanel panel) =>
        _shownPluginPanel is { } shown
        && string.Equals(PluginPanelLayout.StateKey(shown), PluginPanelLayout.StateKey(panel), StringComparison.Ordinal);

    private static bool IsRightPluginPanel(PluginPanel panel) =>
        string.Equals(panel.Placement, PluginPanelRightPlacement, StringComparison.Ordinal);

    private PluginPanelChrome DockedPluginPanelChrome(PluginPanel panel)
    {
        var key = PluginPanelLayout.Key(panel);
        if (!_pluginPanelChromes.TryGetValue(key, out var chrome))
        {
            var stateKey = PluginPanelLayout.StateKey(panel);
            chrome = PluginPanelChrome.Create(
                panel,
                detached: false,
                () => _ = context.Actions.RunAsync("Plugin panel", DetachPluginPanelAsync),
                () => HidePluginPanelIfShown(stateKey));
            _pluginPanelChromes[key] = chrome;
        }

        return chrome;
    }

    /// <summary>Ends the chrome's presentation: a body load still running for it is dropped, and its body is emptied.</summary>
    private static void ReleasePluginPanelChrome(PluginPanelChrome chrome)
    {
        chrome.Presentation++;
        chrome.Body.Content = null;
    }

    private static void ReleasePluginPanelWindow(PluginPanelWindow window)
    {
        window.Chrome.Removed = true;
        window.Chrome.Presentation++;
        try
        {
            window.Chrome.Body.Content = null;
        }
        catch (Exception)
        {
            // The window's content is already gone, and the body with it.
        }
    }

    private void PlacePluginPanelChrome(PluginPanelChrome chrome)
    {
        ClearPluginPanelRegions();
        if (IsRightPluginPanel(chrome.Panel))
        {
            views.RightRegion.Child = chrome.Root;
        }
        else
        {
            views.BottomHost.Child = chrome.Root;
        }

        ApplyPluginPanelLayout();
    }

    private void ClearPluginPanelRegions()
    {
        views.RightRegion.Child = null;
        views.BottomHost.Child = null;
        ApplyPluginPanelLayout();
    }

    /// <summary>Sizes and shows the region of the docked panel, and collapses the other (both when none is docked).</summary>
    private void ApplyPluginPanelLayout()
    {
        var docked = DockedPluginPanel;
        var right = docked is not null && IsRightPluginPanel(docked) && views.RightRegion.Child is not null;
        var bottom = docked is not null && !IsRightPluginPanel(docked) && views.BottomHost.Child is not null;

        views.RightGripColumn.Width = new GridLength(right ? PluginPanelGripWidth : 0);
        views.RightColumn.Width = new GridLength(right ? CurrentPluginPanelRightWidth() : 0);
        views.RightGrip.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
        views.RightRegion.Visibility = right ? Visibility.Visible : Visibility.Collapsed;

        views.BottomRegion.Height = bottom ? CurrentPluginPanelBottomHeight() : double.NaN;
        views.BottomRegion.Visibility = bottom ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The docked right panel's width: the saved width, clamped to the space beside the panes.</summary>
    internal double CurrentPluginPanelRightWidth() => PluginPanelLayout.ClampRightWidth(
        context.Workspace()?.Settings.PluginPanelRightWidth ?? PluginPanelLayout.RightDefaultWidth,
        views.PanesAndPanelGrid.ActualWidth);

    /// <summary>The docked bottom panel's height: the saved height, clamped to the file pane area.</summary>
    internal double CurrentPluginPanelBottomHeight() => PluginPanelLayout.ClampBottomHeight(
        context.Workspace()?.Settings.PluginPanelBottomHeight ?? PluginPanelLayout.BottomDefaultHeight,
        views.FilePaneShell.ActualHeight);

    internal void OnPluginPanelHostSizeChanged()
    {
        if (DockedPluginPanel is not null)
        {
            ApplyPluginPanelLayout();
        }
    }

    /// <summary>
    /// Grows (positive) or shrinks the docked panel by <paramref name="delta"/> pixels, clamped by
    /// <see cref="PluginPanelLayout"/>, and writes the size to <see cref="UiSettings"/> (saved by the caller). The one
    /// code path the grips' drag and the UI smoke use.
    /// </summary>
    internal void ResizePluginPanelBy(double delta)
    {
        if (DockedPluginPanel is not { } panel || context.Workspace() is not { } workspace || !double.IsFinite(delta))
        {
            return;
        }

        var settings = workspace.Settings;
        if (IsRightPluginPanel(panel))
        {
            settings.PluginPanelRightWidth = UiSettings.NormalizePluginPanelRightWidth(
                PluginPanelLayout.ClampRightWidth(CurrentPluginPanelRightWidth() + delta, views.PanesAndPanelGrid.ActualWidth));
        }
        else
        {
            settings.PluginPanelBottomHeight = UiSettings.NormalizePluginPanelBottomHeight(
                PluginPanelLayout.ClampBottomHeight(CurrentPluginPanelBottomHeight() + delta, views.FilePaneShell.ActualHeight));
        }

        ApplyPluginPanelLayout();
    }

    private double CurrentPluginPanelSize(PluginPanel panel) =>
        IsRightPluginPanel(panel) ? CurrentPluginPanelRightWidth() : CurrentPluginPanelBottomHeight();

    /// <summary>The pointer's position along the docked panel's resize axis: x for a right panel, y for a bottom one.</summary>
    private double PluginPanelGripPosition(PointerRoutedEventArgs e, PluginPanel panel) =>
        IsRightPluginPanel(panel)
            ? e.GetCurrentPoint(views.PanesAndPanelGrid).Position.X
            : e.GetCurrentPoint(views.FilePaneShell).Position.Y;

    internal void OnPluginPanelGripPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_pluginPanelGripDragging || DockedPluginPanel is not { } panel || sender is not UIElement grip
            || !grip.CapturePointer(e.Pointer))
        {
            return;
        }

        _pluginPanelGripDragging = true;
        _pluginPanelGripMoved = false;
        _pluginPanelGripStartPosition = PluginPanelGripPosition(e, panel);
        _pluginPanelGripStartSize = CurrentPluginPanelSize(panel);
        e.Handled = true;
    }

    internal void OnPluginPanelGripMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pluginPanelGripDragging || DockedPluginPanel is not { } panel)
        {
            return;
        }

        // The panel sits right of or below its grip, so moving the pointer left or up makes it larger.
        var requested = _pluginPanelGripStartSize + (_pluginPanelGripStartPosition - PluginPanelGripPosition(e, panel));
        var before = CurrentPluginPanelSize(panel);
        ResizePluginPanelBy(requested - before);
        if (Math.Abs(CurrentPluginPanelSize(panel) - before) > 0.5)
        {
            _pluginPanelGripMoved = true;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Ends a grip drag: on release, and on <c>PointerCanceled</c> and <c>PointerCaptureLost</c> (Alt+Tab, a touch
    /// cancel), which MainWindow.xaml wires here too, so a drag never stays on after the grip lost the pointer.
    /// </summary>
    internal async Task OnPluginPanelGripReleasedAsync(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _pluginPanelGripDragging;
        _pluginPanelGripDragging = false;
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        var workspace = context.Workspace();
        if (wasDragging && _pluginPanelGripMoved && workspace is not null)
        {
            await workspace.SaveUiSettingsAsync();
        }
    }

    /// <summary>A double-tap on a grip resets the docked panel to its default size.</summary>
    internal async Task OnPluginPanelGripDoubleTappedAsync(DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (DockedPluginPanel is not { } panel || context.Workspace() is not { } workspace)
        {
            return;
        }

        if (IsRightPluginPanel(panel))
        {
            workspace.Settings.PluginPanelRightWidth = PluginPanelLayout.RightDefaultWidth;
        }
        else
        {
            workspace.Settings.PluginPanelBottomHeight = PluginPanelLayout.BottomDefaultHeight;
        }

        ApplyPluginPanelLayout();
        await workspace.SaveUiSettingsAsync();
    }

    /// <summary>
    /// Publishes the shown panel's state for <see cref="IPluginPanels.IsVisible"/> and recomputes the toolbar's
    /// visibility: a panel toggle with a <c>when</c> stays visible while its panel is shown, so showing or hiding a panel
    /// can show or hide its button, not only redraw it as a toggle. That pass redraws the toggles too.
    /// </summary>
    private void PublishShownPluginPanel()
    {
        _shownPluginPanelStateKey = _shownPluginPanel is { } shown ? PluginPanelLayout.StateKey(shown) : null;
        RefreshToolbarVisibility();
    }

    /// <summary>Redraws each panel's generated toolbar button as a toggle, after a panel was shown or hidden.</summary>
    internal void RefreshPluginPanelToggleButtons()
    {
        foreach (var pair in toolbarActions)
        {
            if (pair.Value is Button button)
            {
                ApplyPluginPanelToggleChrome(button, pair.Key);
            }
        }
    }

    /// <summary>
    /// Draws the toolbar button of <paramref name="commandId"/> as its panel's toggle: "Hide &lt;title&gt;" and the
    /// selected background while the panel is shown, else "Show &lt;title&gt;". Nothing for a command that toggles no
    /// panel. <c>ConfigureToolbarButton</c> calls it last, so a toolbar rebuild or chrome refresh keeps the toggle.
    /// </summary>
    internal void ApplyPluginPanelToggleChrome(Button button, string commandId)
    {
        if (PanelForCommand(commandId) is { } panel)
        {
            SetToggleChromeState(button, IsPluginPanelShown(panel), "Hide " + panel.Title, "Show " + panel.Title);
        }
    }

    /// <summary>
    /// Loads a panel's body once per presentation: activates the plugin and calls its <see cref="IPanelProvider"/> on
    /// the UI thread. Runs from the body-load queue, never inline. A body that arrives after its presentation ended is
    /// dropped; a failure shows in the body.
    /// </summary>
    private async Task LoadPluginPanelBodyAsync(PluginPanelChrome chrome, int presentation, bool detached, PluginPanelWindow? window = null)
    {
        if (context.Manager() is not { } manager)
        {
            return;
        }

        bool Current() => !chrome.Removed && chrome.Presentation == presentation && ReferenceEquals(manager, context.Manager());
        if (!Current()
            || !PluginPanelLayout.NeedsBodyLoad(chrome.Body.Content is not null, presentation, chrome.LoadingPresentation))
        {
            // Ended, or this presentation already has its body or a load running for it.
            return;
        }

        var panel = chrome.Panel;
        chrome.LoadingPresentation = presentation;
        try
        {
            var element = await manager.CreatePanelAsync(
                panel.PluginId,
                panel.PanelId,
                detached,
                context.Token());
            if (!Current() || chrome.Body.Content is not null)
            {
                return;
            }

            if (window is { TrackedByHost: false, IsClosed: false })
            {
                // The activation created the runtime, and with it the window host that teardown closes.
                window.TrackedByHost = true;
                PluginWindowHostFor(panel.PluginId)?.TrackHostWindow(window);
                if (window.IsClosed || !Current())
                {
                    return;
                }
            }

            // ValidateUiElement accepted it, so it is a FrameworkElement.
            chrome.Body.Content = element;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            PluginIntegrationController.AppendPluginLog(panel.PluginId, $"[error] Panel '{panel.PanelId}' could not be loaded: {exception.Message}");
            if (!Current())
            {
                return;
            }

            var failure = new TextBlock
            {
                Text = $"This panel could not be loaded: {exception.Message}",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12),
            };
            if (context.ChromeStyle("SfEmptyHintStyle") is { } hintStyle)
            {
                failure.Style = hintStyle;
            }

            AutomationProperties.SetAutomationId(failure, AutomationProperties.GetAutomationId(chrome.Root) + ".Error");
            chrome.Body.Content = failure;
        }
        finally
        {
            // Only this load's mark: a later presentation's load may have started while this one awaited.
            if (chrome.LoadingPresentation == presentation)
            {
                chrome.LoadingPresentation = null;
            }
        }
    }

    /// <summary>A plugin panel service for <c>IPluginHost.Panels</c>; one per plugin runtime (<c>PanelsFor</c>).</summary>
    internal IPluginPanels CreatePluginPanels(string pluginId) =>
        new PluginPanelsService(this, context.Dispatcher, pluginId, PluginWindowHostFor(pluginId), openProviderPane);

    // WindowsFor precedes PanelsFor when the manager creates a runtime. An enabled replacement can
    // have the same plugin and panel IDs as its predecessor, but it always has a new window host.
    private bool IsCurrentRuntime(string pluginId, PluginWindowHost? runtime) =>
        runtime is { IsSealed: false } && ReferenceEquals(PluginWindowHostFor(pluginId), runtime);

    /// <summary>
    /// <see cref="IPluginPanels"/> for one plugin, callable from any thread. <see cref="ShowAsync"/> and
    /// <see cref="Hide"/> are always queued to the window's thread, never run inline, so a plugin calling them from a
    /// command, a provider or a decoration request never re-enters a host pass.
    /// </summary>
    private sealed class PluginPanelsService(PluginPanelHost host, DispatcherQueue dispatcher, string pluginId,
        PluginWindowHost? runtime, Action<string, IPluginFileSession> openPane) : IPluginPanels, IPluginFilePanes
    {
        private void EnsureCurrent()
        {
            if (!host.IsCurrentRuntime(pluginId, runtime))
                throw new InvalidOperationException("The plugin that requested this panel is no longer active.");
        }

        public Task OpenFilePaneAsync(IPluginFileSession session, CancellationToken ct) =>
            PluginUiDispatch.EnqueueAsync(dispatcher, () =>
            {
                ct.ThrowIfCancellationRequested();
                EnsureCurrent();
                openPane(pluginId, session);
                return Task.FromResult(true);
            });

        /// <summary>Completes once the panel is shown; fails for a panel the plugin does not declare or is not enabled.</summary>
        public Task ShowAsync(string panelId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(panelId);
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled(ct);
            }

            return PluginUiDispatch.EnqueueAsync(dispatcher, async () =>
            {
                ct.ThrowIfCancellationRequested();
                EnsureCurrent();
                await host.ShowPluginPanelAsync(pluginId, panelId);
                return true;
            });
        }

        /// <summary>Hides the panel if it is the shown one; nothing when another panel is shown.</summary>
        public void Hide(string panelId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(panelId);
            var stateKey = pluginId + ":" + panelId;
            dispatcher.TryEnqueue(() =>
            {
                if (host.IsCurrentRuntime(pluginId, runtime)) host.HidePluginPanelIfShown(stateKey);
            });
        }

        public bool IsVisible(string panelId) =>
            host.IsCurrentRuntime(pluginId, runtime)
            && string.Equals(host._shownPluginPanelStateKey, pluginId + ":" + panelId, StringComparison.Ordinal);
    }
}
