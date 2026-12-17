using System.Runtime.CompilerServices;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A dialog that waited at DialogHost's app-wide gate while its window closed must not be shown on the dead root:
/// <see cref="ClosedRootRegistry{TRoot}"/> holds the decision, and the source-shape tests pin how DialogHost uses it.
/// </summary>
public class DialogHostTests
{
    /// <summary>
    /// The Transfers window shows its options dialogs through DialogHost, and the app closes the window on a
    /// reconnect; the user can close it too. WinUI may never complete a dialog's ShowAsync once its window has
    /// closed, and the dialog then held the app-wide gate: no dialog in the app opened again. The window hides its
    /// dialogs as it closes, as the plugin windows do.
    /// </summary>
    [Fact]
    public void TheTransfersWindowHidesItsDialogsWhenItCloses()
    {
        var window = UiAuditSprint3Tests.Read("TransferProgressWindow.xaml.cs").ReplaceLineEndings("\n");
        var closed = UiAuditSprint3Tests.Slice(window, "Closed += (_, _) =>", "};");

        Assert.Contains("DialogHost.HideDialogsOn(", closed);
    }

    /// <summary>
    /// Settings shows dialogs through DialogHost too ("Discard changes?", the transfer defaults, plugin consent).
    /// Closing it hides them, and a second close while "Discard changes?" is open does not queue a second one
    /// behind the gate for a window that the first one then closes; a failure there does not end the app.
    /// </summary>
    [Fact]
    public void TheSettingsWindowHidesItsDialogsAndAsksAboutDiscardingOnce()
    {
        var window = UiAuditSprint3Tests.Read("SettingsWindow.xaml.cs").ReplaceLineEndings("\n");
        var closed = UiAuditSprint3Tests.Slice(window, "private void OnClosed(object sender, WindowEventArgs args)", "\n    }\n");
        var closing = UiAuditSprint3Tests.Slice(window, "private async void OnAppWindowClosing(", "\n    }\n");

        Assert.Contains("DialogHost.HideDialogsOn(", closed);
        Assert.Contains("_askingToDiscard", closing);
        Assert.Contains("catch (Exception", closing);
    }

    [Fact]
    public void ClosedRootRegistry_RefusesANullOrClosedRootOnly()
    {
        var registry = new ClosedRootRegistry<object>();
        var open = new object();
        var closed = new object();

        registry.MarkClosed(closed);
        registry.MarkClosed(null);

        Assert.False(registry.CanShowOn(null));
        Assert.False(registry.CanShowOn(closed));
        Assert.True(registry.CanShowOn(open));
    }

    [Fact]
    public void ClosedRootRegistry_DoesNotKeepAClosedRootAlive()
    {
        var registry = new ClosedRootRegistry<object>();
        var weak = MarkClosedAndForget(registry);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(weak.TryGetTarget(out _));
    }

    [Fact]
    public void ShowAsync_ShowsNothingOnARootThatClosedWhileTheDialogWaitedAtTheGate()
    {
        var host = ReadApp("DialogHost.cs");
        var show = Body(host, "public static async Task<ContentDialogResult> ShowAsync(");
        var gate = show.IndexOf("await Gate.WaitAsync(", StringComparison.Ordinal);
        var check = show.IndexOf("ClosedRoots.CanShowOn(", StringComparison.Ordinal);
        var showing = show.IndexOf("dialog.ShowAsync()", StringComparison.Ordinal);
        Assert.True(gate >= 0 && check > gate, "ShowAsync must check the dialog's root after it acquired the gate.");
        Assert.True(showing > check, "ShowAsync must check the dialog's root before it shows the dialog.");
        Assert.Contains("return ContentDialogResult.None;", show[check..showing]);
        // The early return still releases the gate: the check sits inside the try whose finally releases it.
        var tryBlock = show.IndexOf("try", gate, StringComparison.Ordinal);
        Assert.True(tryBlock > gate && tryBlock < check, "The root check must sit inside the try that releases the gate.");
        Assert.Contains("Gate.Release()", show[show.LastIndexOf("finally", StringComparison.Ordinal)..]);

        var hide = Body(host, "internal static int HideDialogsOn(XamlRoot? root)");
        var mark = hide.IndexOf("ClosedRoots.MarkClosed(root)", StringComparison.Ordinal);
        Assert.True(mark >= 0, "HideDialogsOn must record the closed root.");
        Assert.True(mark < hide.IndexOf("lock (Shown)", StringComparison.Ordinal), "The root is recorded before the shown dialogs are read.");
        Assert.Contains("new ClosedRootRegistry<XamlRoot>()", host);
    }

    /// <summary>
    /// The host can say which dialog is open or waits to open, on which root and under which title, and can show
    /// a dialog now or not at all. IsDialogOpen still counts only the dialogs that are past the gate, as the
    /// reveal timer of the Transfers window and the shortcut guard read it; a dialog that waits is listed apart.
    /// </summary>
    [Fact]
    public void TheHostSaysWhichDialogIsOpenOrWaits_AndIsDialogOpenCountsWhatItCounted()
    {
        var host = ReadApp("DialogHost.cs");
        Assert.Contains("public static bool IsDialogOpen => Volatile.Read(ref _openCount) > 0;", host);
        Assert.Contains("internal readonly record struct DialogInfo(XamlRoot? Root, string? Title);", host);

        var show = Body(host, "public static async Task<ContentDialogResult> ShowAsync(");
        var waits = show.IndexOf("Waiting.Add(shown);", StringComparison.Ordinal);
        var gate = show.IndexOf("await Gate.WaitAsync(", StringComparison.Ordinal);
        var counted = show.IndexOf("Interlocked.Increment(ref _openCount);", StringComparison.Ordinal);
        var open = show.IndexOf("Shown.Add(shown);", StringComparison.Ordinal);
        Assert.True(waits >= 0 && waits < gate, "A dialog is listed as waiting before it waits at the gate.");
        Assert.True(gate < counted && counted < open, "A dialog is counted as open only once it has the gate.");
        // A wait that is cancelled leaves the line, and a dialog that got the gate is no longer waiting.
        Assert.Equal(2, show.Split("Waiting.Remove(shown);").Length - 1);
        Assert.Contains("Waiting.Remove(shown);", show[gate..counted]);
        Assert.Contains("throw;", show[gate..counted]);

        var current = Body(host, "internal static bool TryGetCurrent(out DialogInfo current)");
        Assert.Contains("Shown.Count > 0 ? Shown[0] : Waiting.Count > 0 ? Waiting[0] : null", current);
        Assert.Contains("new DialogInfo(RootOf(first.Dialog), TitleOf(first.Dialog))", current);

        // Now or not at all: nothing is left waiting at the gate.
        var ifFree = Body(host, "public static async Task<ContentDialogResult?> ShowIfFreeAsync(ContentDialog dialog)");
        var look = ifFree.IndexOf("if (TryGetCurrent(out _))", StringComparison.Ordinal);
        Assert.True(look >= 0 && look < ifFree.IndexOf("await ShowAsync(dialog)", StringComparison.Ordinal));
        Assert.Contains("return null;", ifFree);
        Assert.DoesNotContain("Gate.", ifFree);
    }

    /// <summary>
    /// Transfer defaults and a task's Options did nothing while a question was open in another window: the dialog
    /// waited behind it, unseen, and every further click queued another. The Transfers window now takes one
    /// request at a time, says in a notice of its own which question is waiting and brings that window to the
    /// front, and its two handlers cannot end the app.
    /// </summary>
    [Fact]
    public void TheTransfersWindowAsksForTheOptionsOnceAtATime_AndSaysWhatTheyWaitBehind()
    {
        var window = ReadApp("TransferProgressWindow.xaml.cs").ReplaceLineEndings("\n");
        foreach (var signature in new[] { "private async void OnDefaultsClicked(", "private async void OnTaskOptionsClicked(" })
        {
            var handler = Body(window, signature);
            var pending = handler.IndexOf("_optionsRequested = true;", StringComparison.Ordinal);
            var awaits = handler.IndexOf("await ", StringComparison.Ordinal);
            Assert.Contains("|| _optionsRequested)", handler);
            Assert.True(pending >= 0 && pending < awaits, $"{signature} must mark the request before its first await.");
            Assert.True(handler.IndexOf("try", StringComparison.Ordinal) < awaits, $"{signature} must await inside a try.");
            Assert.Contains("catch (Exception error)", handler);
            Assert.Contains("_optionsRequested = false;", handler[handler.LastIndexOf("finally", StringComparison.Ordinal)..]);
            Assert.Contains("CanOpenOptions(forOneTask: ", handler);
            Assert.Contains("notice: ShowOptionsNotice", handler);
            Assert.DoesNotContain("ContentDialog", handler);
        }

        var canOpen = Body(window, "private bool CanOpenOptions(");
        Assert.Contains("HideNotice();", canOpen);
        Assert.Contains("DialogHost.TryGetCurrent(out var other)", canOpen);
        Assert.Contains("TransferOptionsText.WaitsBehindAnotherDialog(other.Title, forOneTask)", canOpen);

        var notice = Body(window, "private void ShowOptionsNotice(TransferOptionsNotice notice)");
        Assert.Contains("SecondaryWindowChrome.WindowFor(root, _mainWindow)", notice);
        Assert.Contains("SecondaryWindowChrome.BringToFront(window)", notice);
        Assert.Contains("_noticeIsAboutADialog = notice.WaitsBehind is not null;", notice);

        // Back in the window after the question was answered, the notice that named it is taken away; a notice of a
        // failure stays until it is dismissed.
        Assert.Contains("Activated += OnWindowActivated;", window);
        var back = Body(window, "private void OnWindowActivated(object sender, WindowActivatedEventArgs args)");
        Assert.Contains("_noticeIsAboutADialog", back);
        Assert.Contains("args.WindowActivationState != WindowActivationState.Deactivated", back);
        Assert.Contains("!DialogHost.TryGetCurrent(out _)", back);
        Assert.Contains("HideNotice();", back);
        Assert.Contains("_noticeIsAboutADialog = false;", Body(window, "private void HideNotice()"));
        // The window shows no dialog of its own for any of this.
        Assert.DoesNotContain("DialogHost.ShowAsync(", window);
        Assert.DoesNotContain("new ContentDialog", window);

        var xaml = ReadApp("TransferProgressWindow.xaml");
        Assert.Matches(new System.Text.RegularExpressions.Regex(
            "<InfoBar\\s+x:Name=\"NoticeBar\"\\s+Closed=\"OnNoticeClosed\"\\s+IsClosable=\"True\"\\s+IsOpen=\"False\""), xaml);
        Assert.Contains("private void OnNoticeClosed(InfoBar sender, InfoBarClosedEventArgs args)", window);

        // The main window is where a transfer's questions are asked: the Transfers window is told which it is.
        Assert.Contains("window.Start(_transfer, _workspace?.FileOps, this);", ReadApp("MainWindow.FileOperations.cs"));
        var chrome = ReadApp("SecondaryWindowChrome.cs");
        var front = Body(chrome, "public static void BringToFront(Window window)");
        Assert.Contains("presenter.Restore();", front);
        Assert.Contains("window.Activate();", front);
        Assert.Contains("catch (Exception)", front);
    }

    /// <summary>
    /// Reading the settings, showing the dialog and saving fail apart, each under its own name: a read that
    /// failed was reported as "could not be saved". With a place to say it, the dialog reports there, opens no
    /// second dialog to report in, does not wait behind another window's dialog, and lets nothing out.
    /// </summary>
    [Fact]
    public void TheTransferOptionsReportToTheWindowThatAskedAndNeverInASecondDialog()
    {
        var options = ReadApp("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        var show = Body(options, "public static async Task ShowAsync(XamlRoot root, ISettingsBackend backend");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(show, "new ContentDialog\\b"));
        Assert.Equal(3, show.Split("catch (Exception error) when (notice is not null)").Length - 1);
        Assert.DoesNotContain("catch (Exception error)\n", show);

        int At(string text)
        {
            var at = show.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at >= 0, text);
            return at;
        }

        Assert.True(At("TransferPolicyStore.LoadAsync(backend)") < At("TransferOptionsText.NotRead(error.Message)"));
        Assert.True(At("TransferOptionsText.NotRead(error.Message)") < At("new TransferOptionsForm("));
        Assert.True(At("new TransferOptionsForm(") < At("TransferOptionsText.NotShown(error.Message)"));
        Assert.True(At("TransferOptionsText.NotShown(error.Message)") < At("TransferPolicyStore.SaveChangesAsync("));
        Assert.True(At("TransferPolicyStore.SetOverrideAsync(") < At("TransferOptionsText.NotSaved(error.Message)"));

        // With a notice the dialog is shown now or not at all; only a caller without one waits its turn.
        Assert.True(At("if (notice is null)") < At("result = await DialogHost.ShowAsync(dialog);"));
        Assert.True(At("result = await DialogHost.ShowAsync(dialog);") < At("await DialogHost.ShowIfFreeAsync(dialog) is { } answer"));
        Assert.True(At("await DialogHost.ShowIfFreeAsync(dialog) is { } answer") < At("TransferOptionsText.WaitsBehindAnotherDialog(other.Title, forOneTask: operation is not null)"));

        // The window that reports takes one request at a time, so it does not wait without end for the file
        // service: a read or a save that is not answered in time is a failure that says so.
        Assert.Contains("var bounded = notice is not null;", show);
        Assert.Equal(3, show.Split("await AnsweredAsync(TransferPolicyStore.").Length - 1);
        var answered = Body(options, "private static async Task AnsweredAsync(Task call, bool bounded, bool saving)");
        Assert.Contains("await call.WaitAsync(TimeSpan.FromSeconds(AnswerSeconds));", answered);
        Assert.Contains("throw new TimeoutException(TransferOptionsText.NoAnswer(AnswerSeconds, saving));", answered);
        Assert.Contains("private const int AnswerSeconds = 15;", options);

        var tell = Body(options, "private static void Tell(");
        Assert.Contains("notice?.Invoke(what);", tell);
        Assert.Contains("catch (Exception)", tell);
    }

    [Fact]
    public void PluginDialogs_CancellationHideIsGuarded()
    {
        // The cancellation callback can run after the plugin window closed; an unguarded Hide there reaches the
        // unhandled-exception handler.
        var dialogs = ReadApp("PluginDialogs.cs");
        var show = Body(dialogs, "private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, CancellationToken ct)");

        Assert.DoesNotContain("TryEnqueue(dialog.Hide)", show);
        Assert.Contains("dialog.XamlRoot is null", show);
        WinUiSourceShapeTests.AssertEveryHideIsGuarded(show, "PluginDialogs.ShowAsync", "dialog.Hide()", expected: 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object> MarkClosedAndForget(ClosedRootRegistry<object> registry)
    {
        var root = new object();
        registry.MarkClosed(root);
        Assert.False(registry.CanShowOn(root));
        return new WeakReference<object>(root);
    }

    private static string ReadApp(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "SimpleFile.App", name);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src-winui source root.");
    }

    private static string Body(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{signature}' was not found.");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var index = open; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            else if (source[index] == '}' && --depth == 0) return source[open..(index + 1)];
        }

        throw new InvalidOperationException($"'{signature}' has no closing brace.");
    }
}
