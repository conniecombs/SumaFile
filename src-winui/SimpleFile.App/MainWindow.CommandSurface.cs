using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, FrameworkElement> _primaryToolbarActionElements = new(StringComparer.Ordinal);
    private string? _appliedPrimaryToolbarSignature;

    private void ApplyCommandSurfaceLayout()
    {
        var layout = _workspace?.Settings.CommandSurface ?? CommandSurfaceLayout.CreateDefault();
        var signature = layout.ToolbarDisplayMode;
        var showLabels = layout.ToolbarDisplayMode == ToolbarActionCatalog.IconAndLabelDisplayMode;
        if (string.Equals(_appliedPrimaryToolbarSignature, signature, StringComparison.Ordinal)
            && _primaryToolbarActionElements.Count > 0)
        {
            ApplyPrimaryToolbarOverflow();
            return;
        }

        _appliedPrimaryToolbarSignature = signature;
        _primaryToolbarActionElements.Clear();
        PrimaryActionsHost.Children.Clear();

        // File actions live in the classic menus. Keep plugin pins and hidden
        // preferences intact for the Plugins menu and a v2 round trip.
        foreach (var id in ClassicNavigation.Controls)
        {
            if (ToolbarActionCatalog.Find(id) is not { } action)
            {
                continue;
            }

            var button = id == ToolbarOverflowPlanner.DualPane ? DualPaneButton : PrimaryViewButton;
            ConfigureToolbarButton(button, action, showLabels);
            AddPrimaryToolbarElement(id, button);
        }

        ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow);
        ApplyPrimaryToolbarOverflow();
    }

    private void AttachCommandCatalogEvents()
    {
        ToolbarActionCatalog.Changed -= OnToolbarActionCatalogChanged;
        ToolbarActionCatalog.Changed += OnToolbarActionCatalogChanged;
    }

    private void DetachCommandCatalogEvents()
    {
        ToolbarActionCatalog.Changed -= OnToolbarActionCatalogChanged;
    }

    // Plugin toolbar actions came or went: rebuild the toolbar from the layout (raised on any thread).
    private void OnToolbarActionCatalogChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pluginIntegration.IsClosing && _workspace is not null)
            {
                ApplyCommandSurfaceLayout();
            }
        });
    }

    private IReadOnlyList<string> CurrentPrimaryToolbarActionOrder()
    {
        var layout = _workspace?.Settings.CommandSurface ?? CommandSurfaceLayout.CreateDefault();
        return layout.VisiblePrimaryActionIds();
    }

    private void AddPrimaryToolbarElement(string id, FrameworkElement element)
    {
        if (element.Parent is Panel parent)
        {
            parent.Children.Remove(element);
        }

        element.Tag = id;
        _primaryToolbarActionElements[id] = element;
        PrimaryActionsHost.Children.Add(element);
    }

    private void ConfigureToolbarButton(Button button, ToolbarAction action, bool showLabels)
    {
        var displayLabel = action.Label;
        var tooltipLabel = action.Id == ToolbarOverflowPlanner.DualPane
            ? (_workspace?.DualPaneEnabled == true ? "Close right pane" : "Open second pane")
            : displayLabel;
        // Keep the icon and label when only the command state changes.
        var unchanged = showLabels
            ? button.Content is StackPanel { Children.Count: 2 } panel
                && panel.Children[0] is FontIcon icon && icon.Glyph == action.IconGlyph
                && panel.Children[1] is TextBlock text && text.Text == displayLabel
            : button.Content is FontIcon glyph && glyph.Glyph == action.IconGlyph;
        if (!unchanged) button.Content = CreateToolbarButtonContent(action, showLabels, displayLabel);
        button.MinWidth = 30;
        button.MinHeight = 30;
        button.Height = 30;
        button.Width = showLabels
            ? ToolbarActionCatalog.WidthFor(action.Id, ToolbarActionCatalog.IconAndLabelDisplayMode)
            : 30;
        button.Padding = showLabels ? new Thickness(9, 0, 10, 0) : new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, tooltipLabel);
        ToolTipService.SetToolTip(button, WithShortcutSuffix(tooltipLabel, action.Id));
    }

    private string? CrossPaneUnavailableText(string commandId)
    {
        var verb = commandId switch
        {
            "copy-to-pane" => "Copy",
            "move-to-pane" => "Move",
            _ => null,
        };
        if (verb is null)
        {
            return null;
        }

        if (commandId == "copy-to-pane" && _workspace?.DualPaneEnabled == false && ActiveProvider != null) return null;
        var dualPaneEnabled = _workspace?.DualPaneEnabled == true;
        var otherPaneHasPath = !string.IsNullOrEmpty(_workspace?.OtherPanePath());
        return dualPaneEnabled && otherPaneHasPath
            ? null
            : $"{WithShortcutSuffix("Open the second pane", "dual-pane")} to {verb.ToLowerInvariant()} there";
    }

    private static object CreateToolbarButtonContent(ToolbarAction action, bool showLabels, string displayLabel)
    {
        var icon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 14,
            Glyph = action.IconGlyph,
        };

        if (!showLabels)
        {
            return icon;
        }

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                icon,
                new TextBlock
                {
                    Text = displayLabel,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 140,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
    }

    private void RefreshPrimaryToolbarActionChrome(bool showLabels)
    {
        foreach (var pair in _primaryToolbarActionElements)
        {
            if (pair.Value is Button button && ToolbarActionCatalog.Find(pair.Key) is { } action)
            {
                ConfigureToolbarButton(button, action, showLabels);
            }
        }
    }

    private void ApplyPrimaryToolbarCommandVisibility(IReadOnlySet<string> overflowed)
    {
        foreach (var (id, button) in _primaryToolbarActionElements)
            SetOverflowVisible(button, !overflowed.Contains(id));
    }

    private bool HasVisiblePrimaryToolbarAction() =>
        _primaryToolbarActionElements.Values.Any(button => button.Visibility == Visibility.Visible);
}
