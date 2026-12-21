using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.PluginSdk;

namespace SimpleFile.App;

/// <summary>
/// One plugin's dialogs, shown through <see cref="DialogHost"/> so they queue behind any other open
/// dialog. The message and confirm dialogs name the plugin; a dialog the plugin builds (ShowDialogAsync) shows as built.
/// </summary>
internal sealed class PluginDialogs : IPluginDialogs, IPluginFolderLabels
{
    private readonly PluginWorkspaceView? _workspace;
    private readonly string _pluginId;
    private readonly DispatcherQueue _dispatcher;
    private readonly Func<XamlRoot?> _xamlRoot;
    private readonly Func<string, string> _pluginName;
    private readonly Func<Task<string?>> _pickFolder;
    private readonly Action<string, bool> _notify;

    /// <param name="workspace">Optional folder authorization for this window.</param>
    /// <param name="notify">
    /// Shows a message-bar text titled with the plugin's name (message, isError); called on the window's thread.
    /// </param>
    public PluginDialogs(
        string pluginId,
        DispatcherQueue dispatcher,
        Func<XamlRoot?> xamlRoot,
        Func<string, string> pluginName,
        Func<Task<string?>> pickFolder,
        Action<string, bool> notify,
        PluginWorkspaceView? workspace = null)
    {
        _workspace = workspace;
        _pluginId = pluginId;
        _dispatcher = dispatcher;
        _xamlRoot = xamlRoot;
        _pluginName = pluginName;
        _pickFolder = pickFolder;
        _notify = notify;
    }

    /// <summary>
    /// Queues the message to the window's thread, even from that thread, and returns at once; a closed window drops it.
    /// </summary>
    public void Notify(string message, bool isError)
    {
        ArgumentNullException.ThrowIfNull(message);
        _dispatcher.TryEnqueue(() => _notify(message, isError));
    }

    public Task ShowMessageAsync(string title, string message, CancellationToken ct) =>
        PluginUiDispatch.RunAsync(_dispatcher, async () =>
        {
            await ShowAsync(CreateDialog(title, message, closeLabel: "OK"), ct);
            return true;
        });

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, CancellationToken ct) =>
        PluginUiDispatch.RunAsync(_dispatcher, async () =>
        {
            var dialog = CreateDialog(title, message, closeLabel: "Cancel");
            dialog.PrimaryButtonText = string.IsNullOrWhiteSpace(confirmLabel) ? "OK" : confirmLabel;
            dialog.DefaultButton = ContentDialogButton.Primary;
            return await ShowAsync(dialog, ct) == ContentDialogResult.Primary;
        });

    public Task<IPluginLabelFolder?> ConfirmLabelFolderAsync(string folder, bool recursive, bool automatic, CancellationToken ct) =>
        PluginUiDispatch.RunAsync<IPluginLabelFolder?>(_dispatcher, async () =>
        {
            ct.ThrowIfCancellationRequested();
            var view = _workspace ?? throw new InvalidOperationException("Folder labeling is unavailable.");
            var target = recursive ? "this folder and its subfolders" : "this folder only";
            var method = automatic ? "Matching labels will be added without individual review."
                : "You will review each group of suggestions before adding labels.";
            var dialog = CreateDialog("Allow folder labeling?",
                $"Allow label additions in {target}?\n\n{folder}\n\n{method} Each changed group has its own Undo.", "Cancel");
            dialog.PrimaryButtonText = automatic ? "Allow automatic additions" : "Review folder";
            if (await ShowAsync(dialog, ct) != ContentDialogResult.Primary) return null;
            ct.ThrowIfCancellationRequested();
            return view.OpenFolder(folder, recursive);
        });

    public Task<string?> PickFolderAsync(CancellationToken ct) =>
        PluginUiDispatch.RunAsync(_dispatcher, async () =>
        {
            ct.ThrowIfCancellationRequested();
            return await _pickFolder();
        });

    /// <summary>
    /// Shows a dialog the plugin built through the same gate as SumaFile's own dialogs. A dialog without a
    /// <c>XamlRoot</c> opens on the main window; a plugin window sets its own.
    /// </summary>
    public Task<PluginDialogResult> ShowDialogAsync(object contentDialog, CancellationToken ct)
    {
        if (contentDialog is not ContentDialog dialog)
        {
            throw new ArgumentException("contentDialog must be a Microsoft.UI.Xaml.Controls.ContentDialog.", nameof(contentDialog));
        }

        return PluginUiDispatch.RunAsync(_dispatcher, async () =>
        {
            dialog.XamlRoot ??= _xamlRoot() ?? throw new InvalidOperationException("SumaFile's window is not ready for dialogs.");
            return ToPluginResult(await ShowAsync(dialog, ct));
        });
    }

    internal static PluginDialogResult ToPluginResult(ContentDialogResult result) => result switch
    {
        ContentDialogResult.Primary => PluginDialogResult.Primary,
        ContentDialogResult.Secondary => PluginDialogResult.Secondary,
        _ => PluginDialogResult.None,
    };

    private ContentDialog CreateDialog(string title, string message, string closeLabel)
    {
        var root = _xamlRoot() ?? throw new InvalidOperationException("SumaFile's window is not ready for dialogs.");
        return new ContentDialog
        {
            Title = title,
            Content = new StackPanel
            {
                Spacing = 8,
                MaxWidth = 460,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    new TextBlock
                    {
                        Text = $"From the {_pluginName(_pluginId)} plugin",
                        FontSize = 12,
                        Opacity = 0.72,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
            CloseButtonText = closeLabel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The callback can run after the plugin window closed; Hide on a dialog whose XamlRoot is gone throws, and from a
        // dispatcher callback nothing would catch it (DialogHost.RunWithProgressAsync guards its hides the same way).
        using var registration = ct.Register(() => _dispatcher.TryEnqueue(() =>
        {
            if (dialog.XamlRoot is null)
            {
                return;
            }

            try
            {
                dialog.Hide();
            }
            catch (Exception)
            {
                // Its window is going: the dialog is not showing any more.
            }
        }));
        var result = await DialogHost.ShowAsync(dialog, ct);
        ct.ThrowIfCancellationRequested();
        return result;
    }
}

/// <summary>Runs plugin-requested UI work on the window's thread and hands the result back to any thread.</summary>
internal static class PluginUiDispatch
{
    /// <summary>Runs <paramref name="work"/> inline when already on the window's thread, otherwise queues it there.</summary>
    public static Task<T> RunAsync<T>(DispatcherQueue dispatcher, Func<Task<T>> work)
    {
        if (dispatcher.HasThreadAccess)
        {
            return work();
        }

        return EnqueueAsync(dispatcher, work);
    }

    /// <summary>
    /// Always queues <paramref name="work"/> to the window's thread, even from that thread, so a plugin's call can never
    /// re-enter the host method that is running it (a workspace sync, a layout pass) inline.
    /// </summary>
    public static Task<T> EnqueueAsync<T>(DispatcherQueue dispatcher, Func<Task<T>> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = dispatcher.TryEnqueue(async () =>
        {
            try
            {
                completion.TrySetResult(await work());
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        if (!queued)
        {
            completion.TrySetException(new InvalidOperationException("SumaFile's window has closed."));
        }

        return completion.Task;
    }
}
