#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    // Every dialog the smoke has open is looked at, whichever scenario opened it: SimpleFile.Core's
    // DialogVisibility has the rules and counts a finding once two looks in a row made it.
    private static readonly DialogVisibility.Looks SmokeDialogLooks = new();
    private static readonly List<XamlRoot> SmokeDialogRoots = [];
    private static int _smokeDialogLookErrors;
    private static string? _smokeDialogLookError;

    /// <summary>
    /// A part of a dialog that shows what is in it, with the box of it that does, in its own units. A control
    /// that reaches outside the box is cut off there, <see cref="Across"/> and <see cref="Down"/> for the two
    /// ways.
    /// </summary>
    private readonly record struct SmokeDialogView(FrameworkElement Part, DialogVisibility.Box Box, bool Across, bool Down);

    /// <summary>
    /// One look at every dialog that is open in the main window, or in a window a scenario opened a dialog in.
    /// A timer calls this while the smoke runs. Nothing here can fail a scenario: a dialog can close between two
    /// steps of a look, and what a look could not finish is counted and told in the report.
    /// </summary>
    private void SmokeLookAtOpenDialogs()
    {
        // Each dialog once in a look, also when two of the roots are one window's: a finding counts when two
        // looks in a row made it, and they have to be two looks at two moments.
        var open = new List<ContentDialog>();
        var roots = new List<XamlRoot>(SmokeDialogRoots);
        try
        {
            if (_layout.RootGrid.XamlRoot is { } main && !roots.Contains(main)) roots.Add(main);
        }
        catch (Exception exception)
        {
            SmokeDialogLookFailed(exception);
        }

        foreach (var root in roots)
        {
            try
            {
                if (root.Content is null) continue;
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                {
                    if (popup.Child is ContentDialog dialog && !open.Exists(seen => ReferenceEquals(seen, dialog))) open.Add(dialog);
                }
            }
            catch (Exception exception)
            {
                // A window that closed: its root has nothing to ask any more.
                SmokeDialogLookFailed(exception);
            }
        }

        foreach (var dialog in open)
        {
            try
            {
                SmokeLookAtDialog(dialog);
            }
            catch (Exception exception)
            {
                SmokeDialogLookFailed(exception);
            }
        }

        // The app's own windows other than this one (the duplicate checker, Transfers, Settings): the same rules,
        // with the window's content as the part that shows what is in it.
        foreach (var window in SecondaryWindowChrome.OpenWindows())
        {
            try
            {
                SmokeLookAtWindow(window);
            }
            catch (Exception exception)
            {
                SmokeDialogLookFailed(exception);
            }
        }
    }

    private static void SmokeLookAtWindow(Window window)
    {
        if (window.Content is not FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } root || !window.AppWindow.IsVisible)
        {
            return;
        }

        var (findings, controls) = SmokeFindings(root, content: null);
        SmokeDialogLooks.Look(window, "Window: " + (string.IsNullOrWhiteSpace(window.Title) ? window.GetType().Name : window.Title), findings, controls);
    }

    /// <summary>Two looks at a window a moment apart, as <see cref="SmokeHoldDialogAsync"/> does for a dialog.</summary>
    private static async Task SmokeHoldWindowAsync(Window window)
    {
        try
        {
            SmokeLookAtWindow(window);
            await Task.Delay(150);
            SmokeLookAtWindow(window);
        }
        catch (Exception exception)
        {
            SmokeDialogLookFailed(exception);
        }
    }

    private static void SmokeDialogLookFailed(Exception exception)
    {
        _smokeDialogLookErrors++;
        _smokeDialogLookError = exception.GetType().Name + ": " + exception.Message;
    }

    private static void SmokeLookAtDialog(ContentDialog dialog)
    {
        if (!dialog.IsLoaded || dialog.XamlRoot is null) return;
        var (findings, controls) = SmokeDialogFindings(dialog);
        if (dialog.XamlRoot.Content is FrameworkElement { RequestedTheme: ElementTheme.Light or ElementTheme.Dark } owner
            && dialog.ActualTheme != owner.ActualTheme)
            findings.Add($"Dialog is {dialog.ActualTheme} while the window is {owner.ActualTheme}.");
        SmokeDialogLooks.Look(dialog, SmokeDialogName(dialog), findings, controls);
    }

    /// <summary>
    /// Two looks at <paramref name="dialog"/>, a moment apart, so that a dialog a scenario closes at once is held
    /// to the rules as well. The timer goes on looking at it for as long as it is open.
    /// </summary>
    private static async Task SmokeHoldDialogAsync(ContentDialog dialog)
    {
        try
        {
            if (dialog.XamlRoot is { } root && !SmokeDialogRoots.Contains(root)) SmokeDialogRoots.Add(root);
            SmokeLookAtDialog(dialog);
            await Task.Delay(150);
            SmokeLookAtDialog(dialog);
        }
        catch (Exception exception)
        {
            SmokeDialogLookFailed(exception);
        }
    }

    private static string SmokeDialogName(ContentDialog dialog) => dialog.Title switch
    {
        string title when title.Length > 0 => title,
        TextBlock { Text.Length: > 0 } title => title.Text,
        _ => dialog.GetType().Name,
    };

    /// <summary>
    /// What <paramref name="dialog"/> does not show of its controls, and how many controls that was asked of.
    /// <para>
    /// A dialog shows its buttons within its card, and its title and content within the part above them, which
    /// does not scroll: content that is taller than that part is cut off at the end of it. Each control of the
    /// dialog is held to those parts. Within a list or a pane that scrolls, a control is held only the way that
    /// does not scroll, and the list or pane is held itself. A button with a plain text also needs room for it.
    /// </para>
    /// <para>
    /// Running text is not held to anything, and nothing is looked for inside a field, a list box, a switch or a
    /// slider: their own parts are theirs to lay out.
    /// </para>
    /// </summary>
    private static (List<string> Findings, int Controls) SmokeDialogFindings(ContentDialog dialog)
    {
        var card = SmokeDialogCard(dialog);
        if (ReferenceEquals(card, dialog) || card.ActualWidth <= 0 || card.ActualHeight <= 0) return ([], 0);

        // The presenter the dialog's content is in. Content that is larger than it is cut off at its edges; content
        // that fits is not cut off by it at all, and may reach into the space around it.
        return SmokeFindings(card, SmokeDescendants<ContentPresenter>(card).FirstOrDefault(presenter => presenter.Name == "Content"));
    }

    /// <summary>
    /// What <paramref name="card"/> does not show of its controls, and how many controls that was asked of: a
    /// dialog's card, or a window's content. <paramref name="content"/> is a dialog's content presenter.
    /// </summary>
    private static (List<string> Findings, int Controls) SmokeFindings(FrameworkElement card, ContentPresenter? content)
    {
        var findings = new List<string>();
        var controls = 0;

        void Hold(FrameworkElement control, IReadOnlyList<SmokeDialogView> views)
        {
            if (control.ActualWidth <= 0 || control.ActualHeight <= 0) return;
            controls++;
            var what = SmokeControlName(control);
            // The innermost part first: it is the one that cuts off first.
            for (var index = views.Count - 1; index >= 0; index--)
            {
                var view = views[index];
                if (!view.Across && !view.Down) continue;
                var place = control.TransformToVisual(view.Part)
                    .TransformBounds(new global::Windows.Foundation.Rect(0, 0, control.ActualWidth, control.ActualHeight));
                var finding = DialogVisibility.CutOff(
                    what, new DialogVisibility.Box(place.X, place.Y, place.Width, place.Height), view.Box, view.Across, view.Down);
                if (finding is not null)
                {
                    findings.Add(finding);
                    return;
                }
            }

            if (SmokeButtonText(control) is { } text
                && DialogVisibility.TextCutOff(text.Label, text.TextWidth, text.Room) is { } cut)
            {
                findings.Add(cut);
            }
        }

        void Walk(DependencyObject parent, IReadOnlyList<SmokeDialogView> views)
        {
            var count = VisualTreeHelper.GetChildrenCount(parent);
            for (var index = 0; index < count; index++)
            {
                if (VisualTreeHelper.GetChild(parent, index) is not FrameworkElement element) continue;
                if (element.Visibility != Visibility.Visible || element.Opacity <= 0) continue;
                // Their parts move or hide by design.
                if (element is IconElement or ScrollBar or ProgressBar or ProgressRing) continue;

                var inside = views;
                if (element is ScrollViewer scroller)
                {
                    var across = scroller.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
                        && scroller.HorizontalScrollMode != ScrollMode.Disabled;
                    var down = scroller.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
                        && scroller.VerticalScrollMode != ScrollMode.Disabled;
                    // A list or a pane that scrolls has to be in view itself.
                    if (across || down) Hold(scroller, views);
                    // What is in it can be scrolled to the way it scrolls, whatever lies further out; the other
                    // way it is cut off at this scroller's own edges.
                    var within = new List<SmokeDialogView>(views.Count + 1);
                    foreach (var view in views) within.Add(view with { Across = view.Across && !across, Down = view.Down && !down });
                    within.Add(new SmokeDialogView(scroller, SmokeOwnBox(scroller), !across, !down));
                    inside = within;
                }
                else if (ReferenceEquals(element, content) && VisualTreeHelper.GetChildrenCount(element) > 0
                    && VisualTreeHelper.GetChild(element, 0) is FrameworkElement root)
                {
                    // The room the content has is the presenter less the content's own margin; negative margins
                    // make it more.
                    var margin = root.Margin;
                    var room = new DialogVisibility.Box(
                        margin.Left, margin.Top,
                        element.ActualWidth - margin.Left - margin.Right, element.ActualHeight - margin.Top - margin.Bottom);
                    var tooWide = root.ActualWidth > room.Width + 1;
                    var tooTall = root.ActualHeight > room.Height + 1;
                    if (tooWide || tooTall) inside = [.. views, new SmokeDialogView(element, room, tooWide, tooTall)];
                }

                if (element is ButtonBase or ComboBox or TextBox or PasswordBox or NumberBox or AutoSuggestBox
                    or ToggleSwitch or Slider or RichEditBox)
                {
                    Hold(element, inside);
                    continue;
                }

                Walk(element, inside);
            }
        }

        Walk(card, [new SmokeDialogView(card, SmokeOwnBox(card), true, true)]);
        return (findings, controls);
    }

    private static DialogVisibility.Box SmokeOwnBox(FrameworkElement element) => new(0, 0, element.ActualWidth, element.ActualHeight);

    /// <summary>
    /// For a button that shows a plain text on one line: the text, how wide it is, and the room the button has
    /// for it. Null for anything else, and for a check box or a choice, whose text goes on to a next line.
    /// </summary>
    private static (string Label, double TextWidth, double Room)? SmokeButtonText(FrameworkElement control)
    {
        if (control is not ButtonBase button || button is CheckBox or RadioButton
            || button.Content is not string label || label.Length == 0)
        {
            return null;
        }

        // The text block the button shows its text in has the font; a button without one is measured in its own.
        var shown = SmokeDescendants<TextBlock>(button).FirstOrDefault(text => text.Text == label);
        if (shown is not null && (shown.TextWrapping != TextWrapping.NoWrap || shown.TextTrimming != TextTrimming.None)) return null;
        var probe = new TextBlock
        {
            Text = label,
            FontSize = shown?.FontSize ?? button.FontSize,
            FontFamily = shown?.FontFamily ?? button.FontFamily,
            FontWeight = shown?.FontWeight ?? button.FontWeight,
            FontStyle = shown?.FontStyle ?? button.FontStyle,
        };
        probe.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = button.ActualWidth - button.Padding.Left - button.Padding.Right
            - button.BorderThickness.Left - button.BorderThickness.Right;
        return (label, probe.DesiredSize.Width, room);
    }

    /// <summary>A control in the words of a finding: what it is, and what it says or is called.</summary>
    private static string SmokeControlName(FrameworkElement control)
    {
        var kind = control switch
        {
            CheckBox => "the check box",
            RadioButton => "the choice",
            HyperlinkButton => "the link",
            ButtonBase => "the button",
            ComboBox => "the list box",
            ToggleSwitch => "the switch",
            Slider => "the slider",
            ScrollViewer => "the part that scrolls",
            _ => "the field",
        };
        var label = control switch
        {
            ContentControl { Content: string text } => text,
            ContentControl { Content: TextBlock text } => text.Text,
            ComboBox { Header: string header } => header,
            TextBox { Header: string header } => header,
            PasswordBox { Header: string header } => header,
            NumberBox { Header: string header } => header,
            AutoSuggestBox { Header: string header } => header,
            ToggleSwitch { Header: string header } => header,
            Slider { Header: string header } => header,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(label)) label = AutomationProperties.GetName(control);
        if (string.IsNullOrWhiteSpace(label)) label = control.Name;
        if (string.IsNullOrWhiteSpace(label)) return kind;
        label = label.ReplaceLineEndings(" ").Trim();
        return $"{kind} \"{(label.Length > 60 ? label[..60] + "…" : label)}\"";
    }

    /// <summary>
    /// Fails the run when a dialog cut a control off, with every finding in the message, and when the looks did
    /// not happen: a check that looked at nothing would pass whatever the dialogs do.
    /// </summary>
    private static void SmokeAssertDialogsShowTheirControls()
    {
        var looks = SmokeDialogLooks;
        SmokeAssert(looks.Findings.Count == 0,
            $"Found {looks.Findings.Count} dialog layout or theme issue(s).\n  " + string.Join("\n  ", looks.Findings));
        SmokeAssert(looks.DialogsLookedAtTwice >= 5 && looks.Controls >= 20,
            $"The dialogs were not looked at: {looks.DialogsLookedAtTwice} of {looks.Dialogs} twice, {looks.Controls} controls, "
            + $"{_smokeDialogLookErrors} looks that failed ({_smokeDialogLookError ?? "none"})");
    }

    /// <summary>What the looks at the dialogs found, for the report, whether the run passed or not.</summary>
    private static object SmokeDialogVisibilityResult()
    {
        var looks = SmokeDialogLooks;
        // The two queue halves have different surfaces. Only the restart half
        // opens dialogs (review and collision). Scrolling opens none.
        var queue = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_QUEUE");
        var applicable = queue != "start" && Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_WATCH") != "1" && Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_PERFORMANCE") != "1";
        var covered = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_HELP") == "1"
            ? looks.DialogsLookedAtTwice >= 3 && looks.Controls >= 15
            : queue == "resume"
                ? looks.DialogsLookedAtTwice >= 2 && looks.Controls >= 10
                : looks.DialogsLookedAtTwice >= 5 && looks.Controls >= 20;
        return new
        {
            scenario = "dialog-visibility",
            dialogs = looks.Dialogs,
            lookedAtTwice = looks.DialogsLookedAtTwice,
            controls = looks.Controls,
            titles = looks.TitlesLookedAtTwice,
            findings = looks.Findings,
            failedLooks = _smokeDialogLookErrors,
            lastFailedLook = _smokeDialogLookError,
            applicable,
            passed = applicable ? looks.Findings.Count == 0 && _smokeDialogLookErrors == 0 && covered : (bool?)null,
        };
    }
}
#endif
