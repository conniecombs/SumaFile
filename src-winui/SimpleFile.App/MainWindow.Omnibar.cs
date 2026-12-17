using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private OmnibarMode _omnibarMode = OmnibarMode.Navigate;
    private bool _omnibarFocused;
    private bool _syncingOmnibar;
    private bool _omnibarKeepTypedText;
    private PaneId? _omnibarTrackedPane;
    private string? _omnibarTrackedPath;

    /// <summary>Path-mode placeholder and the box tooltip: the prefix hint is permanent.</summary>
    private const string OmnibarPrefixHint = "Path, or >command ?search ~filter";

    private void OnOmnibarGotFocus(object sender, RoutedEventArgs e)
    {
        _omnibarFocused = true;
        _omnibarKeepTypedText = false;
    }

    private void OnOmnibarLostFocus(object sender, RoutedEventArgs e)
    {
        _omnibarFocused = false;
        if (!_acceptingPathSuggestion)
        {
            HideSuggestions(OmnibarInput);
        }

        if (IsOmnibarModeButtonFocused())
        {
            // A mode toggle took focus; keep what the user typed so the switch can carry it.
            _omnibarKeepTypedText = true;
            return;
        }

        SyncOmnibarFromWorkspace(force: true);
    }

    private bool IsOmnibarModeButtonFocused()
    {
        if (Content?.XamlRoot is not { } root)
        {
            return false;
        }

        var focused = FocusManager.GetFocusedElement(root);
        return ReferenceEquals(focused, OmnibarPathModeButton)
            || ReferenceEquals(focused, OmnibarSearchModeButton)
            || ReferenceEquals(focused, OmnibarFilterModeButton)
            || ReferenceEquals(focused, OmnibarCommandModeButton);
    }

    private void OnOmnibarModeRequested(object? sender, OmnibarMode mode)
    {
        SetOmnibarMode(mode, focus: true);
    }

    private async void OnSearchPc(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync("Search this PC", () => FindEverywhereAsync(OmnibarInput.Text));

    private async void OnOmnibarExecuteClick(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync("Omnibar", ExecuteOmnibarAsync);
    }

    private async void OnOmnibarKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            HideSuggestions(OmnibarInput);
            if (_omnibarMode == OmnibarMode.Filter && IsKeyDown(VirtualKey.Control))
            {
                await RunUiActionAsync("Folder filters", () => OpenFolderFiltersAsync());
                return;
            }
            if (_omnibarMode == OmnibarMode.Search && IsKeyDown(VirtualKey.Control))
            {
                await RunUiActionAsync("Search this PC", () => FindEverywhereAsync(OmnibarInput.Text));
                return;
            }
            await RunUiActionAsync("Omnibar", ExecuteOmnibarAsync);
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            HideSuggestions(OmnibarInput);
            if (_omnibarMode == OmnibarMode.Filter) _workspace?.SetFilterQuery(ActiveUiPane, "");
            SyncOmnibarFromWorkspace(force: true);
            OmnibarInput.SelectAll();
        }
    }

    private void SetOmnibarMode(OmnibarMode mode, bool focus)
    {
        var typed = PreserveTypedOmnibarText();
        _omnibarKeepTypedText = false;
        _omnibarMode = mode;
        ApplyOmnibarModeButtons();
        SyncOmnibarFromWorkspace(force: true);
        if (typed is not null)
        {
            OmnibarInput.Text = typed;
        }

        if (focus)
        {
            OmnibarInput.Focus(FocusState.Programmatic);
            if (typed is null)
            {
                OmnibarInput.SelectAll();
            }
            else
            {
                OmnibarInput.SelectionStart = typed.Length;
            }
        }
    }

    /// <summary>
    /// Text the user has typed into the focused omnibar that differs from the current mode's
    /// synced value, so a mode switch carries it over instead of discarding it.
    /// </summary>
    private string? PreserveTypedOmnibarText()
    {
        if (_workspace is null || !(_omnibarFocused || _omnibarKeepTypedText))
        {
            return null;
        }

        var typed = OmnibarInput.Text;
        if (string.IsNullOrEmpty(typed) || string.Equals(typed, SyncedOmnibarTextFor(_omnibarMode), StringComparison.Ordinal))
        {
            return null;
        }

        return typed;
    }

    private string SyncedOmnibarTextFor(OmnibarMode mode) => mode switch
    {
        OmnibarMode.Search => _search?.Query ?? "",
        OmnibarMode.Filter => _workspace?.FilterQueryFor(ActiveUiPane) ?? "",
        OmnibarMode.Command => "",
        _ => _workspace?.Active.Path ?? "",
    };

    /// <summary>
    /// Filter mode applies as the user types, like the old filter box did. The other modes offer suggestions for
    /// what is typed: folders for a path, commands after <c>&gt;</c> or in command mode.
    /// </summary>
    private void OnOmnibarTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingOmnibar || _applyingWorkspace || !_omnibarFocused)
        {
            return;
        }

        _ = UpdateOmnibarSuggestionsAsync();
        if (_omnibarMode == OmnibarMode.Filter)
        {
            _workspace?.SetFilterQuery(ActiveUiPane, OmnibarInput.Text);
        }
    }

    private void FocusOmnibar(OmnibarMode mode)
    {
        SetOmnibarMode(mode, focus: true);
    }

    private async Task ExecuteOmnibarAsync()
    {
        if (_workspace is null)
        {
            return;
        }

        var workspace = _workspace;
        var activePane = workspace.Active;
        var navigation = activePane.NavigationToken;
        var text = OmnibarInput.Text;
        var mode = _omnibarMode;
        string? unresolved = null;
        var intent = OmnibarIntentParser.Parse(text, mode, activePane.Path, candidate =>
        {
            if (activePane.Entries.Any(entry => entry.IsDir && PathRules.PathsEqual(entry.Path, candidate))) return true;
            unresolved = candidate;
            return false;
        });
        if (unresolved is { } path)
        {
            // A relative name may be a folder outside the resident pages. A mapped
            // drive or cloud provider can stall even when Windows labels it local.
            var exists = await PathProbe.Shared.ReadAsync(path, () => System.IO.Directory.Exists(path), TimeSpan.FromSeconds(3));
            if (_workspace != workspace || workspace.Active != activePane || activePane.NavigationToken != navigation
                || OmnibarInput.Text != text || mode != _omnibarMode) return;
            if (exists) intent = new OmnibarIntent(OmnibarIntentKind.Navigate, path);
        }
        switch (intent.Kind)
        {
            case OmnibarIntentKind.Navigate:
                if (!string.IsNullOrWhiteSpace(intent.Value))
                {
                    SetOmnibarMode(OmnibarMode.Navigate, focus: false);
                    await _workspace.NavigatePaneAsync(ActiveUiPane, intent.Value);
                }

                break;
            case OmnibarIntentKind.Search:
                SetOmnibarMode(OmnibarMode.Search, focus: false);
                if (_search is not null)
                {
                    _search.Query = intent.Value;
                }

                await StartSearchAsync(ActiveUiPane);
                break;
            case OmnibarIntentKind.Filter:
                SetOmnibarMode(OmnibarMode.Filter, focus: false);
                _workspace.SetFilterQuery(ActiveUiPane, intent.Value);
                SetStatusText(string.IsNullOrWhiteSpace(intent.Value)
                    ? "Filter cleared"
                    : $"Filtering current folder for \"{intent.Value}\"");
                break;
            case OmnibarIntentKind.Command:
                await ExecuteOmnibarCommandAsync(intent.Value);
                break;
        }

        // e.g. "No folder named 'X' here. Filtering instead."
        if (intent.StatusMessage is { Length: > 0 } statusMessage)
        {
            SetStatusText(statusMessage);
        }

        SyncOmnibarFromWorkspace(force: true);
    }

    private async Task ExecuteOmnibarCommandAsync(string query)
    {
        var matches = OmnibarIntentParser.FilterCommands(query);
        var command = matches.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Label, query, StringComparison.OrdinalIgnoreCase))
            ?? (matches.Count == 1 ? matches[0] : null);

        if (command is null)
        {
            OpenCommandPalette(query);
            return;
        }

        SetOmnibarMode(OmnibarMode.Command, focus: false);
        await RunAppCommandAsync(command.Id);
    }

    private void SyncOmnibarFromWorkspace(bool force = false)
    {
        if (_workspace is null || _syncingOmnibar)
        {
            return;
        }

        var previousPath = _omnibarTrackedPath;
        if (ResetOmnibarModeAfterNavigation())
        {
            // SetOmnibarMode already re-synced the box for Navigate mode.
            return;
        }

        // Follow navigation when the address still shows the previous path. Preserve
        // an unfinished edit even if a keyboard shortcut changes panes or tabs.
        var follow = !force && _omnibarFocused && _omnibarMode == OmnibarMode.Navigate
            && previousPath is not null && previousPath != _omnibarTrackedPath && OmnibarInput.Text == previousPath;
        if (!force && _omnibarFocused && !follow) return;

        _syncingOmnibar = true;
        try
        {
            ApplyOmnibarModeButtons();
            var value = SyncedOmnibarTextFor(_omnibarMode);
            if (OmnibarInput.Text != value) OmnibarInput.Text = value;
            if (follow)
            {
                HideSuggestions(OmnibarInput);
                OmnibarInput.SelectAll();
            }
#if DEBUG
            _workspace.Navigator.Timing?.Invoke("address");
#endif
            OmnibarInput.PlaceholderText = _omnibarMode switch
            {
                OmnibarMode.Search => "Find in folder",
                OmnibarMode.Filter => "Name, *.jpg or size:>1MiB",
                OmnibarMode.Command => "Type a command",
                _ => OmnibarPrefixHint,
            };
            PrimaryToolbarPanel.RefreshPathCaption();
            var existing = ToolTipService.GetToolTip(OmnibarInput);
            if (_omnibarMode == OmnibarMode.Navigate && value.Length != 0)
            {
                var tip = value + "\n" + OmnibarPrefixHint;
                if (!Equals(existing, tip)) ToolTipService.SetToolTip(OmnibarInput, tip);
            }
            else if (_omnibarMode == OmnibarMode.Filter)
            {
                const string hint = "Filter by name or mask, such as *.jpg;*.png;!draft*\nCtrl+Enter opens saved filters. Escape clears the filter.";
                if (!Equals(existing, hint)) ToolTipService.SetToolTip(OmnibarInput, hint);
            }
            else if (!Equals(existing, OmnibarPrefixHint))
                ToolTipService.SetToolTip(OmnibarInput, OmnibarPrefixHint);
        }
        finally
        {
            _syncingOmnibar = false;
        }
    }

    /// <summary>
    /// A search or filter ends when the active pane navigates elsewhere: return the omnibar to
    /// Path mode. Switching the active pane alone is not navigation.
    /// </summary>
    private bool ResetOmnibarModeAfterNavigation()
    {
        if (_workspace is null)
        {
            return false;
        }

        var pane = _workspace.ActivePane;
        var path = _workspace.Active.Path ?? "";
        var navigated = _omnibarTrackedPane == pane
            && _omnibarTrackedPath is not null
            && !string.Equals(_omnibarTrackedPath, path, StringComparison.OrdinalIgnoreCase);
        _omnibarTrackedPane = pane;
        _omnibarTrackedPath = path;
        if (!navigated || _omnibarMode is not (OmnibarMode.Search or OmnibarMode.Filter))
        {
            return false;
        }

        SetOmnibarMode(OmnibarMode.Navigate, focus: false);
        return true;
    }

    private void ApplyOmnibarModeButtons()
    {
        OmnibarPathModeButton.IsChecked = _omnibarMode == OmnibarMode.Navigate;
        OmnibarSearchModeButton.IsChecked = _omnibarMode == OmnibarMode.Search;
        OmnibarFilterModeButton.IsChecked = _omnibarMode == OmnibarMode.Filter;
        OmnibarCommandModeButton.IsChecked = _omnibarMode == OmnibarMode.Command;

        // Search mode exposes the content-search toggle and the cancel button beside Run.
        var searching = _omnibarMode == OmnibarMode.Search;
        PrimaryToolbarPanel.Everywhere.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        ContentSearchButton.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchCancelButton.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        var filtering = _omnibarMode == OmnibarMode.Filter;
        PrimaryToolbarPanel.FolderFilters.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
        OmnibarInput.Padding = new Thickness(116, 4, searching ? 121 : filtering ? 63 : 34, 4);
    }
}
