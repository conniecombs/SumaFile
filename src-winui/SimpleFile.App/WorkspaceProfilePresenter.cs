using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace SimpleFile.App;

internal sealed class WorkspaceProfileListRow
{
    public WorkspaceProfileListRow(WorkspaceProfile profile)
    {
        Profile = profile;
    }

    public WorkspaceProfile Profile { get; }

    public override string ToString()
    {
        return Profile.IsBuiltIn ? $"{Profile.Name} · Built-in" : Profile.Name;
    }
}

/// <summary>Profile flyout, profile manager, and import/export UI for one window.
/// The workspace is resolved when a user action starts. A reconnect invalidates an open prompt.</summary>
internal sealed class WorkspaceProfilePresenter(
    Window window, PrimaryToolbarView toolbar, Func<ExplorerWorkspace?> current,
    UiActionRunner actions, Action sync, Action<string, string, InfoBarSeverity> notify,
    Func<string?, Task<string?>> pickFile)
{
    private StackPanel WorkspaceProfilesHost => toolbar.WorkspaceProfilesList;

    private Task RunUiActionAsync(string title, Func<Task> action, Action<string>? inline = null,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "") =>
        actions.RunAsync(title, action, inline, caller);

    internal async void OnWorkspaceProfileSaveClicked(object sender, RoutedEventArgs e)
    {
        toolbar.ProfileButton.Flyout?.Hide();
        await RunUiActionAsync("Profile", PromptSaveWorkspaceProfileAsync);
    }

    internal async void OnWorkspaceProfileManageClicked(object sender, RoutedEventArgs e)
    {
        toolbar.ProfileButton.Flyout?.Hide();
        await RunUiActionAsync("Profile", ShowWorkspaceProfileManagerAsync);
    }

    internal async void OnWorkspaceProfilesFlyoutOpening(object sender, object e) =>
        await RunUiActionAsync("Profile", () =>
        {
            ShowProfilesStatus("Loading profiles...");
            return RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        }, ShowProfilesStatus);

    private void ShowProfilesStatus(string message)
    {
        WorkspaceProfilesHost.Children.Clear();
        WorkspaceProfilesHost.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });
    }

    private async Task RefreshWorkspaceProfilesHostAsync(StackPanel host)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profiles = await workspace.ListWorkspaceProfilesAsync();
        if (current() != workspace) return;
        host.Children.Clear();
        if (profiles.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = "No profiles",
                FontSize = 12,
                Opacity = 0.65,
            });
            return;
        }

        foreach (var profile in profiles)
        {
            host.Children.Add(CreateWorkspaceProfileRow(profile));
        }
    }

    private Grid CreateWorkspaceProfileRow(WorkspaceProfile profile)
    {
        var row = new Grid
        {
            ColumnSpacing = 4,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var profileLabel = new Grid
        {
            ColumnSpacing = 8,
        };
        profileLabel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profileLabel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        profileLabel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = MainWindow.CreateMenuIcon(ContextMenuIconCatalog.ViewAll);
        Grid.SetColumn(icon, 0);
        profileLabel.Children.Add(icon);
        var name = new TextBlock
        {
            Text = profile.Name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(name, 1);
        profileLabel.Children.Add(name);
        if (profile.IsBuiltIn)
        {
            var badge = new TextBlock
            {
                Text = "Built-in",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11,
                Opacity = 0.62,
            };
            Grid.SetColumn(badge, 2);
            profileLabel.Children.Add(badge);
        }

        var apply = new Button
        {
            Tag = profile.Id,
            Style = MainWindow.ChromeStyle("SfGhostButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 4, 8, 4),
            Content = profileLabel,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(apply, $"Apply profile {profile.Name}");
        ToolTipService.SetToolTip(apply, "Apply profile");
        apply.Click += OnApplyWorkspaceProfileClicked;
        Grid.SetColumn(apply, 0);
        row.Children.Add(apply);

        var more = CreateWorkspaceProfileMoreButton(profile);
        Grid.SetColumn(more, 1);
        row.Children.Add(more);

        return row;
    }

    private Button CreateWorkspaceProfileMoreButton(WorkspaceProfile profile)
    {
        var button = new Button
        {
            Tag = profile.Id,
            Width = 30,
            Height = 30,
            MinWidth = 30,
            Padding = new Thickness(0),
            Style = MainWindow.ChromeStyle("SfIconButtonStyle"),
            Content = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                FontSize = 12,
                Glyph = "\uE712",
            },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Profile actions for {profile.Name}");
        ToolTipService.SetToolTip(button, "Profile actions");

        var flyout = new MenuFlyout();
        flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:duplicate:{profile.Id}", "Duplicate", ContextMenuIconCatalog.Copy));
        flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:export:{profile.Id}", "Export...", ContextMenuIconCatalog.Import));
        if (profile.CanRename)
        {
            flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:rename:{profile.Id}", "Rename...", ContextMenuIconCatalog.Rename));
        }

        if (profile.CanOverwrite)
        {
            flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:overwrite:{profile.Id}", "Overwrite with current layout", ContextMenuIconCatalog.Save));
        }

        if (profile.CanReset)
        {
            flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:reset:{profile.Id}", "Reset", ContextMenuIconCatalog.EraseTool));
        }

        if (profile.CanDelete)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateWorkspaceProfileMenuItem($"profile:delete:{profile.Id}", "Delete", ContextMenuIconCatalog.Delete));
        }

        button.Flyout = flyout;
        return button;
    }

    private MenuFlyoutItem CreateWorkspaceProfileMenuItem(string tag, string text, string glyph)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Tag = tag,
            Icon = MainWindow.CreateMenuIcon(glyph),
        };
        item.Click += OnWorkspaceProfileMenuActionClick;
        return item;
    }

    private async void OnApplyWorkspaceProfileClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || current() is null)
        {
            return;
        }

        toolbar.ViewButton.Flyout?.Hide();
        toolbar.ProfileButton.Flyout?.Hide();
        await RunUiActionAsync("Profile", () => ApplyWorkspaceProfileByIdAsync(id));
    }

    private async void OnWorkspaceProfileMenuActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string tag } || current() is null)
        {
            return;
        }

        await RunUiActionAsync("Profile", () => RunWorkspaceProfileMenuActionAsync(tag));
    }

    internal async Task ApplyWorkspaceProfileByIdAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        await workspace.ApplyWorkspaceProfileAsync(id);
        if (current() != workspace) return;
        sync();
        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        notify("Profile", $"Applied \"{profile?.Name ?? "profile"}\".", InfoBarSeverity.Success);
    }

    internal async Task PromptSaveWorkspaceProfileAsync()
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profiles = await workspace.ListWorkspaceProfilesAsync();
        var suggestedName = SuggestedProfileName(profiles);
        var nameBox = new TextBox
        {
            Header = "Name",
            Text = suggestedName,
            SelectionStart = 0,
            SelectionLength = suggestedName.Length,
            MinWidth = 320,
        };
        var dialog = new ContentDialog
        {
            Title = "Save profile",
            Content = nameBox,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = window.Content.XamlRoot,
        };

        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var name = WorkspaceProfilesDocument.NormalizeName(nameBox.Text);
        if (string.IsNullOrWhiteSpace(name))
        {
            notify("Profile", "Profile name cannot be empty.", InfoBarSeverity.Warning);
            return;
        }

        var duplicate = profiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null
            && (!duplicate.CanOverwrite || await ConfirmWorkspaceProfileOverwriteAsync(name) != ContentDialogResult.Primary))
        {
            if (!duplicate.CanOverwrite)
            {
                notify("Profile", $"\"{name}\" is a built-in profile. Choose another name.", InfoBarSeverity.Warning);
            }

            return;
        }

        if (current() != workspace) return;
        var saved = await workspace.SaveWorkspaceProfileAsync(name, overwrite: duplicate is not null);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Saved \"{saved.Name}\".", InfoBarSeverity.Success);
    }

    private static string SuggestedProfileName(IReadOnlyList<WorkspaceProfile> profiles)
    {
        const string baseName = "Profile";
        var used = profiles.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < 1000; index++)
        {
            var candidate = $"{baseName} {index}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        return baseName;
    }

    private async Task PromptDuplicateWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        var name = await PromptProfileNameAsync("Duplicate profile", $"{profile.Name} copy", "Duplicate");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (current() != workspace) return;
        var saved = await workspace.DuplicateWorkspaceProfileAsync(id, name);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Duplicated \"{saved.Name}\".", InfoBarSeverity.Success);
    }

    private async Task PromptRenameWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null || !profile.CanRename)
        {
            notify("Profile", "Built-in profiles cannot be renamed. Duplicate it first.", InfoBarSeverity.Warning);
            return;
        }

        var name = await PromptProfileNameAsync("Rename profile", profile.Name, "Rename");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (current() != workspace) return;
        var saved = await workspace.RenameWorkspaceProfileAsync(id, name);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Renamed to \"{saved.Name}\".", InfoBarSeverity.Success);
    }

    private async Task PromptOverwriteWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        if (!profile.CanOverwrite)
        {
            notify("Profile", "Built-in profiles cannot be overwritten. Duplicate it first.", InfoBarSeverity.Warning);
            return;
        }

        if (await ConfirmWorkspaceProfileOverwriteAsync(profile.Name) != ContentDialogResult.Primary)
        {
            return;
        }

        if (current() != workspace) return;
        var saved = await workspace.OverwriteWorkspaceProfileAsync(id);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Updated \"{saved.Name}\".", InfoBarSeverity.Success);
    }

    private async Task<ContentDialogResult> ConfirmWorkspaceProfileOverwriteAsync(string name)
    {
        var dialog = new ContentDialog
        {
            Title = "Overwrite profile?",
            Content = $"Replace \"{name}\" with the current workspace profile?",
            PrimaryButtonText = "Overwrite",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = window.Content.XamlRoot,
        };
        return await DialogHost.ShowAsync(dialog);
    }

    private async Task PromptResetWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        if (!profile.CanReset)
        {
            notify("Profile", "This profile does not have a reset source.", InfoBarSeverity.Warning);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Reset profile?",
            Content = profile.IsBuiltIn
                ? $"Apply the built-in defaults for \"{profile.Name}\"?"
                : $"Reset \"{profile.Name}\" from its source profile?",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = window.Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        if (current() != workspace) return;
        await workspace.ResetWorkspaceProfileAsync(id);
        if (current() != workspace) return;
        await workspace.ApplyWorkspaceProfileAsync(id);
        if (current() != workspace) return;
        sync();
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Reset \"{profile.Name}\".", InfoBarSeverity.Success);
    }

    private async Task PromptDeleteWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        if (!profile.CanDelete)
        {
            notify("Profile", "Built-in profiles cannot be deleted.", InfoBarSeverity.Warning);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Delete profile?",
            Content = $"Delete \"{profile.Name}\"?",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = window.Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        if (current() != workspace) return;
        await workspace.DeleteWorkspaceProfileAsync(id);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Deleted \"{profile.Name}\".", InfoBarSeverity.Success);
    }

    private async Task PromptExportWorkspaceProfileAsync(string id)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profile = (await workspace.ListWorkspaceProfilesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return;
        }

        var choices = new ContentDialog
        {
            XamlRoot = window.Content.XamlRoot,
            Title = "Export workspace profile",
            Content = $"Choose what to share from {profile.Name}. A layout includes pane views and columns. Tab locations may reveal private folders. Navigation history is always omitted.",
            PrimaryButtonText = "Layout only",
            SecondaryButtonText = "Include folders",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var choice = await DialogHost.ShowAsync(choices);
        if (choice == ContentDialogResult.None) return;
        var json = ProfileTransfer.Export(profile, includeLocations: choice == ContentDialogResult.Secondary);
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = ProfileTransfer.SuggestedName(profile.Name),
        };
        picker.FileTypeChoices.Add("SumaFile profile", new[] { ".json" });
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        await FileIO.WriteTextAsync(file, json);
        notify("Profile", $"Exported \"{profile.Name}\".", InfoBarSeverity.Success);
    }

    private async Task<string?> PromptProfileNameAsync(string title, string suggestedName, string action)
    {
        var nameBox = new TextBox
        {
            Header = "Name",
            Text = WorkspaceProfilesDocument.NormalizeName(suggestedName),
            SelectionStart = 0,
            SelectionLength = WorkspaceProfilesDocument.NormalizeName(suggestedName).Length,
            MinWidth = 320,
        };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = nameBox,
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = window.Content.XamlRoot,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        var name = WorkspaceProfilesDocument.NormalizeName(nameBox.Text);
        if (string.IsNullOrWhiteSpace(name))
        {
            notify("Profile", "Profile name cannot be empty.", InfoBarSeverity.Warning);
            return null;
        }

        return name;
    }

    internal async Task PromptImportWorkspaceProfileAsync()
    {
        var file = await pickFile(null);
        if (file != null) await ReviewWorkspaceImportAsync(file);
    }

    internal async Task<WorkspaceProfile?> ReviewWorkspaceImportAsync(string file)
    {
        if (current() is not { } workspace) return null;
        var profile = await Task.Run(() => ProfileTransfer.Read(file));
        var paths = ProfileTransfer.Locations(profile);
        var name = new TextBox
        {
            Header = "Save a new profile as", MaxLength = 80,
            Text = WorkspaceProfileService.UniqueName(profile.Name, await workspace.ListWorkspaceProfilesAsync()),
        };
        var include = new CheckBox
        {
            Content = "Keep these tab locations and linked folders",
            IsChecked = false, Visibility = paths.Count == 0 ? Visibility.Collapsed : Visibility.Visible,
        };
        var preview = new TextBox
        {
            Text = string.Join(Environment.NewLine, paths), MaxHeight = 182,
            FontFamily = new FontFamily("Consolas"), FontSize = 13, IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            Visibility = paths.Count == 0 ? Visibility.Collapsed : Visibility.Visible,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, "Saved locations");
        ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
        var layout = profile.Layout;
        var info = new TextBlock
        {
            Text = layout.DualPaneEnabled ? $"Two panes  ·  {layout.Primary.View} and {layout.Secondary.View}"
                : $"Single pane  ·  {layout.Primary.View}",
            TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        var note = new TextBlock
        {
            Text = "Import saves a new profile without opening any folders. Apply it later from Profiles. Without saved locations, the profile starts in Home.",
            TextWrapping = TextWrapping.Wrap,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = window.Content.XamlRoot,
            Title = "Import workspace profile",
            Content = new StackPanel { Spacing = 10, Children = { info, name, include, preview, note } },
            PrimaryButtonText = "Import", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        name.TextChanging += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || current() != workspace) return null;
        profile.Name = name.Text;
        var saved = await workspace.ImportWorkspaceProfileAsync(profile, include.IsChecked == true);
        await RefreshWorkspaceProfilesHostAsync(WorkspaceProfilesHost);
        notify("Profile", $"Imported \"{saved.Name}\".", InfoBarSeverity.Success);
        return saved;
    }

    internal async Task ShowWorkspaceProfileManagerAsync()
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var list = new ListView
        {
            Width = Math.Clamp(window.Content.XamlRoot.Size.Width - 154, 290, 470),
            MaxHeight = 320,
            SelectionMode = ListViewSelectionMode.Single,
        };
        var apply = new Button { Content = "Apply" };
        var duplicate = new Button { Content = "Duplicate" };
        var rename = new Button { Content = "Rename" };
        var overwrite = new Button { Content = "Overwrite" };
        var export = new Button { Content = "Export" };
        var import = new Button { Content = "Import" };
        var reset = new Button { Content = "Reset" };
        var delete = new Button { Content = "Delete" };

        WorkspaceProfile? SelectedProfile() =>
            (list.SelectedItem as WorkspaceProfileListRow)?.Profile;

        void UpdateButtons()
        {
            var selected = SelectedProfile();
            apply.IsEnabled = selected is not null;
            duplicate.IsEnabled = selected is not null;
            export.IsEnabled = selected is not null;
            rename.IsEnabled = selected?.CanRename == true;
            overwrite.IsEnabled = selected?.CanOverwrite == true;
            reset.IsEnabled = selected?.CanReset == true;
            delete.IsEnabled = selected?.CanDelete == true;
        }

        async Task RefreshListAsync(string? selectedId = null)
        {
            var profiles = await workspace.ListWorkspaceProfilesAsync();
            if (current() != workspace) return;
            list.Items.Clear();
            WorkspaceProfileListRow? selectedRow = null;
            foreach (var profile in profiles)
            {
                var row = new WorkspaceProfileListRow(profile);
                list.Items.Add(row);
                if (string.Equals(profile.Id, selectedId ?? workspace.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedRow = row;
                }
            }

            list.SelectedItem = selectedRow ?? (list.Items.Count > 0 ? list.Items[0] : null);
            UpdateButtons();
        }

        var dialog = new ContentDialog
        {
            Title = "Workspace profiles",
            CloseButtonText = "Close",
            XamlRoot = window.Content.XamlRoot,
        };

        // Sub-prompts are ContentDialogs too, and only one may be open per XamlRoot. Each action
        // therefore hides the manager, runs after it has closed, and the manager is shown again.
        Func<Task>? pendingAction = null;
        void Defer(Func<WorkspaceProfile, Task> action)
        {
            if (SelectedProfile() is { } profile)
            {
                pendingAction = () => action(profile);
                dialog.Hide();
            }
        }

        list.SelectionChanged += (_, _) => UpdateButtons();
        apply.Click += (_, _) => Defer(async profile =>
        {
            await ApplyWorkspaceProfileByIdAsync(profile.Id);
            await RefreshListAsync(profile.Id);
        });
        duplicate.Click += (_, _) => Defer(async profile =>
        {
            await PromptDuplicateWorkspaceProfileAsync(profile.Id);
            await RefreshListAsync(workspace.ActiveProfileId);
        });
        rename.Click += (_, _) => Defer(async profile =>
        {
            await PromptRenameWorkspaceProfileAsync(profile.Id);
            await RefreshListAsync(profile.Id);
        });
        overwrite.Click += (_, _) => Defer(async profile =>
        {
            await PromptOverwriteWorkspaceProfileAsync(profile.Id);
            await RefreshListAsync(profile.Id);
        });
        export.Click += (_, _) => Defer(async profile =>
        {
            await PromptExportWorkspaceProfileAsync(profile.Id);
        });
        import.Click += (_, _) =>
        {
            pendingAction = async () =>
            {
                var file = await pickFile(null);
                if (file != null && await ReviewWorkspaceImportAsync(file) is { } added)
                    await RefreshListAsync(added.Id);
            };
            dialog.Hide();
        };
        reset.Click += (_, _) => Defer(async profile =>
        {
            await PromptResetWorkspaceProfileAsync(profile.Id);
            await RefreshListAsync(profile.Id);
        });
        delete.Click += (_, _) => Defer(async profile =>
        {
            await PromptDeleteWorkspaceProfileAsync(profile.Id);
            await RefreshListAsync();
        });

        foreach (var button in new[] { apply, duplicate, rename, overwrite, export, import, reset, delete })
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        var buttons = new Grid
        {
            ColumnSpacing = 8,
            RowSpacing = 8,
        };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        buttons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddProfileManagerButton(buttons, apply, row: 0, column: 0);
        AddProfileManagerButton(buttons, duplicate, row: 0, column: 1);
        AddProfileManagerButton(buttons, rename, row: 0, column: 2);
        AddProfileManagerButton(buttons, overwrite, row: 0, column: 3);
        AddProfileManagerButton(buttons, export, row: 1, column: 0);
        AddProfileManagerButton(buttons, import, row: 1, column: 1);
        AddProfileManagerButton(buttons, reset, row: 1, column: 2);
        AddProfileManagerButton(buttons, delete, row: 1, column: 3);
        var body = new StackPanel
        {
            Spacing = 12,
            Children = { list, buttons },
        };
        await RefreshListAsync();
        dialog.Content = body;

        while (true)
        {
            await DialogHost.ShowAsync(dialog);
            if (pendingAction is null || current() != workspace)
            {
                return;
            }

            var action = pendingAction;
            pendingAction = null;
            await action();
            if (current() != workspace)
            {
                return;
            }
        }
    }

    private static void AddProfileManagerButton(Grid host, Button button, int row, int column)
    {
        Grid.SetRow(button, row);
        Grid.SetColumn(button, column);
        host.Children.Add(button);
    }

    internal async Task AppendWorkspaceProfileOverflowMenuAsync(MenuFlyout flyout)
    {
        if (current() is not { } workspace)
        {
            return;
        }

        var profilesMenu = flyout.Items
            .OfType<MenuFlyoutSubItem>()
            .FirstOrDefault(item => string.Equals(item.Name, "overflow-profiles", StringComparison.Ordinal));
        if (profilesMenu is null)
        {
            return;
        }

        profilesMenu.Items.Clear();
        profilesMenu.Items.Add(CreateWorkspaceProfileMenuItem("profile:save", "Save current profile...", ContextMenuIconCatalog.Save));
        profilesMenu.Items.Add(CreateWorkspaceProfileMenuItem("profile:manage", "Manage profiles...", ContextMenuIconCatalog.Settings));
        profilesMenu.Items.Add(new MenuFlyoutSeparator());

        foreach (var profile in await workspace.ListWorkspaceProfilesAsync())
        {
            profilesMenu.Items.Add(CreateWorkspaceProfileSubMenu(profile));
        }
    }

    private MenuFlyoutSubItem CreateWorkspaceProfileSubMenu(WorkspaceProfile profile)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = profile.IsBuiltIn ? $"{profile.Name} (Built-in)" : profile.Name,
            Icon = MainWindow.CreateMenuIcon(ContextMenuIconCatalog.ViewAll),
        };
        sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:apply:{profile.Id}", "Apply", ContextMenuIconCatalog.ViewAll));
        sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:duplicate:{profile.Id}", "Duplicate", ContextMenuIconCatalog.Copy));
        sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:export:{profile.Id}", "Export...", ContextMenuIconCatalog.Import));
        if (profile.CanRename)
        {
            sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:rename:{profile.Id}", "Rename...", ContextMenuIconCatalog.Rename));
        }

        if (profile.CanOverwrite)
        {
            sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:overwrite:{profile.Id}", "Overwrite", ContextMenuIconCatalog.Save));
        }

        if (profile.CanReset)
        {
            sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:reset:{profile.Id}", "Reset", ContextMenuIconCatalog.EraseTool));
        }

        if (profile.CanDelete)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            sub.Items.Add(CreateWorkspaceProfileMenuItem($"profile:delete:{profile.Id}", "Delete", ContextMenuIconCatalog.Delete));
        }

        return sub;
    }

    internal async Task RunWorkspaceProfileMenuActionAsync(string tag)
    {
        if (tag == "profile:save")
        {
            await PromptSaveWorkspaceProfileAsync();
            return;
        }

        if (tag == "profile:manage")
        {
            await ShowWorkspaceProfileManagerAsync();
            return;
        }

        var parts = tag.Split(':', 3);
        if (parts.Length != 3 || parts[0] != "profile")
        {
            return;
        }

        switch (parts[1])
        {
            case "apply":
                await ApplyWorkspaceProfileByIdAsync(parts[2]);
                break;
            case "duplicate":
                await PromptDuplicateWorkspaceProfileAsync(parts[2]);
                break;
            case "rename":
                await PromptRenameWorkspaceProfileAsync(parts[2]);
                break;
            case "overwrite":
                await PromptOverwriteWorkspaceProfileAsync(parts[2]);
                break;
            case "export":
                await PromptExportWorkspaceProfileAsync(parts[2]);
                break;
            case "reset":
                await PromptResetWorkspaceProfileAsync(parts[2]);
                break;
            case "delete":
                await PromptDeleteWorkspaceProfileAsync(parts[2]);
                break;
        }
    }

}

