using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>
/// Serializes <see cref="ContentDialog"/> presentation. WinUI allows one open ContentDialog per
/// XamlRoot and throws on a second <c>ShowAsync</c>; routing every dialog through this gate makes a
/// second request wait for the first to close instead of failing (or, from an unguarded handler,
/// terminating the process).
/// </summary>
internal static class DialogHost
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly List<ShownDialog> Shown = [];

    // The dialogs that wait for the gate, in the order they asked. Read and changed under the lock on Shown.
    private static readonly List<ShownDialog> Waiting = [];

    // The roots HideDialogsOn was called for: their windows are closing. A dialog that waited at the gate meanwhile is
    // never shown on one (DialogHostTests).
    private static readonly ClosedRootRegistry<XamlRoot> ClosedRoots = new ClosedRootRegistry<XamlRoot>();
    private static int _openCount;

    /// <summary>
    /// True while a dialog shown through the host is past the gate: it is open, or is being opened or closed. A
    /// dialog that still waits at the gate is not counted, so between one dialog closing and the next that waited
    /// going on this is false for a moment. <see cref="TryGetCurrent"/> says which dialog it is, and counts a
    /// waiting one too.
    /// </summary>
    public static bool IsDialogOpen => Volatile.Read(ref _openCount) > 0;

    /// <summary>
    /// What <see cref="TryGetCurrent"/> says of a dialog: the root it shows on, null when it has none or it cannot be
    /// read, and its title, null when it has none or its title is not text.
    /// </summary>
    internal readonly record struct DialogInfo(XamlRoot? Root, string? Title);

    /// <summary>
    /// True when a dialog shown through the host is open or waits to open, on any window, and then
    /// <paramref name="current"/> is the open one, or the first that waits when none has the gate at this moment.
    /// A dialog shown while this is true waits at the gate, unseen, until that one closes. Runs on the UI thread.
    /// </summary>
    internal static bool TryGetCurrent(out DialogInfo current)
    {
        ShownDialog? first;
        lock (Shown)
        {
            first = Shown.Count > 0 ? Shown[0] : Waiting.Count > 0 ? Waiting[0] : null;
        }

        current = first is null ? default : new DialogInfo(RootOf(first.Dialog), TitleOf(first.Dialog));
        return first is not null;
    }

    /// <summary>
    /// Shows <paramref name="dialog"/> now, or not at all: when another dialog is open or waits to open it returns
    /// null and <paramref name="dialog"/> does not wait at the gate. For a dialog asked for from a window other than
    /// the one that is being answered, where it would open later, on its own, behind whatever the user does next.
    /// Every dialog is shown from the UI thread, so no other can take the gate between the look and the show.
    /// </summary>
    public static async Task<ContentDialogResult?> ShowIfFreeAsync(ContentDialog dialog)
    {
        if (TryGetCurrent(out _))
        {
            return null;
        }

        return await ShowAsync(dialog);
    }

    /// <summary>
    /// Shows <paramref name="dialog"/> once no other dialog shown through the host is open. Returns
    /// <see cref="ContentDialogResult.None"/> without showing it when, by the time it gets the gate, its root is gone or
    /// its window closed (<see cref="HideDialogsOn"/> recorded the root), so a dialog queued for a closed window never
    /// opens on the dead root and never holds the gate.
    /// </summary>
    public static async Task<ContentDialogResult> ShowAsync(
        ContentDialog dialog,
        CancellationToken cancellationToken = default,
        bool hideOnCancellation = false)
    {
        var shown = new ShownDialog(dialog);
        lock (Shown)
        {
            Waiting.Add(shown);
        }

        try
        {
            await Gate.WaitAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Cancelled while it waited: it no longer stands in line.
            lock (Shown)
            {
                Waiting.Remove(shown);
            }

            throw;
        }

        Interlocked.Increment(ref _openCount);
        lock (Shown)
        {
            Waiting.Remove(shown);
            Shown.Add(shown);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ClosedRoots.CanShowOn(RootOf(dialog)))
            {
                return ContentDialogResult.None;
            }

            // Popups live outside the window's visual tree. Without an explicit
            // theme they follow Windows even when the user chose one in Settings.
            if (dialog.XamlRoot?.Content is FrameworkElement owner)
                dialog.RequestedTheme = owner.RequestedTheme;
            var showing = dialog.ShowAsync().AsTask();
            // Decide after acquiring the gate. A cancelled waiter must never get a late dialog.
            // Progress dialogs manage their own close sequence until file receipts arrive.
            using var cancel = hideOnCancellation && cancellationToken.CanBeCanceled
                ? HideOnCancellation(shown, cancellationToken) : default;
            // A dialog on a window that closes may never complete its ShowAsync. HideDialogsOn completes Hidden, so the
            // gate is released either way.
            if (await Task.WhenAny(showing, shown.Hidden.Task) == showing)
            {
                return await showing;
            }

            _ = showing.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return ContentDialogResult.None;
        }
        finally
        {
            lock (Shown)
            {
                Shown.Remove(shown);
            }

            Interlocked.Decrement(ref _openCount);
            Gate.Release();
        }
    }

    private static CancellationTokenRegistration HideOnCancellation(ShownDialog shown, CancellationToken token)
    {
        var queue = shown.Dialog.DispatcherQueue;
        return token.Register(() =>
        {
            queue.TryEnqueue(() =>
            {
                // A conflict dialog can be reused. A queued callback belongs to one presentation.
                lock (Shown)
                {
                    if (!Shown.Contains(shown)) return;
                }
                try { shown.Dialog.Hide(); }
                catch (Exception error)
                {
                    // Never release the gate under a live dialog or throw out of a dispatcher callback.
                    if (!ClosedRoots.CanShowOn(RootOf(shown.Dialog))) shown.Hidden.TrySetResult();
                    else StartupLog.Record($"UI HideOnCancellation ({error.GetType().Name})", null);
                }
            });
        });
    }

    /// <summary>
    /// Hides every dialog shown through the host on <paramref name="root"/>, and releases its <see cref="ShowAsync"/>
    /// even if WinUI never completes the dialog's own <c>ShowAsync</c> (its window is closing). Runs on the UI thread;
    /// returns how many dialogs it hid. The plugin window host calls it before it closes a plugin window. It also
    /// records <paramref name="root"/> as closed, so a dialog still waiting at the gate for that window is not shown.
    /// </summary>
    internal static int HideDialogsOn(XamlRoot? root)
    {
        if (root is null)
        {
            return 0;
        }

        ClosedRoots.MarkClosed(root);
        ShownDialog[] candidates;
        lock (Shown)
        {
            candidates = [.. Shown];
        }

        var hidden = 0;
        foreach (var shown in candidates)
        {
            if (!IsOn(shown.Dialog, root))
            {
                continue;
            }

            hidden++;
            try
            {
                shown.Dialog.Hide();
            }
            catch (Exception)
            {
                // The window is already going: the dialog is not showing any more, and Hidden releases its ShowAsync.
            }

            shown.Hidden.TrySetResult();
        }

        return hidden;
    }

    /// <summary>
    /// Runs <paramref name="work"/> behind a modal "working" dialog with a progress ring, a
    /// status line the work can update, and a Cancel button that cancels the token. Returns the
    /// work's result. A mutation can return a receipt for the work completed before cancellation.
    /// </summary>
    public static async Task<T> RunWithProgressAsync<T>(
        XamlRoot xamlRoot,
        string title,
        string detail,
        Func<IProgress<string>, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default,
        int showAfterMilliseconds = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var status = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new ProgressRing { IsActive = true, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Left },
                    status,
                },
            },
            CloseButtonText = "Cancel",
            XamlRoot = xamlRoot,
        };
        var stopping = false;
        var progress = new Progress<string>(message =>
        {
            if (!stopping) status.Text = message;
        });
        var completed = false;
        var workTask = work(progress, cts.Token);
        if (showAfterMilliseconds > 0 && !workTask.IsCompleted)
        {
            await Task.WhenAny(workTask, Task.Delay(showAfterMilliseconds, cts.Token));
        }

        if (workTask.IsCompleted || cts.IsCancellationRequested)
        {
            return await workTask;
        }

        // Send Cancel before the close animation. Keep showing progress until the service has
        // finished stopping so another action cannot start while the first is still changing files.
        dialog.Closing += (_, args) =>
        {
            if (workTask.IsCompleted || !ClosedRoots.CanShowOn(RootOf(dialog))) return;
            args.Cancel = true;
            if (stopping) return;
            stopping = true;
            status.Text = "Stopping after the current operation…";
            dialog.CloseButtonText = "Stopping…";
            cts.Cancel();
        };
        // Both hides may run after the dialog's window closed; Hide on a dialog whose XamlRoot is gone throws, and from
        // these callbacks nothing would catch it.
        dialog.Opened += (_, _) =>
        {
            if (!completed || dialog.XamlRoot is null)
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
        };
        _ = workTask.ContinueWith(
            _ => dialog.DispatcherQueue.TryEnqueue(() =>
            {
                completed = true;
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
            }),
            TaskScheduler.Default);

        if (!workTask.IsCompleted)
        {
            try
            {
                await ShowAsync(dialog, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled while waiting for the gate. Still collect any completed file receipts.
            }
        }

        if (!workTask.IsCompleted)
        {
            // The window closed before the work finished.
            cts.Cancel();
        }

        return await workTask;
    }

    public static async Task RunWithProgressAsync(
        XamlRoot xamlRoot,
        string title,
        string detail,
        Func<IProgress<string>, CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        await RunWithProgressAsync<bool>(
            xamlRoot,
            title,
            detail,
            async (progress, token) =>
            {
                await work(progress, token);
                return true;
            },
            cancellationToken);
    }

    /// <summary>True when <paramref name="dialog"/> shows on <paramref name="root"/>; false when its root cannot be read.</summary>
    private static bool IsOn(ContentDialog dialog, XamlRoot root) => ReferenceEquals(RootOf(dialog), root);

    /// <summary>The dialog's root, or null when it has none or it cannot be read (its window is going).</summary>
    private static XamlRoot? RootOf(ContentDialog dialog)
    {
        try
        {
            return dialog.XamlRoot;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The dialog's title when it is text, or null when it has none or it cannot be read.</summary>
    private static string? TitleOf(ContentDialog dialog)
    {
        try
        {
            return dialog.Title is string title && !string.IsNullOrWhiteSpace(title) ? title.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>A dialog inside <see cref="ShowAsync"/>; <see cref="HideDialogsOn"/> completes <see cref="Hidden"/>.</summary>
    private sealed class ShownDialog(ContentDialog dialog)
    {
        public ContentDialog Dialog { get; } = dialog;

        public TaskCompletionSource Hidden { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
