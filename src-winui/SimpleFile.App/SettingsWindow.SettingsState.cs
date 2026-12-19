using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

public sealed partial class SettingsWindow
{
    public string Theme => ((ComboBoxItem?)ThemeComboBox.SelectedItem)?.Tag?.ToString() ?? "System";
    public string DefaultView => ((ComboBoxItem?)DefaultViewComboBox.SelectedItem)?.Tag?.ToString() ?? "details";
    public int DefaultIconSize => UiSettings.NormalizeIconSize((int)Math.Round(DefaultIconSizeSlider.Value));
    public string ColumnPreset => ((ComboBoxItem?)ColumnPresetComboBox.SelectedItem)?.Tag?.ToString() ?? "default";
    public bool ShowHidden => ShowHiddenSwitch.IsOn;
    public bool SidebarVisible => ShowSideMenuSwitch.IsOn;
    public bool ShowQuickAccess => ShowQuickAccessSwitch.IsOn;
    public bool ShowFolderTree => ShowFolderTreeSwitch.IsOn;
    public bool ShowBookmarks => ShowBookmarksSwitch.IsOn;
    public bool ShowRecentLocations => ShowRecentSwitch.IsOn;
    public bool ShowSmartFolders => ShowSmartFoldersSwitch.IsOn;
    public bool ShowTags => ShowTagsSwitch.IsOn;
    public nint OwnerHwnd { get; set; }
    public Func<Task>? ClearRecentHistoryAction { get; set; }

    public void ApplyTo(UiSettings settings)
    {
        settings.Theme = UiSettings.NormalizeTheme(Theme);
        settings.DefaultView = UiSettings.NormalizeDefaultView(DefaultView);
        settings.DefaultIconSize = UiSettings.NormalizeIconSize(DefaultIconSize);
        var previousPreset = settings.ColumnPreset;
        settings.ColumnPreset = UiSettings.NormalizeColumnPreset(ColumnPreset);
        // Settings is a global default: apply the chosen preset to both panes. A new preset replaces the column
        // sets the user picked in the panes' own menus; an unchanged one leaves them alone.
        settings.SecondaryColumnPreset = settings.ColumnPreset;
        if (!string.Equals(previousPreset, settings.ColumnPreset, StringComparison.Ordinal))
        {
            settings.VisibleColumns = [];
            settings.SecondaryVisibleColumns = [];
        }
        settings.ShowHidden = ShowHiddenSwitch.IsOn;
        settings.ConfirmDelete = ConfirmDeleteSwitch.IsOn;
        settings.KeepFoldersOnTop = KeepFoldersOnTopSwitch.IsOn;
        settings.StartLocation = UiSettings.NormalizeStartLocation(
            ((ComboBoxItem?)StartLocationComboBox.SelectedItem)?.Tag?.ToString());
        settings.CustomPath = CustomPathBox.Text.Trim();
        settings.OpenInNewTab = OpenInNewTabSwitch.IsOn;
        if (FirstSideButton.SelectedIndex >= 0 && SecondSideButton.SelectedIndex >= 0
            && MiddleButtonFolder.SelectedIndex >= 0 && BlankDoubleClick.SelectedIndex >= 0)
        {
            settings.Mouse = new MouseBindings((PaneGesture)FirstSideButton.SelectedIndex, (PaneGesture)SecondSideButton.SelectedIndex,
                (FolderGesture)MiddleButtonFolder.SelectedIndex, (PaneGesture)BlankDoubleClick.SelectedIndex);
        }
        settings.PreviewRenderHtml = PreviewRenderHtmlSwitch.IsOn;
        settings.PreviewVideoPlaybackEnabled = PreviewVideoPlaybackSwitch.IsOn;
        settings.PreviewAutoCollapse = PreviewAutoCollapseSwitch.IsOn;
        settings.SidebarVisible = ShowSideMenuSwitch.IsOn;
        settings.ShowQuickAccess = ShowQuickAccessSwitch.IsOn;
        settings.ShowFolderTree = ShowFolderTreeSwitch.IsOn;
        settings.ShowBookmarks = ShowBookmarksSwitch.IsOn;
        settings.ShowRecentLocations = ShowRecentSwitch.IsOn;
        settings.ShowSmartFolders = ShowSmartFoldersSwitch.IsOn;
        settings.ShowTags = ShowTagsSwitch.IsOn;
        settings.ShowFolderSizes = ShowFolderSizesSwitch.IsOn;
        settings.SingleClickOpen = SingleClickOpenSwitch.IsOn;
        settings.NaturalSort = NaturalSortSwitch.IsOn;
        settings.SizeFormat = UiSettings.NormalizeSizeFormat(((ComboBoxItem?)SizeFormatComboBox.SelectedItem)?.Tag?.ToString());
        settings.DateFormat = UiSettings.NormalizeDateFormat(((ComboBoxItem?)DateFormatComboBox.SelectedItem)?.Tag?.ToString());
        settings.ShortcutOverrides = CurrentShortcutOverrides();
        var surface = CurrentCommandSurfaceLayout();
        if (!_toolbarOffersReset && settings.CommandSurface is { } current)
        {
            // Carries the current layout's offers, so saving never offers again an item the user removed. An offer a
            // plugin made while Settings was open also keeps its item, which the editor's rows never had. After Reset
            // the offers are dropped on purpose, and the enabled plugins offer their items again.
            surface.MergeOffersFrom(current, _toolbarBaseline);
        }

        // The right-click menus are part of the same layout and have their own page.
        _contextMenuEditor.ApplyTo(surface);
        settings.CommandSurface = surface;
        settings.ThumbnailCacheMaxMb = EnableThumbnailCacheSwitch.IsOn ? (uint)Math.Round(CacheSizeSlider.Value) : 0;
        settings.ThumbnailCachePath = ThumbnailCachePathBox.Text.Trim();
        settings.VideoThumbnailsUseGpu = VideoThumbnailsGpuSwitch.IsOn;
        settings.ReadOnlineOnlyFiles = ReadOnlineOnlyFilesSwitch.IsOn;
    }

    /// <summary>
    /// Fills the two lines under the video switch from the file service's counts: how many video thumbnails
    /// the graphics card and the processor decoded since SumaFile started, and why the processor was last
    /// used. They are how the user sees whether the graphics card is really in use.
    /// </summary>
    private async Task RefreshVideoThumbnailStatusAsync()
    {
        MediaStatus? status = null;
        try
        {
            if (_fileOps is { } fileOps)
            {
                status = await fileOps.GetMediaStatusAsync(CancellationToken.None);
            }
        }
        catch
        {
            // The file service could not be asked: the line below then claims nothing.
        }

        VideoThumbnailsCountsText.Text = MediaStatusText.Counts(status);
        var reason = MediaStatusText.LastProcessorDecode(status);
        VideoThumbnailsReasonText.Text = reason ?? "";
        VideoThumbnailsReasonText.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public async Task LoadSettingsAsync(
        FileOperationService fileOps,
        UiSettings settings,
        PluginManager? plugins,
        CancellationToken cancellationToken = default)
    {
        _fileOps = fileOps;
        AttachPlugins(plugins);
        ApplySettingsSnapshot(settings);
        _loadedSettingsJson = JsonSerializer.Serialize(settings);
        _loadedStateJson = CurrentStateJson();
        await LoadOwnSettingsAsync(fileOps, cancellationToken).ConfigureAwait(true);
        await LoadVersionAsync(fileOps, cancellationToken).ConfigureAwait(true);
        await LoadArchiveSupportAsync(fileOps, cancellationToken).ConfigureAwait(true);
    }

    private string? _loadedSettingsJson;
    private string? _loadedStateJson;

    /// <summary>True when the controls no longer match the settings that were loaded.</summary>
    public bool HasUnsavedChanges =>
        (_loadedStateJson is not null
            && !string.Equals(CurrentStateJson(), _loadedStateJson, StringComparison.Ordinal))
        || HasUnsavedOwnSettings;

    private string? CurrentStateJson()
    {
        if (_loadedSettingsJson is null)
        {
            return null;
        }

        try
        {
            var probe = JsonSerializer.Deserialize<UiSettings>(_loadedSettingsJson) ?? new UiSettings();
            ApplyTo(probe);
            return JsonSerializer.Serialize(probe);
        }
        catch
        {
            return null;
        }
    }

    private void ApplySettingsSnapshot(UiSettings settings)
    {
        foreach (var page in UiSettings.PagesWithDefaults)
        {
            ApplyPage(page, settings);
        }
    }

    /// <summary>
    /// Fills the controls of one page from <paramref name="settings"/>: one of <see cref="UiSettings.PagesWithDefaults"/>,
    /// with the same settings on each page as <see cref="UiSettings.ResetPage"/> has.
    /// </summary>
    private void ApplyPage(string page, UiSettings settings)
    {
        switch (page)
        {
            case "Appearance":
                SelectTheme(settings.Theme);
                SelectDefaultView(settings.DefaultView);
                SelectDefaultIconSize(settings.DefaultIconSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SelectColumnPreset(settings.ColumnPreset);
                ShowHiddenSwitch.IsOn = settings.ShowHidden;
                SelectByTag(SizeFormatComboBox, UiSettings.NormalizeSizeFormat(settings.SizeFormat));
                SelectByTag(DateFormatComboBox, UiSettings.NormalizeDateFormat(settings.DateFormat));
                break;
            case "Navigation":
            {
                var startLoc = UiSettings.NormalizeStartLocation(settings.StartLocation);
                StartLocationComboBox.SelectedIndex = startLoc == "custom" ? 2 : (startLoc == "last" ? 1 : 0);
                CustomPathBox.Text = settings.CustomPath ?? "";
                OpenInNewTabSwitch.IsOn = settings.OpenInNewTab;
                var actions = Enum.GetValues<PaneGesture>().Select(MouseBindings.Label).ToArray();
                FirstSideButton.ItemsSource ??= actions;
                SecondSideButton.ItemsSource ??= actions;
                BlankDoubleClick.ItemsSource ??= actions;
                MiddleButtonFolder.ItemsSource ??= Enum.GetValues<FolderGesture>().Select(MouseBindings.Label).ToArray();
                FirstSideButton.SelectedIndex = (int)settings.Mouse.Side1;
                SecondSideButton.SelectedIndex = (int)settings.Mouse.Side2;
                MiddleButtonFolder.SelectedIndex = (int)settings.Mouse.Middle;
                BlankDoubleClick.SelectedIndex = (int)settings.Mouse.EmptyDoubleClick;
                ShowSideMenuSwitch.IsOn = settings.SidebarVisible;
                ShowQuickAccessSwitch.IsOn = settings.ShowQuickAccess;
                ShowFolderTreeSwitch.IsOn = settings.ShowFolderTree;
                ShowBookmarksSwitch.IsOn = settings.ShowBookmarks;
                ShowRecentSwitch.IsOn = settings.ShowRecentLocations;
                ShowSmartFoldersSwitch.IsOn = settings.ShowSmartFolders;
                ShowTagsSwitch.IsOn = settings.ShowTags;
                break;
            }
            case "Behavior":
                ConfirmDeleteSwitch.IsOn = settings.ConfirmDelete;
                KeepFoldersOnTopSwitch.IsOn = settings.KeepFoldersOnTop;
                ShowFolderSizesSwitch.IsOn = settings.ShowFolderSizes;
                PreviewRenderHtmlSwitch.IsOn = settings.PreviewRenderHtml;
                PreviewVideoPlaybackSwitch.IsOn = settings.PreviewVideoPlaybackEnabled;
                PreviewAutoCollapseSwitch.IsOn = settings.PreviewAutoCollapse;
                SingleClickOpenSwitch.IsOn = settings.SingleClickOpen;
                NaturalSortSwitch.IsOn = settings.NaturalSort;
                break;
            case "Storage & Cache":
            {
                var cacheMaxMb = settings.ThumbnailCacheMaxMb;
                EnableThumbnailCacheSwitch.IsOn = cacheMaxMb > 0;
                CacheSizeSlider.Value = cacheMaxMb > 0 ? cacheMaxMb : 500;
                UpdateCacheSizeValueText((int)CacheSizeSlider.Value);
                CacheOptionsPanel.Visibility = EnableThumbnailCacheSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
                ThumbnailCachePathBox.Text = settings.ThumbnailCachePath ?? "";
                VideoThumbnailsGpuSwitch.IsOn = settings.VideoThumbnailsUseGpu;
                ReadOnlineOnlyFilesSwitch.IsOn = settings.ReadOnlineOnlyFiles;
                VideoThumbnailsCountsText.Text = MediaStatusText.Counts(null);
                break;
            }
            case "Shortcuts":
                ApplyShortcutOverrides(settings.ShortcutOverrides);
                break;
            case "Toolbar":
                _toolbarOffersReset = false;
                ApplyCommandSurfaceLayout(CloneCommandSurfaceLayout(settings.CommandSurface));
                break;
            case UiSettings.ContextMenusPage:
                ApplyContextMenuLayout(settings.CommandSurface);
                break;
        }
    }

    private static void SelectByTag(ComboBox box, string tag)
    {
        box.SelectedItem = box.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            ?? box.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private static CommandSurfaceLayout CloneCommandSurfaceLayout(CommandSurfaceLayout layout) => layout.Clone();

    private void SelectColumnPreset(string preset)
    {
        var normalized = UiSettings.NormalizeColumnPreset(preset);
        var selected = ColumnPresetComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), normalized, StringComparison.Ordinal));
        ColumnPresetComboBox.SelectedItem = selected ?? ColumnPresetComboBox.Items[0];
    }

    private void SelectDefaultView(string? view)
    {
        var normalized = UiSettings.NormalizeDefaultView(view);
        var selected = DefaultViewComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), normalized, StringComparison.Ordinal));
        DefaultViewComboBox.SelectedItem = selected ?? DefaultViewComboBox.Items[0];
    }

    private void SelectDefaultIconSize(string? iconSize)
    {
        var normalized = UiSettings.NormalizeIconSize(iconSize);
        DefaultIconSizeSlider.Value = normalized;
        UpdateDefaultIconSizeValueText(normalized);
    }

    private void OnDefaultIconSizeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var normalized = UiSettings.NormalizeIconSize((int)Math.Round(e.NewValue));
        if (sender is Slider slider && Math.Abs(slider.Value - normalized) > 0.01)
        {
            slider.Value = normalized;
            return;
        }

        UpdateDefaultIconSizeValueText(normalized);
    }

    private void UpdateDefaultIconSizeValueText(int iconSize)
    {
        DefaultIconSizeValueText.Text = $"{UiSettings.NormalizeIconSize(iconSize)} px";
    }

    private void SelectTheme(string? theme)
    {
        // Items: Windows default (0), Dark (1), Light (2). Theme reads the selected item's Tag back.
        ThemeComboBox.SelectedIndex = UiSettings.NormalizeTheme(theme) switch
        {
            "dark" => 1,
            "light" => 2,
            _ => 0,
        };
    }

    private async void OnBrowseCustomPath(object sender, RoutedEventArgs e)
    {
        var browseButton = sender as Button;
        if (browseButton is not null)
        {
            browseButton.IsEnabled = false;
        }

        CustomPathStatusText.Visibility = Visibility.Collapsed;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                CustomPathBox.Text = folder.Path;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            CustomPathStatusText.Text = $"Couldn’t choose a start folder. {exception.Message}";
            CustomPathStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (browseButton is not null)
            {
                browseButton.IsEnabled = true;
            }
        }
    }

    private void OnEnableThumbnailCacheToggled(object sender, RoutedEventArgs e)
    {
        CacheOptionsPanel.Visibility = EnableThumbnailCacheSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        RerunSettingsSearch();
    }

    private void OnCacheSizeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateCacheSizeValueText((int)Math.Round(e.NewValue));
    }

    private void UpdateCacheSizeValueText(int sizeMb)
    {
        CacheSizeValueText.Text = sizeMb >= 1000 ? $"{sizeMb / 1000.0:0.#} GB ({sizeMb} MB)" : $"{sizeMb} MB";
    }

    private async void OnBrowseThumbnailCachePath(object sender, RoutedEventArgs e)
    {
        var browseButton = sender as Button;
        if (browseButton is not null)
        {
            browseButton.IsEnabled = false;
        }

        ThumbnailCachePathStatusText.Visibility = Visibility.Collapsed;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                ThumbnailCachePathBox.Text = folder.Path;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ThumbnailCachePathStatusText.Text = $"Couldn’t choose a thumbnail cache folder. {exception.Message}";
            ThumbnailCachePathStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (browseButton is not null)
            {
                browseButton.IsEnabled = true;
            }
        }
    }

    private void OnResetCachePathClicked(object sender, RoutedEventArgs e)
    {
        ThumbnailCachePathBox.Text = "";
        ThumbnailCachePathStatusText.Visibility = Visibility.Collapsed;
    }
}
