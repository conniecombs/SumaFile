using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

/// <summary>Shows a single item's properties or compares the counts and sizes of selected folders.</summary>
internal sealed class PropertiesPresenter(
    FrameworkElement root, Func<ExplorerWorkspace?> currentWorkspace, UtilityOperationRegistry operations,
    UiActionRunner actions, Action<string> setStatus, Action<string, string, InfoBarSeverity> notify)
{
    private Brush Brush(string key) => ThemeResourceLookup.Brush(root, key);

    private InspectionSession Begin(ExplorerWorkspace workspace, string kind)
    {
        var fileOps = workspace.FileOps;
        var pane = workspace.ActivePane;
        var path = workspace.Pane(pane).Path;
        var xamlRoot = root.XamlRoot;
        return new InspectionSession(operations, kind, () => currentWorkspace() == workspace
            && workspace.FileOps == fileOps && workspace.Pane(pane).Path == path
            && xamlRoot is not null && root.XamlRoot == xamlRoot);
    }

    // Background-menu Properties uses the pane's folder. Reuse the entry when rendering it.
    internal async Task ShowCurrentFolderPropertiesAsync()
    {
        if (currentWorkspace() is not { FileOps: { } fileOps } workspace) return;
        var path = workspace.Active.Path;
        var pane = workspace.ActivePane;
        if (string.IsNullOrWhiteSpace(path)) return;

        using var session = Begin(workspace, "Properties");
        if (!session.IsCurrent) return;
        FileEntry entry;
        try
        {
            entry = await fileOps.GetEntryInfoAsync(path, session.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (session.IsCurrent) notify("Properties", exception.Message, InfoBarSeverity.Warning);
            return;
        }

        if (!session.IsCurrent) return;
        await PresentPropertiesAsync(workspace, FileRow.From(entry, pane: pane), session, entry);
    }

    internal async Task ShowPropertiesForRowAsync(ExplorerWorkspace workspace, FileRow row)
    {
        using var session = Begin(workspace, "Properties");
        if (session.IsCurrent) await PresentPropertiesAsync(workspace, row, session, null);
    }

    private async Task PresentPropertiesAsync(
        ExplorerWorkspace workspace, FileRow row, InspectionSession session, FileEntry? info)
    {
        if (workspace.FileOps is not { } fileOps) return;
        var folder = workspace.Active.Path;
        // A heading for the item, then one titled card per group, each a two-column label/value table.
        var rows = new StackPanel { Spacing = 14, Width = 480 };
        var heading = new StackPanel { Spacing = 2 };
        heading.Children.Add(new TextBlock
        {
            Text = row.Name,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        heading.Children.Add(new TextBlock { Text = row.TypeText, FontSize = 12, Foreground = Brush("SfTextMutedBrush") });
        rows.Children.Add(heading);

        FileMetadata? metadata = null;
        LinkInfo? link = null;
        string? lookupError = null;
        try
        {
            info ??= await fileOps.GetEntryInfoAsync(row.Path, session.Token);
            if (!session.IsCurrent) return;

            if (!CloudAvailability.IsOnlineOnly(info) || workspace.Settings.ReadOnlineOnlyFiles)
            {
                try
                {
                    metadata = await fileOps.GetFileMetadataAsync(row.Path, session.Token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Core properties remain available when metadata extraction fails.
                    actions.RecordFailure(exception);
                }
            }

            if (!session.IsCurrent) return;
            link = await fileOps.GetLinkInfoAsync(row.Path, session.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            lookupError = exception.Message;
        }
        if (!session.IsCurrent) return;

        foreach (var section in InspectionDetails.PropertiesSections(row, folder, info, metadata, link))
        {
            PropertiesTable(PropertiesSection(rows, section.Title), section.Rows);
        }

        if (lookupError is not null)
        {
            PropertiesTable(PropertiesSection(rows, "Error"), [new InspectionDetailRow("Details", lookupError)]);
        }

        // The service refuses checksums for directories, so only files get the section.
        if (!row.IsDir) AddChecksumSection(rows, fileOps, row, info, session);

        var dialog = new ContentDialog
        {
            Title = "Properties",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                Padding = new Thickness(0, 0, 12, 0),
                Content = rows,
            },
            CloseButtonText = "Close",
            XamlRoot = root.XamlRoot,
        };
        if (row.IsDir) AddFolderCountSection(rows, dialog, fileOps, row, session);

        dialog.Closed += (_, _) => session.Cancel();
        await DialogHost.ShowAsync(dialog, session.Token, hideOnCancellation: true);
    }

    private void AddChecksumSection(
        StackPanel rows, FileOperationService fileOps, FileRow row, FileEntry? info, InspectionSession session)
    {
        var checksumText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 12,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };
        var checksumButton = new Button { Content = "Compute checksums", HorizontalAlignment = HorizontalAlignment.Left };
        var warnedOfDownload = false;
        checksumButton.Click += async (_, _) => await actions.RunAsync("Checksum", async () =>
        {
            if (!session.IsCurrent || !checksumButton.IsEnabled) return;
            // An online-only file is downloaded by a checksum: say so first, and go on at the second press.
            if (!warnedOfDownload && CloudAvailability.ChecksumWarning(info?.Attributes ?? row.AttributesText, info?.Size ?? row.Size) is { } warning)
            {
                warnedOfDownload = true;
                checksumText.Visibility = Visibility.Visible;
                checksumText.Text = warning;
                return;
            }

            checksumButton.IsEnabled = false;
            checksumText.Visibility = Visibility.Visible;
            checksumText.Text = "Computing…";
            try
            {
                var checksums = await fileOps.ComputeChecksumAsync(row.Path, session.Token);
                if (session.IsCurrent) checksumText.Text = InspectionDetails.ChecksumsText(checksums);
            }
            finally
            {
                if (session.IsCurrent) checksumButton.IsEnabled = true;
            }
        }, message => { if (session.IsCurrent) checksumText.Text = message; });
        var checksumSection = PropertiesSection(rows, "Checksums");
        checksumSection.Children.Add(checksumButton);
        checksumSection.Children.Add(checksumText);
    }

    private void AddFolderCountSection(
        StackPanel rows, ContentDialog dialog, FileOperationService fileOps, FileRow row, InspectionSession session)
    {
        // The count starts as the dialog opens. Walking a large tree can take a while, so the one button stops
        // the walk (and starts it again once stopped or failed), and closing the dialog stops it too.
        var metricsHost = PropertiesSection(rows, "Contents");
        var metricsStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("SfTextMutedBrush"),
        };
        var metricsButton = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(metricsButton, "Properties.FolderCount");
        metricsHost.Children.Add(metricsButton);
        metricsHost.Children.Add(metricsStatus);

        CancellationTokenSource? metricsCts = null;
        void Show(FolderCountState state, string? error = null)
        {
            var (status, button) = FolderCountPresentation.For(state, error);
            metricsStatus.Text = status;
            metricsButton.Content = button;
        }

        async Task CountAsync()
        {
            if (!session.IsCurrent || metricsCts is not null) return;
            Show(FolderCountState.Counting);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            metricsCts = cts;
            try
            {
                await LoadFolderMetricsIntoAsync(fileOps, row.Path, metricsHost, metricsStatus, metricsButton,
                    cts, session, () => Show(FolderCountState.Stopped));
            }
            finally { metricsCts = null; }
        }

        void Start() => _ = actions.RunAsync("Count folder", CountAsync,
            message => { if (session.IsCurrent) Show(FolderCountState.Failed, message); });
        metricsButton.Click += (_, _) =>
        {
            if (metricsCts is { } running) running.Cancel();
            else Start();
        };
        // A dialog waiting behind another one may never open. Do not start a recursive scan yet.
        dialog.Opened += (_, _) => Start();
    }

    /// <summary>Adds a titled card to the Properties dialog and returns the panel its content goes in.</summary>
    private StackPanel PropertiesSection(StackPanel host, string title)
    {
        var body = new StackPanel { Spacing = 8 };
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Brush("SfTextMutedBrush"),
        });
        section.Children.Add(new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("SfBorderBrush"),
            Background = Brush("SfBgSecondaryBrush"),
            Child = body,
        });
        host.Children.Add(section);
        return body;
    }

    /// <summary>Lays label/value rows out as a two-column table: muted labels left, selectable values right.</summary>
    private void PropertiesTable(StackPanel body, IReadOnlyList<InspectionDetailRow> details)
    {
        var table = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var detail in details)
        {
            var index = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = detail.Label, FontSize = 12, Foreground = Brush("SfTextMutedBrush"), TextWrapping = TextWrapping.Wrap };
            var value = new TextBlock { Text = detail.Value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(label, index);
            Grid.SetRow(value, index);
            Grid.SetColumn(value, 1);
            table.Children.Add(label);
            table.Children.Add(value);
        }

        body.Children.Add(table);
    }

    private async Task LoadFolderMetricsIntoAsync(
        FileOperationService fileOps,
        string path,
        StackPanel host,
        TextBlock status,
        Button button,
        CancellationTokenSource cts,
        InspectionSession session,
        Action onStopped)
    {
        try
        {
            var metrics = await fileOps.GetFolderMetricsAsync(path, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!session.IsCurrent) return;
            PropertiesTable(host, InspectionDetails.FolderMetricRows(metrics));
            host.Children.Remove(status);
            host.Children.Remove(button);
        }
        catch (OperationCanceledException)
        {
            if (session.IsCurrent) onStopped();
        }
    }

    internal async Task ShowFolderMetricsAsync(IReadOnlyList<FileRow> selected)
    {
        if (currentWorkspace() is not { FileOps: { } fileOps } workspace) return;
        var folders = selected.Where(row => row.IsDir).ToArray();
        if (folders.Length == 1)
        {
            // One folder: Properties measures it (Quick Look no longer shows folder metrics).
            await ShowPropertiesForRowAsync(workspace, folders[0]);
            return;
        }

        if (folders.Length == 0)
        {
            setStatus("Select two or more folders to compare metrics.");
            return;
        }

        var paths = folders.Select(f => f.Path).ToArray();

        using var session = Begin(workspace, nameof(ShowFolderMetricsAsync));
        if (!session.IsCurrent) return;
        var measured = await DialogHost.RunWithProgressAsync(
            root.XamlRoot,
            "Folder metrics",
            $"Measuring {paths.Length} folders…",
            async (progress, token) =>
            {
                var results = new List<KeyValuePair<string, FolderMetrics>>(paths.Length);
                for (var index = 0; index < paths.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = paths[index];
                    progress.Report($"Measuring {index + 1} of {paths.Length}: {path}");
                    results.Add(new(path, await fileOps.GetFolderMetricsAsync(path, token)));
                    token.ThrowIfCancellationRequested();
                }

                return results;
            },
            session.Token);
        if (!session.IsCurrent)
        {
            return;
        }

        setStatus("");
        var content = new StackPanel { Spacing = 8, Width = 520 };
        content.Children.Add(new TextBlock
        {
            Text = "Files and folders are counted through every subfolder.",
            FontSize = 12,
            Foreground = Brush("SfTextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("SfBorderBrush"),
            Background = Brush("SfBgSecondaryBrush"),
            Child = FolderComparisonGrid(InspectionDetails.FolderComparison(measured)),
        });
        var dialog = new ContentDialog
        {
            Title = "Folder metrics comparison",
            Content = new ScrollViewer
            {
                MaxHeight = 440,
                Padding = new Thickness(0, 0, 12, 0),
                Content = content,
            },
            CloseButtonText = "Close",
            XamlRoot = root.XamlRoot,
        };
        await DialogHost.ShowAsync(dialog, session.Token, hideOnCancellation: true);
    }

    /// <summary>
    /// The comparison as a table: one row per folder (its name over its path), right-aligned Files, Folders and Size
    /// columns, and the totals under a rule.
    /// </summary>
    private Grid FolderComparisonGrid(FolderComparisonTable comparison)
    {
        var table = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var column = 0; column < 3; column++)
        {
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        void Place(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            table.Children.Add(element);
        }

        TextBlock Cell(string text, bool header = false, bool strong = false) => new()
        {
            Text = text,
            FontSize = header ? 12 : 14,
            FontWeight = header || strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = Brush(header ? "SfTextMutedBrush" : "SfTextPrimaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsTextSelectionEnabled = !header,
        };

        void AddRow(FolderComparisonRow line, bool total)
        {
            var row = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (total)
            {
                // The rule sits in the row gap above the totals.
                var rule = new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, -5, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = Brush("SfBorderBrush"),
                };
                Grid.SetColumnSpan(rule, 4);
                Place(rule, row, 0);
            }

            var name = new StackPanel { Spacing = 1 };
            name.Children.Add(new TextBlock
            {
                Text = line.Name,
                FontWeight = total ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var path = new TextBlock
            {
                Text = line.Path,
                FontSize = 11,
                Foreground = Brush("SfTextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (!total)
            {
                ToolTipService.SetToolTip(path, line.Path);
            }

            name.Children.Add(path);
            Place(name, row, 0);
            Place(Cell(line.Files, strong: total), row, 1);
            Place(Cell(line.Folders, strong: total), row, 2);
            Place(Cell(line.Size, strong: total), row, 3);
        }

        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var folderHeader = Cell("Folder", header: true);
        folderHeader.HorizontalAlignment = HorizontalAlignment.Left;
        Place(folderHeader, 0, 0);
        Place(Cell("Files", header: true), 0, 1);
        Place(Cell("Folders", header: true), 0, 2);
        Place(Cell("Size", header: true), 0, 3);
        foreach (var line in comparison.Rows)
        {
            AddRow(line, total: false);
        }

        AddRow(comparison.Total, total: true);
        return table;
    }
}
