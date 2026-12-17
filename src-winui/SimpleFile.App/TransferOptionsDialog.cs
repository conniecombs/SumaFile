using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>
/// The controls of the transfer options, filled from a policy, and the policy they now describe. The Transfer
/// defaults dialog and a task's own options show it in a dialog; Settings shows the same form on its Transfers page.
/// </summary>
internal sealed class TransferOptionsForm
{
    private const string ChecksumMode = "checksum";

    private readonly Func<TransferPolicy> _read;
    private readonly Func<Action?, bool> _validate;

    // The line about the tasks the defaults do not reach, under the note on when a change applies.
    private readonly TextBlock _tasksWithOwnOptions = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
    };

    /// <summary>The controls, ready to be put in a dialog or on a page.</summary>
    public StackPanel Content { get; }

    /// <summary>The policy the controls were filled from.</summary>
    public TransferPolicy Seed { get; }

    /// <summary>The policy as the controls stand now: only what the user changed differs from <see cref="Seed"/>.</summary>
    public TransferPolicy Read() => _read();

    /// <summary>Before Apply or Save, reveal the first error even if the user left the Transfers page.</summary>
    public bool Validate(Action? showTransfers = null) => _validate(showTransfers);

    /// <summary>True when the controls no longer describe <see cref="Seed"/>.</summary>
    public bool HasChanges => Read() != Seed;

    /// <summary>
    /// Says how many unfinished tasks have options of their own and so do not follow the defaults; with none,
    /// the line is not shown. For the Transfer defaults dialog, which is opened beside those tasks.
    /// </summary>
    public void ShowTasksWithOwnOptions(int count)
    {
        _tasksWithOwnOptions.Text = TransferOptionsText.TasksWithOwnOptions(count);
        _tasksWithOwnOptions.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <param name="policy">The values the controls start from.</param>
    /// <param name="backend">Where "Forget learned settings" clears what was learned; without it the button is left out.</param>
    /// <param name="forOneTask">True for the options of one task: no defaults are changed, and nothing learned is cleared.</param>
    public TransferOptionsForm(TransferPolicy policy, ISettingsBackend? backend, bool forOneTask, bool copyTask = true)
    {
        policy = policy.Normalize();
        Seed = policy;
        string[] modes = ["automatic", "conservative", "maximum", "manual"];
        string[] orders = ["default", "size_asc", "size_desc", "name"];
        string[] checkModes = ["size_and_mod_time", "size_only", "ignore_times"];

        var mode = new ComboBox
        {
            Header = "Mode",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Automatic", "Conservative", "Maximum throughput", "Custom" },
            SelectedIndex = Math.Max(0, Array.IndexOf(modes, policy.Mode)),
        };
        var filesAtOnce = Number("Files at once", policy.ManualConcurrency, 1, 32);
        var speed = new ComboBox
        {
            Header = "Transfer speed",
            ItemsSource = new[] { "Automatic", "Limit bandwidth" },
            SelectedIndex = policy.BandwidthMib > 0 ? 1 : 0,
        };
        var bandwidth = Number("Bandwidth limit (MiB/s)", Math.Max(1, policy.BandwidthMib), 1, 1_048_576);
        bandwidth.Visibility = speed.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        speed.SelectionChanged += (_, _) =>
            bandwidth.Visibility = speed.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        var verify = new CheckBox
        {
            Content = "Verify copied contents before finishing",
            IsChecked = policy.VerifiesContents,
        };

        var recycleReplaced = new CheckBox
        {
            Content = "Send files that are replaced to the Recycle Bin",
            IsChecked = policy.RecycleReplaced,
        };
        var recycleNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(28, -8, 0, 0),
            Text = "A file that a transfer replaces can then be restored. A drive without a Recycle Bin (a network share, a memory stick, a drive whose bin is turned off) has no recovery through the bin. If an available bin refuses a file (one larger than the bin holds, for example), that file is not replaced and the old one is kept; turn this off to replace it.",
        };

        // In Custom each side can have its own number of folder scanners. The automatic modes tune each
        // side themselves, so the two boxes show in Custom only, like "Files at once".
        var checkersSource = Number("Folder scanners at the source (0 = as Folder scanners)", policy.CheckersSource, 0, 64);
        var checkersDestination = Number("Folder scanners at the destination (0 = as Folder scanners)", policy.CheckersDestination, 0, 64);

        void UpdateCustomVisibility()
        {
            var custom = modes[Math.Clamp(mode.SelectedIndex, 0, modes.Length - 1)] == "manual"
                ? Visibility.Visible
                : Visibility.Collapsed;
            filesAtOnce.Visibility = custom;
            checkersSource.Visibility = custom;
            checkersDestination.Visibility = custom;
        }

        mode.SelectionChanged += (_, _) => UpdateCustomVisibility();
        UpdateCustomVisibility();

        // Advanced settings.
        var maxConcurrency = Number("Most files at once in automatic modes", policy.MaxConcurrency, 1, 32);
        var checkers = Number("Folder scanners", policy.Checkers, 1, 64);
        var maxBacklog = Number("Maximum queued items", policy.MaxBacklog, 128, 100_000);
        var orderBy = new ComboBox
        {
            Header = "Transfer order",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                "As found",
                "Smallest first",
                "Largest first",
                "Alphabetical",
            },
            SelectedIndex = Math.Max(0, Array.IndexOf(orders, policy.OrderBy)),
        };
        var bufferSize = Number("Stream buffer size (KiB)", policy.BufferSizeKib, 64, 65_536);
        var memory = Number("Copy buffer budget (MiB)", policy.MemoryBudgetMb, 16, 512);
        var multiThreadCutoff = Number("Multi-thread cutoff (MiB)", policy.MultiThreadCutoffMib, 1, 16_384);
        var multiThreadStreams = Number("Streams per large file", policy.MultiThreadStreams, 0, 16);
        var compareBy = new ComboBox
        {
            Header = "Decide a file is already up to date by",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                "Size and modification time",
                "Size only",
                "Contents, read in full",
            },
            SelectedIndex = Math.Max(0, Array.IndexOf(checkModes, policy.CheckMode == ChecksumMode ? "ignore_times" : policy.CheckMode)),
        };
        var inplace = new CheckBox
        {
            Content = "Write directly to the destination instead of a temporary file",
            IsChecked = policy.Inplace,
        };
        var inplaceNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(28, -8, 0, 0),
            Text = "New files appear under their final names while they copy. A file that replaces an existing one is still copied under a temporary name first, so the existing file stays until the new one is complete.",
        };
        var preallocate = new CheckBox
        {
            Content = "Pre-allocate disk space",
            IsChecked = policy.Preallocate,
        };
        var flushOnClose = new CheckBox
        {
            Content = "Flush to disk before finishing each file",
            IsChecked = policy.FlushOnClose,
        };
        var flushNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(28, -8, 0, 0),
            Text = "Off by default. Off, a copy finishes each file as soon as Windows has taken its data. That is faster, and it is what Windows Explorer does, but if the power fails straight after a copy, a file can look complete and not be. On, each file is written to the drive before it is finished, so a copy waits for the drive at the end of every file. A move, and a copy whose contents are verified, write each file to the drive first whatever this says.",
        };
        var directIo = new CheckBox
        {
            Content = "Bypass the Windows cache for large files",
            IsChecked = policy.DirectIo,
        };
        var directIoNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(28, -8, 0, 0),
            Text = "Off by default. A file of 64 MiB or more is read and written without the Windows cache, so a big copy does not fill memory and slow other programs down. Whether the copy itself gets faster depends on the drives: measure before you leave it on.",
        };
        var serverSideCopy = new CheckBox
        {
            Content = "Let a file server copy between its own folders",
            IsChecked = policy.ServerSideCopy,
        };
        var serverSideCopyNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(28, -8, 0, 0),
            Text = "When both ends of a copy are on the same file server (a NAS), the server copies the file itself instead of sending it through this PC, as Windows' own copy does. A server that cannot is copied to the usual way. A copy whose contents are verified never uses it: this PC reads every byte. Turn it off if a server copies files wrongly.",
        };
        var lowLevelRetries = Number("Retry a failing file up to", policy.LowLevelRetries, 1, 50);
        var highLevelRetries = Number("Retry rounds for the whole task", policy.HighLevelRetries, 1, 20);
        var retryWait = new NumberBox
        {
            Header = "Wait before retrying (seconds)",
            Value = policy.RetrySleepMs / 1000.0,
            Minimum = 0.01,
            Maximum = 60,
            SmallChange = 0.5,
            LargeChange = 5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Text = "Automatic adjusts to measured speed, Conservative copies up to 4 files at once, Maximum copies more, and Custom uses your own limit.",
        };

        // What changes how a transfer behaves.
        var advanced = new StackPanel { Spacing = 12 };
        var back = new Button { Content = "Back" };
        advanced.Children.Add(back);
        advanced.Children.Add(Heading("Verification and comparison"));
        advanced.Children.Add(verify);
        advanced.Children.Add(compareBy);
        advanced.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Full verification reads back the copied file data. A move that reuses a previous copy first compares its contents.",
        });
        advanced.Children.Add(Heading("Performance"));
        advanced.Children.Add(mode);
        advanced.Children.Add(status);
        advanced.Children.Add(filesAtOnce);
        advanced.Children.Add(maxConcurrency);
        advanced.Children.Add(orderBy);
        advanced.Children.Add(preallocate);
        advanced.Children.Add(directIo);
        advanced.Children.Add(directIoNote);

        // The numbers that only tune the engine: one level further down, and closed.
        var tuning = new StackPanel { Spacing = 12 };
        tuning.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Text = "These rarely need changing. The automatic modes work within them.",
        });
        tuning.Children.Add(checkers);
        tuning.Children.Add(checkersSource);
        tuning.Children.Add(checkersDestination);
        tuning.Children.Add(maxBacklog);
        tuning.Children.Add(bufferSize);
        tuning.Children.Add(memory);
        tuning.Children.Add(multiThreadCutoff);
        tuning.Children.Add(multiThreadStreams);
        tuning.Children.Add(serverSideCopy);
        tuning.Children.Add(serverSideCopyNote);
        advanced.Children.Add(new Expander
        {
            Header = "Engine tuning",
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = tuning,
        });

        var content = new StackPanel { Spacing = 12, MinWidth = 420, MaxWidth = 520, Padding = new Thickness(0, 0, 12, 0) };
        var basic = new StackPanel { Spacing = 12 };
        basic.Children.Add(speed);
        basic.Children.Add(bandwidth);
        basic.Children.Add(recycleReplaced);
        basic.Children.Add(recycleNote);
        var more = new Button { Content = "Advanced options…" };
        basic.Children.Add(more);
        content.Children.Add(basic);
        content.Children.Add(advanced);
        advanced.Visibility = Visibility.Collapsed;
        // Focus goes to the button that switches back, the way it came: a button pressed with the keyboard leaves
        // the focus rectangle on the next one, which a pointer click does not show.
        void ShowAdvanced(bool show, FocusState how)
        {
            basic.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            advanced.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            (show ? back : more).Focus(how is FocusState.Keyboard or FocusState.Pointer ? how : FocusState.Programmatic);
        }
        more.Click += (_, _) => ShowAdvanced(true, more.FocusState);
        back.Click += (_, _) => ShowAdvanced(false, back.FocusState);
        advanced.Children.Add(Heading("Recovery and compatibility"));
        var mountedCloudFolders = new TextBox
        {
            Header = "Mounted cloud folders",
            PlaceholderText = @"X:\Cloud or \\server\share\cloud",
            AcceptsReturn = true,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            MinHeight = 88,
            MaxHeight = 180,
            TextWrapping = TextWrapping.Wrap,
            Text = policy.MountedCloudFolders.ReplaceLineEndings("\r\n"),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(mountedCloudFolders, ScrollBarVisibility.Auto);
        var cloudHelp = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Text = $"List up to {TransferPolicy.MaxMountedCloudFolders} full paths, one per line. Leave blank to use normal settings. "
                + "New transfers to or from these folders and their subfolders copy through this PC one file at a time and verify each copy. "
                + "Check the cloud provider separately to confirm the upload.",
        };
        AutomationProperties.SetHelpText(mountedCloudFolders, cloudHelp.Text);
        var cloudError = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        mountedCloudFolders.TextChanged += (_, _) => cloudError.IsOpen = false;
        advanced.Children.Add(mountedCloudFolders);
        advanced.Children.Add(cloudError);
        advanced.Children.Add(cloudHelp);
        _validate = showTransfers =>
        {
            _ = TransferPolicy.NormalizeMountedCloudFolders(mountedCloudFolders.Text, out var error);
            if (error is null) return true;
            showTransfers?.Invoke();
            ShowAdvanced(true, FocusState.Keyboard);
            cloudError.Message = error;
            cloudError.IsOpen = true;
            mountedCloudFolders.Focus(FocusState.Keyboard);
            mountedCloudFolders.StartBringIntoView();
            return false;
        };
        if (forOneTask && copyTask)
        {
            advanced.Children.Add(inplace);
            advanced.Children.Add(inplaceNote);
        }
        advanced.Children.Add(flushOnClose);
        advanced.Children.Add(flushNote);
        advanced.Children.Add(lowLevelRetries);
        advanced.Children.Add(highLevelRetries);
        advanced.Children.Add(retryWait);

        if (!forOneTask && backend is not null)
        {
            var forget = new Button { Content = "Forget learned settings" };
            // What Forget did is said beside it, and read out.
            var forgetResult = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(forgetResult, AutomationLiveSetting.Polite);
            void ShowForgetResult(string text)
            {
                forgetResult.Text = text;
                forgetResult.Visibility = Visibility.Visible;
                (FrameworkElementAutomationPeer.FromElement(forgetResult) ?? FrameworkElementAutomationPeer.CreatePeerForElement(forgetResult))
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            forget.Click += async (_, _) =>
            {
                forget.IsEnabled = false;
                try
                {
                    await TransferPolicyStore.ClearLearningAsync(backend);
                    ShowForgetResult("Remembered speeds cleared. Future transfers will measure again.");
                }
                catch (Exception error)
                {
                    ShowForgetResult($"Remembered speeds could not be cleared: {error.Message}");
                }
                finally
                {
                    forget.IsEnabled = true;
                }
            };
            advanced.Children.Add(forget);
            advanced.Children.Add(forgetResult);
        }

        if (!forOneTask)
        {
            // When a change to the defaults takes effect, under both pages of the form. A task's own options say
            // nothing of it: they are that task's. The note names what a user changes while a transfer runs and
            // does not list every setting: the copy buffer budget and the folder scanners reach a running
            // transfer as well, and the queue length, the order and the number of rounds are the few that are
            // fixed once it copies.
            content.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Text = "Running transfers follow a change of Mode, of the numbers of files at once and of the bandwidth limit within a few seconds. Most other settings apply to files that start after the change: a file that is already being copied keeps the settings it started with. A few are fixed when a transfer starts copying.",
            });
            content.Children.Add(_tasksWithOwnOptions);
        }

        Content = content;
        _read = () =>
        {
            var next = policy with { MountedCloudFolders = mountedCloudFolders.Text };
            var nextMode = modes[Math.Clamp(mode.SelectedIndex, 0, modes.Length - 1)];
            if (nextMode != policy.Mode) next = next with { Mode = nextMode };
            if (Changed(filesAtOnce, policy.ManualConcurrency, out var manual)) next = next with { ManualConcurrency = manual };
            var limit = speed.SelectedIndex == 0 ? 0 : double.IsFinite(bandwidth.Value) ? (int)bandwidth.Value : Math.Max(1, policy.BandwidthMib);
            if (limit != policy.BandwidthMib) next = next with { BandwidthMib = limit };
            if (Changed(maxConcurrency, policy.MaxConcurrency, out var most)) next = next with { MaxConcurrency = most };
            if (Changed(checkers, policy.Checkers, out var scanners)) next = next with { Checkers = scanners };
            if (Changed(checkersSource, policy.CheckersSource, out var atSource)) next = next with { CheckersSource = atSource };
            if (Changed(checkersDestination, policy.CheckersDestination, out var atDestination)) next = next with { CheckersDestination = atDestination };
            if (Changed(maxBacklog, policy.MaxBacklog, out var queued)) next = next with { MaxBacklog = queued };
            var nextOrder = orders[Math.Clamp(orderBy.SelectedIndex, 0, orders.Length - 1)];
            if (nextOrder != policy.OrderBy) next = next with { OrderBy = nextOrder };
            if (Changed(bufferSize, policy.BufferSizeKib, out var buffer)) next = next with { BufferSizeKib = buffer };
            if (Changed(memory, policy.MemoryBudgetMb, out var budget)) next = next with { MemoryBudgetMb = budget };
            if (Changed(multiThreadCutoff, policy.MultiThreadCutoffMib, out var cutoff)) next = next with { MultiThreadCutoffMib = cutoff };
            if (Changed(multiThreadStreams, policy.MultiThreadStreams, out var streams)) next = next with { MultiThreadStreams = streams };
            var nextCheckMode = checkModes[Math.Clamp(compareBy.SelectedIndex, 0, checkModes.Length - 1)];
            var originalComparison = policy.CheckMode == ChecksumMode ? "ignore_times" : policy.CheckMode;
            var verifyContents = verify.IsChecked == true;
            if (nextCheckMode != originalComparison || verifyContents != policy.VerifiesContents)
                next = next with { CheckMode = nextCheckMode, VerifyContents = verifyContents };
            if ((inplace.IsChecked == true) != policy.Inplace) next = next with { Inplace = inplace.IsChecked == true };
            if ((preallocate.IsChecked != false) != policy.Preallocate) next = next with { Preallocate = preallocate.IsChecked != false };
            // Off unless the box is ticked: a box without a state does not turn the flush on.
            if ((flushOnClose.IsChecked == true) != policy.FlushOnClose) next = next with { FlushOnClose = flushOnClose.IsChecked == true };
            if ((recycleReplaced.IsChecked != false) != policy.RecycleReplaced) next = next with { RecycleReplaced = recycleReplaced.IsChecked != false };
            if ((directIo.IsChecked == true) != policy.DirectIo) next = next with { DirectIo = directIo.IsChecked == true };
            if ((serverSideCopy.IsChecked != false) != policy.ServerSideCopy) next = next with { ServerSideCopy = serverSideCopy.IsChecked != false };
            if (Changed(lowLevelRetries, policy.LowLevelRetries, out var retries)) next = next with { LowLevelRetries = retries };
            if (Changed(highLevelRetries, policy.HighLevelRetries, out var rounds)) next = next with { HighLevelRetries = rounds };
            var waitMs = double.IsFinite(retryWait.Value) ? (int)Math.Round(retryWait.Value * 1000) : policy.RetrySleepMs;
            if (waitMs != policy.RetrySleepMs) next = next with { RetrySleepMs = waitMs };
            return next.Normalize();
        };
    }

    /// <summary>A section heading of the options, which a screen reader announces as such.</summary>
    private static TextBlock Heading(string text)
    {
        var heading = new TextBlock { Text = text, FontSize = 18 };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static NumberBox Number(string header, int value, int minimum, int maximum) => new()
    {
        Header = header,
        Value = value,
        Minimum = minimum,
        Maximum = maximum,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
    };

    /// <summary>True when the box holds a value different from the seeded one.</summary>
    private static bool Changed(NumberBox box, int seeded, out int value)
    {
        value = double.IsFinite(box.Value) ? (int)box.Value : seeded;
        return value != seeded;
    }
}

/// <summary>
/// What the transfer options could not do, for the window they were asked from to say in a notice of its own.
/// </summary>
/// <param name="Message">The sentence to show.</param>
/// <param name="WaitsBehind">
/// The dialog that is open or waits to open elsewhere, when that is why the options did not open; null when
/// something failed.
/// </param>
internal sealed record TransferOptionsNotice(string Message, DialogHost.DialogInfo? WaitsBehind = null);

internal static class TransferOptionsDialog
{
    /// <summary>
    /// Shows the transfer defaults, or with <paramref name="operation"/> the options of that task, and stores what
    /// Apply changed. <paramref name="tasksWithOwnOptions"/> is the number of unfinished tasks that have options of
    /// their own, which the defaults dialog says. With <paramref name="notice"/>, as the Transfers window asks,
    /// nothing here opens a second dialog or throws: while another dialog is open or waits to open, on any window,
    /// the options do not wait behind it but say so through <paramref name="notice"/>, and so do settings that could
    /// not be read, shown or saved, each as what it is. Without it the dialog waits for its turn like any other and
    /// a failure goes to the caller.
    /// </summary>
    public static async Task ShowAsync(XamlRoot root, ISettingsBackend backend, TransferOperationViewModel? operation = null,
        int tasksWithOwnOptions = 0, Action<TransferOptionsNotice>? notice = null)
    {
        var hadOwnOptions = operation?.PolicyOverride is not null;
        // The window that reports takes one request at a time: it does not wait without end for the file service.
        var bounded = notice is not null;
        TransferPolicy policy;
        try
        {
            // Seed from the real current values; only fields the user changes are written back.
            policy = (operation?.PolicyOverride ?? await AnsweredAsync(TransferPolicyStore.LoadAsync(backend), bounded, saving: false)).Normalize();
        }
        catch (Exception error) when (notice is not null)
        {
            Tell(notice, new TransferOptionsNotice(TransferOptionsText.NotRead(error.Message)));
            return;
        }

        TransferOptionsForm form;
        ContentDialogResult result;
        try
        {
            form = new TransferOptionsForm(policy, backend, forOneTask: operation is not null, copyTask: operation?.Move == false);
            if (operation is null)
            {
                form.ShowTasksWithOwnOptions(tasksWithOwnOptions);
            }

            var scroll = new ScrollViewer
            {
                Content = form.Content,
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = operation is null ? "Transfer defaults" : "Task transfer options",
                Content = scroll,
                PrimaryButtonText = "Apply",
                CloseButtonText = "Cancel",
                SecondaryButtonText = operation is null ? "" : "Use defaults",
                DefaultButton = ContentDialogButton.Primary,
            };
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !form.Validate();
            if (notice is null)
            {
                result = await DialogHost.ShowAsync(dialog);
            }
            else if (await DialogHost.ShowIfFreeAsync(dialog) is { } answer)
            {
                result = answer;
            }
            else
            {
                // Another dialog has the app's one place for dialogs. Waiting behind it, these options would open
                // on their own once it is answered, with the values of now.
                DialogHost.TryGetCurrent(out var other);
                Tell(notice, new TransferOptionsNotice(
                    TransferOptionsText.WaitsBehindAnotherDialog(other.Title, forOneTask: operation is not null), other));
                return;
            }
        }
        catch (Exception error) when (notice is not null)
        {
            Tell(notice, new TransferOptionsNotice(TransferOptionsText.NotShown(error.Message)));
            return;
        }

        if (result == ContentDialogResult.None) return;

        try
        {
            if (operation is null)
            {
                // Only what was changed here is written, over the defaults as they are stored now: Settings or
                // another window may have saved other fields since this dialog was filled.
                var updated = form.Read();
                if (updated != form.Seed)
                {
                    await AnsweredAsync(TransferPolicyStore.SaveChangesAsync(backend, form.Seed, updated), bounded, saving: true);
                }

                return;
            }

            // "Use defaults" drops the task's own options; Apply takes what the form now says.
            var options = result == ContentDialogResult.Secondary ? null : form.Read();
            if (options is not null && !hadOwnOptions && options == form.Seed)
            {
                // Apply with nothing changed, on a task that follows the defaults: it goes on following them.
                return;
            }

            operation.PolicyOverride = options;
            if (operation.OperationId is { } operationId && !operation.IsTerminal)
            {
                await AnsweredAsync(TransferPolicyStore.SetOverrideAsync(backend, operationId, options), bounded, saving: true);
            }
        }
        catch (Exception error) when (notice is not null)
        {
            Tell(notice, new TransferOptionsNotice(TransferOptionsText.NotSaved(error.Message)));
        }
    }

    // How long the window that reports waits for the file service to read or store the settings.
    private const int AnswerSeconds = 15;

    /// <summary>
    /// The outcome of a read or a save of the settings by the file service. When <paramref name="bounded"/>, a
    /// service that does not answer in time is a failure that says so: the Transfers window takes one request for
    /// the options at a time, and waiting without end would leave its buttons without effect. The call itself goes
    /// on, so a save that was asked for is made once the service answers.
    /// </summary>
    private static async Task<T> AnsweredAsync<T>(Task<T> call, bool bounded, bool saving)
    {
        await AnsweredAsync((Task)call, bounded, saving);
        return await call;
    }

    private static async Task AnsweredAsync(Task call, bool bounded, bool saving)
    {
        if (!bounded)
        {
            await call;
            return;
        }

        try
        {
            await call.WaitAsync(TimeSpan.FromSeconds(AnswerSeconds));
        }
        catch (TimeoutException) when (!call.IsCompleted)
        {
            // The wait ran out. A call that failed with a timeout of its own says so itself.
            throw new TimeoutException(TransferOptionsText.NoAnswer(AnswerSeconds, saving));
        }
    }

    /// <summary>Hands <paramref name="what"/> to the window. A window that is closing has no one left to tell.</summary>
    private static void Tell(Action<TransferOptionsNotice>? notice, TransferOptionsNotice what)
    {
        try
        {
            notice?.Invoke(what);
        }
        catch (Exception)
        {
            // The window went meanwhile.
        }
    }
}
