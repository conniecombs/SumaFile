using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

// One dialog per selection. The window retains the original workspace and
// file for the entire interaction, including time spent in the file picker.
internal sealed class OpenWithChooser(
    XamlRoot xamlRoot,
    Func<Task<string?>> pickApplication,
    Func<OpenWithApplication, bool?, Action<string>, Task<bool>> launch)
{
    internal async Task ShowAsync(FileRow row, IReadOnlyList<OpenWithApplication> apps)
    {
        var appList = new ListView
        {
            MaxHeight = 220,
            MinHeight = apps.Count > 0 ? 128 : 0,
            SelectionMode = ListViewSelectionMode.Single,
        };

        var input = new TextBox
        {
            Header = "Application",
            PlaceholderText = "Application name or full path",
            Text = apps.FirstOrDefault()?.ApplicationPath ?? "",
        };

        foreach (var app in apps)
        {
            appList.Items.Add(CreateOpenWithAppItem(app));
        }

        if (appList.Items.Count > 0)
        {
            appList.SelectedIndex = 0;
        }

        var extensionLabel = ExtensionLabelFor(row);
        var pinCheckBox = new CheckBox
        {
            Content = $"Pin for {extensionLabel} in SumaFile",
            IsChecked = apps.FirstOrDefault()?.IsFavorite == true,
        };

        var status = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.Firebrick),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        appList.SelectionChanged += (_, _) =>
        {
            if (appList.SelectedItem is ListViewItem { Tag: OpenWithApplication selected })
            {
                input.Text = selected.ApplicationPath;
                pinCheckBox.IsChecked = selected.IsFavorite;
                status.Visibility = Visibility.Collapsed;
            }
        };

        var browseButton = new Button { Content = "Browse..." };
        browseButton.Click += async (_, _) =>
        {
            var pickedPath = await pickApplication();
            if (!string.IsNullOrWhiteSpace(pickedPath))
            {
                appList.SelectedItem = null;
                input.Text = pickedPath;
                pinCheckBox.IsChecked = false;
                status.Visibility = Visibility.Collapsed;
            }
        };

        var dialog = new ContentDialog
        {
            Title = "Open with",
            Content = BuildContent(row, appList, input, browseButton, pinCheckBox, status),
            PrimaryButtonText = "Open",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };

        void ShowError(string message)
        {
            status.Text = message;
            status.Visibility = Visibility.Visible;
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                var selectedApplication = SelectedOpenWithApplication(appList, input.Text);
                if (selectedApplication is null)
                {
                    ShowError("Choose an app or enter an application path.");
                    return;
                }

                if (!IsListedOpenWithApplication(appList, input.Text)
                    && LooksLikeApplicationPath(input.Text)
                    && !OpenWithPolicy.IsLaunchableApplication(input.Text.Trim()))
                {
                    // Typed or browsed paths must pass the same policy the backend enforces.
                    ShowError(UntrustedOpenWithApplicationText);
                    return;
                }

                var opened = await launch(selectedApplication, pinCheckBox.IsChecked, ShowError);
                if (opened)
                {
                    dialog.Hide();
                }
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await DialogHost.ShowAsync(dialog);
    }

    private static StackPanel BuildContent(
        FileRow row, ListView appList, TextBox input, Button browseButton, CheckBox pinCheckBox, TextBlock status)
    {
        var inputRow = new Grid { ColumnSpacing = 8 };
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(browseButton, 1);
        inputRow.Children.Add(input);
        inputRow.Children.Add(browseButton);

        var body = new StackPanel { Spacing = 12, Width = 440 };
        body.Children.Add(new TextBlock
        {
            Text = row.Name,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });

        if (appList.Items.Count > 0)
        {
            body.Children.Add(appList);
        }
        else
        {
            body.Children.Add(new TextBlock
            {
                Text = "No matching apps were found.",
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        body.Children.Add(inputRow);
        body.Children.Add(pinCheckBox);
        body.Children.Add(status);
        return body;
    }

    private const string UntrustedOpenWithApplicationText =
        "SumaFile only launches apps installed under Program Files, your user apps folder or Windows.";

    private static bool IsListedOpenWithApplication(ListView appList, string applicationText) =>
        appList.SelectedItem is ListViewItem { Tag: OpenWithApplication listed }
        && string.Equals(listed.ApplicationPath, applicationText.Trim(), StringComparison.OrdinalIgnoreCase);

    // A bare name ("notepad") is resolved by the file service from PATH; only paths are pre-checked.
    private static bool LooksLikeApplicationPath(string applicationText)
    {
        var text = applicationText.Trim();
        return text.Contains('\\') || text.Contains('/') || text.Contains(':');
    }

    private static OpenWithApplication? SelectedOpenWithApplication(ListView appList, string applicationText)
    {
        if (appList.SelectedItem is ListViewItem { Tag: OpenWithApplication selected }
            && string.Equals(selected.ApplicationPath, applicationText.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return selected;
        }

        return string.IsNullOrWhiteSpace(applicationText)
            ? null
            : OpenWithApplication.FromPath(applicationText);
    }

    private static ListViewItem CreateOpenWithAppItem(OpenWithApplication application)
    {
        var grid = new Grid
        {
            ColumnSpacing = 10,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 16,
            Glyph = ContextMenuIconCatalog.OpenWith,
            Width = 24,
            Height = 24,
        };

        var labels = new StackPanel { Spacing = 2 };
        labels.Children.Add(new TextBlock
        {
            Text = application.MenuLabel,
            TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis,
        });
        labels.Children.Add(new TextBlock
        {
            Text = OpenWithSourceLabel(application),
            Opacity = 0.66,
            FontSize = 12,
            TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis,
        });

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(icon);
        grid.Children.Add(labels);

        return new ListViewItem
        {
            Content = grid,
            Tag = application,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
    }

    private static string OpenWithSourceLabel(OpenWithApplication application)
    {
        if (application.IsFavorite)
        {
            return "Pinned";
        }

        if (application.IsRecent)
        {
            return "Recent";
        }

        return application.Source switch
        {
            "registered" => "Installed",
            "suggested" => "Suggested",
            _ => "Other",
        };
    }

    private static string ExtensionLabelFor(FileRow row)
    {
        var extension = OpenWithPreferences.NormalizeExtension(row.Extension);
        return extension == "*" ? "files without an extension" : extension;
    }
}
