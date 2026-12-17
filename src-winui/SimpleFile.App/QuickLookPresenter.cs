using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

/// <summary>Owns the lightbox and its preview resources. Only selection and virtual rows need the window.</summary>
internal sealed class QuickLookPresenter(
    FrameworkElement root, Func<ExplorerWorkspace?> currentWorkspace, UtilityOperationRegistry operations,
    UiActionRunner actions, Func<PaneId, System.Collections.IList> rowsForPane,
    Func<PaneId, bool> singleSelection, Action<PaneId, FileRow> reveal, Action sync)
{
    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // Same text budget as the preview pane, so Quick Look never shows less than the pane does.
    private const int QuickLookTextBudget = 2_000_000;

    /// <summary>
    /// Quick Look is a lightbox: wide, the file name as the header with the item's place among the
    /// pane's rows beside it, Left / Right step to the adjacent item in the active pane, Space or
    /// Escape close. An image zooms with + and - (0 fits it again) or Ctrl+wheel; a text file that
    /// can be rendered (Markdown, HTML...) switches between its source and the rendered view.
    /// Folders open Properties instead.
    /// </summary>
    internal async Task ShowQuickLookAsync(FileRow row)
    {
        if (currentWorkspace() is not { } workspace || root.XamlRoot is not { } xamlRoot) return;
        var fileOps = workspace.FileOps;
        var pane = workspace.ActivePane;
        var path = workspace.Pane(pane).Path;
        using var session = new InspectionSession(operations, nameof(ShowQuickLookAsync), () =>
            currentWorkspace() == workspace && workspace.FileOps == fileOps && workspace.Pane(pane).Path == path
            && root.XamlRoot == xamlRoot);
        var windowWidth = root.ActualWidth;
        var windowHeight = root.ActualHeight;
        var width = Math.Max(480, windowWidth > 0 ? windowWidth * 0.8 : 720);
        var previewHeight = Math.Max(240, windowHeight > 0 ? windowHeight * 0.62 : 480);
        var host = new Grid { Width = width, MinHeight = 200 };

        // Take ownership inside the progress callback. Even a failed or skipped presentation
        // must release an already-created WebView or media player.
        var initial = await DialogHost.RunWithProgressAsync(
            xamlRoot, "Quick Look", $"Loading {row.Name}…", async (_, token) =>
            {
                var (body, cleanup) = await LoadQuickLookBodyAsync(row, fileOps, workspace, width, previewHeight, token);
                return session.AcceptPreview(token, cleanup) ? body : null;
            }, session.Token);
        if (initial is null || !session.IsCurrent) return;
        host.Children.Add(initial);

        // Work in absolute pane offsets. The compact display cache may skip entire pages.
        System.Collections.IList PaneRows() => rowsForPane(pane);

        static int PositionIn(System.Collections.IList rows, FileRow item)
        {
            var index = rows.IndexOf(item);
            if (index >= 0) return index;
            var replacement = rows switch
            {
                VirtualSearchRows results => results.Find(item.Path),
                VirtualFileRows window => window.Loaded.FirstOrDefault(candidate => PathRules.SameListedPath(candidate.Path, item.Path)),
                _ => rows.OfType<FileRow>().FirstOrDefault(candidate => PathRules.SameListedPath(candidate.Path, item.Path)),
            };
            return replacement is null ? -1 : rows.IndexOf(replacement);
        }

        string PositionOf(FileRow item)
        {
            var rows = PaneRows();
            var index = PositionIn(rows, item);
            return QuickLookText.Position(index, rows.Count);
        }

        var dialog = new ContentDialog
        {
            Title = QuickLookTitle(row.Name, PositionOf(row)),
            Content = host,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot,
            KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, row.Name);
        dialog.Resources["ContentDialogMaxWidth"] = width + 64;
        dialog.Resources["ContentDialogMaxHeight"] = previewHeight + 200;

        // Browsing previews must not discard a set of files prepared for a later operation.
        var followSelection = singleSelection(pane);
        var current = row;
        CancellationTokenSource? navigationCts = null;
        CancellationTokenSource? pageRead = null;
        async Task StepAsync(int delta)
        {
            if (!session.IsCurrent) return;
            var rows = PaneRows();
            var index = PositionIn(rows, current);
            var nextIndex = index + delta;
            if (index < 0 || nextIndex < 0 || nextIndex >= rows.Count)
            {
                return;
            }

            if (rows is VirtualFileRows window && window.LoadedAt(nextIndex) is null)
            {
                // Fetch the adjacent page without unpinning the current selection. Close,
                // navigation, another key or a change of sort must invalidate the request.
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                var identity = window.Identity;
                pageRead?.Cancel();
                pageRead = pending;
                try
                {
                    if (!await workspace.LoadSelectionAsync(pane, IndexRanges.Of((nextIndex, 1)), pending.Token, replacePins: false)
                        || pending.IsCancellationRequested || !session.IsCurrent) return;
                    sync();
                    if (!ReferenceEquals(rows, PaneRows()) || !ReferenceEquals(window.Identity, identity)
                        || PositionIn(rows, current) != index) return;
                }
                catch (OperationCanceledException) { return; }
                finally { if (pageRead == pending) pageRead = null; }
            }
            if (rows[nextIndex] is not FileRow { IsPending: false } adjacent) return;
            current = adjacent;
            if (followSelection)
            {
                reveal(pane, current);
            }
            dialog.Title = QuickLookTitle(current.Name, QuickLookText.Position(nextIndex, rows.Count));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, current.Name);
            navigationCts?.Cancel();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            navigationCts = cts;
            try
            {
                session.ClearPreview();
                host.Children.Clear();
                host.Children.Add(new ProgressRing
                {
                    IsActive = true,
                    Width = 32,
                    Height = 32,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var (body, bodyCleanup) = await LoadQuickLookBodyAsync(current, fileOps, workspace, width, previewHeight, cts.Token);
                if (!session.AcceptPreview(cts.Token, bodyCleanup)) return;
                host.Children.Clear();
                host.Children.Add(body);
            }
            finally
            {
                if (navigationCts == cts) navigationCts = null;
            }
        }

        void AddAccelerator(VirtualKey key, Action invoke)
        {
            var accelerator = new KeyboardAccelerator { Key = key };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                invoke();
            };
            dialog.KeyboardAccelerators.Add(accelerator);
        }

        // The image being shown, when the item is one: its body carries the view that zooms.
        bool Zoom(int delta)
        {
            if ((host.Children.FirstOrDefault() as FrameworkElement)?.Tag is not ScrollViewer image)
            {
                return false;
            }

            image.ChangeView(null, null, (float)QuickLookZoom.Step(image.ZoomFactor, delta));
            return true;
        }

        // The lightbox's own keys are taken before whatever has the focus inside it: the text of a file would
        // otherwise use Left and Right for its caret, and stepping would work for some files and not for others.
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Menu))
            {
                return;
            }

            e.Handled = e.Key switch
            {
                VirtualKey.Left => Step(-1),
                VirtualKey.Right => Step(1),
                // Plus and minus on the main keys (187, 189) and on the number pad; 0 fits the image again.
                VirtualKey.Add or (VirtualKey)187 => Zoom(1),
                VirtualKey.Subtract or (VirtualKey)189 => Zoom(-1),
                VirtualKey.Number0 or VirtualKey.NumberPad0 => Zoom(0),
                _ => false,
            };
        };

        bool Step(int delta)
        {
            pageRead?.Cancel();
            _ = actions.RunAsync("Quick Look", () => StepAsync(delta));
            return true;
        }

        AddAccelerator(VirtualKey.Space, dialog.Hide);
        dialog.Closed += (_, _) => session.Cancel();
        await DialogHost.ShowAsync(dialog, session.Token, hideOnCancellation: true);
    }

    /// <summary>The lightbox's header: the name, and beside it, smaller, the item's place among the pane's rows.</summary>
    private static Grid QuickLookTitle(string name, string position)
    {
        var title = new Grid { ColumnSpacing = 12 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
        var place = new TextBlock
        {
            Text = position,
            Style = (Style)Application.Current.Resources["SfMutedCaptionStyle"],
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(place, "QuickLook.Position");
        Grid.SetColumn(place, 1);
        title.Children.Add(place);
        return title;
    }

    /// <summary>The Quick Look body for one item: the preview only, no metadata card.</summary>
    internal static async Task<(UIElement Body, Action? Cleanup)> LoadQuickLookBodyAsync(
        FileRow row,
        FileOperationService? fileOps,
        ExplorerWorkspace? workspace,
        double width,
        double previewHeight,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (row.IsDir || fileOps is null)
        {
            body.Children.Add(PreviewPresenter.CreateFileTypePreviewIcon(row, 96));
            return (body, null);
        }

        Action? cleanup = null;
        try
        {
            var preview = await fileOps.ReadFilePreviewAsync(row.Path, QuickLookTextBudget, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (PreviewCapabilities.IsOnlineOnly(preview))
            {
                body.Children.Add(PreviewPresenter.CreateFileTypePreviewIcon(row, 96, attributesOnly: true));
                body.Children.Add(new TextBlock { Text = PreviewCapabilities.OnlineOnlyMessage, TextWrapping = TextWrapping.Wrap });
                return (body, null);
            }

            if (preview.FileType == "text" && preview.Content is not null)
            {
                var source = new TextBox
                {
                    Text = preview.Content,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                    FontSize = 12,
                    Height = previewHeight,
                };
                if (PreviewCapabilities.CanRenderAsHtml(row.Path, preview))
                {
                    cleanup = AddQuickLookRenderSwitch(
                        body,
                        source,
                        row.Path,
                        preview,
                        previewHeight,
                        rendered: workspace?.Settings.PreviewRenderHtml == true);
                }

                body.Children.Add(source);
            }
            else if (preview.FileType == "image"
                && await TryAddQuickLookImageAsync(body, row, preview, fileOps, width, previewHeight, cancellationToken))
            {
                // The image is in the body.
            }
            else if ((PreviewPathSupport.IsPdfPreviewType(preview.FileType) || PreviewPathSupport.IsMediaPreviewType(preview.FileType))
                && await PreviewPathSupport.CanUsePathBackedPreviewAsync(row.Path, preview.FileType, cancellationToken)
                && !cancellationToken.IsCancellationRequested
                && PreviewPresenter.TryCreatePathBackedPreview(
                    row,
                    preview,
                    previewHeight,
                    out var pathBackedPreview,
                    out var pathBackedPreviewCleanup)
                && pathBackedPreview is not null)
            {
                cleanup = pathBackedPreviewCleanup;
                body.Children.Add(pathBackedPreview);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                body.Children.Add(PreviewPresenter.CreateFileTypePreviewIcon(row, 96));
                body.Children.Add(new TextBlock { Text = PreviewPresenter.IconPreviewMessage(preview), TextWrapping = TextWrapping.Wrap });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            body.Children.Add(PreviewPresenter.CreateFileTypePreviewIcon(row, 96));
            body.Children.Add(new TextBlock { Text = exception.Message, TextWrapping = TextWrapping.Wrap });
        }

        return (body, cleanup);
    }

    /// <summary>
    /// Puts a Source | Rendered switch above a text file that can be rendered, as the preview pane has. It opens in
    /// the mode the pane is set to; the switch here changes this Quick Look only. The rendered view is made when it
    /// is first asked for, and the returned action closes it.
    /// </summary>
    private static Action AddQuickLookRenderSwitch(
        StackPanel body,
        TextBox source,
        string path,
        FilePreview preview,
        double previewHeight,
        bool rendered)
    {
        var selector = new SelectorBar { HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(selector, "QuickLook.RenderMode");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selector, "Preview mode");
        var sourceItem = new SelectorBarItem { Text = "Source" };
        var renderedItem = new SelectorBarItem { Text = "Rendered" };
        selector.Items.Add(sourceItem);
        selector.Items.Add(renderedItem);
        var renderedHost = new Grid { Height = previewHeight, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(renderedHost, "QuickLook.Rendered");
        Action? closeView = null;
        var closed = false;

        void Show(bool showRendered)
        {
            if (closed) return;
            if (showRendered && renderedHost.Children.Count == 0)
            {
                var view = PreviewPresenter.CreateQuickLookHtmlView(
                    PreviewHtmlRenderer.RenderDocument(path, preview), previewHeight, out var close);
                try
                {
                    renderedHost.Children.Add(view);
                    closeView = close;
                }
                catch
                {
                    close();
                    throw;
                }
            }

            renderedHost.Visibility = showRendered ? Visibility.Visible : Visibility.Collapsed;
            source.Visibility = showRendered ? Visibility.Collapsed : Visibility.Visible;
        }

        selector.SelectedItem = rendered ? renderedItem : sourceItem;
        selector.SelectionChanged += (_, _) => Show(ReferenceEquals(selector.SelectedItem, renderedItem));
        body.Children.Add(selector);
        body.Children.Add(renderedHost);
        Show(rendered);
        return () =>
        {
            closed = true;
            closeView?.Invoke();
            closeView = null;
        };
    }

    private static async Task<bool> TryAddQuickLookImageAsync(
        StackPanel body,
        FileRow row,
        FilePreview preview,
        FileOperationService fileOps,
        double maxWidth,
        double maxHeight,
        CancellationToken cancellationToken)
    {
        byte[]? imageData = string.IsNullOrWhiteSpace(preview.Content)
            ? null
            : Convert.FromBase64String(preview.Content);
        if (imageData is null || imageData.Length == 0)
        {
            try
            {
                imageData = await fileOps.RenderQuickLookImageAsync(row.Path, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return false;
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = await PreviewImageSourceFactory.FromBytesAsync(imageData, row.Path);
            cancellationToken.ThrowIfCancellationRequested();
            // The image opens fitted to the lightbox; the view around it zooms, up to eight times, and scrolls.
            var view = new ScrollViewer
            {
                Height = maxHeight,
                ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = (float)QuickLookZoom.Fit,
                MaxZoomFactor = (float)QuickLookZoom.Max,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new Image
                {
                    Source = source,
                    MaxWidth = Math.Max(1, maxWidth - 24),
                    MaxHeight = Math.Max(1, maxHeight - 24),
                    Stretch = Stretch.Uniform,
                },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(view, "QuickLook.Image");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(view, row.Name);
            body.Children.Add(view);
            body.Children.Add(new TextBlock
            {
                Text = "Zoom with + and -, or Ctrl and the mouse wheel. 0 fits the image again.",
                Style = (Style)Application.Current.Resources["SfMutedCaptionStyle"],
            });
            // ShowQuickLookAsync finds the view that zooms through the body.
            body.Tag = view;
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return false;
        }
    }

}
