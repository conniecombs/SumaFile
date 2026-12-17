using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using Windows.Foundation;
using Windows.System;

namespace SimpleFile.App;

// Rubber-band selection (a drag-select) in a file pane, in every view.
//
// It starts with a press on the blank space around the rows, or on the empty part of a row: anywhere but the row's
// icon and the text of its name, which select the row or drag it. It selects every row the rectangle touches; with
// Ctrl held when it starts, it reverses them in the selection it started from. The rules are MarqueeSelection's, in
// Core.
//
// A row holds the pointer from the press until the list decides that the press is a drag of the row, and nothing can
// take the pointer from it before. So a marquee from a row starts at that moment: the list's drag of the row is
// called off (MarqueeTakesListDrag) and the file area takes the pointer.
//
// The rectangle belongs to the list, not to the pane. While it is dragged the list scrolls when the pointer nears
// the top or bottom edge or passes it, and when the wheel is turned, and the rows the rectangle has passed stay
// selected. A list keeps only the rows on screen as controls, so the rows touched are worked out from where rows
// lie (MarqueeLayout, in Core), which the rows on screen are enough to tell.
public sealed partial class MainWindow
{
    /// <summary>A marquee being dragged.</summary>
    private sealed class MarqueeDrag
    {
        public required PaneId Pane { get; init; }

        /// <summary>The list the rows are in: the pane's plain list, or the list inside its Details view.</summary>
        public required ListViewBase List { get; init; }

        /// <summary>The file area of the pane, which holds the pointer while the marquee is dragged.</summary>
        public required UIElement Container { get; init; }

        public required Canvas Canvas { get; init; }

        public required Rectangle Rect { get; init; }

        public required Pointer Pointer { get; init; }

        /// <summary>The Details view the list belongs to, when it does: it is told of the selection through it.</summary>
        public DetailsFileListView? Details { get; init; }

        public ScrollViewer? Scroller { get; init; }

        /// <summary>Where the rows lie. Null in a list without rows, where a marquee touches nothing.</summary>
        public MarqueeLayout? Layout { get; set; }

        /// <summary>Where the marquee started, in the list's own space: scrolling does not move it.</summary>
        public Point Anchor { get; set; }

        /// <summary>Where the marquee started, in the pane.</summary>
        public Point Start { get; init; }

        /// <summary>The pointer has moved since the press. Until then nothing scrolls: a press is not a drag.</summary>
        public bool Moved { get; set; }

        /// <summary>How many times in a row the rows on screen were not where the layout says.</summary>
        public int Misfits { get; set; }

        /// <summary>Where the pointer is, in the pane: a scrolling list moves the rows under it.</summary>
        public Point Position { get; set; }

        /// <summary>Ctrl was held at the start: the rows touched are reversed in <see cref="Initial"/>.</summary>
        public bool Toggle { get; init; }

        public IndexRanges Initial { get; init; } = IndexRanges.Empty;

        /// <summary>The selection the list has been given so far, and the one it should have now.</summary>
        public IndexRanges Applied { get; set; } = IndexRanges.Empty;

        public IndexRanges Desired { get; set; } = IndexRanges.Empty;

        /// <summary>The offset the list was last asked to scroll to, until it has got there.</summary>
        public double? RequestedOffset { get; set; }

        public long LastTick { get; set; }

        public long LastApplied { get; set; }
    }

    /// <summary>A press on the empty part of a row: a click unless the pointer moves, and then a marquee.</summary>
    private sealed record MarqueePress(PaneId Pane, UIElement Container, Pointer Pointer, Point Start, VirtualKeyModifiers Modifiers);

    /// <summary>How often the list scrolls a step while the pointer is at an edge.</summary>
    private static readonly TimeSpan MarqueeTick = TimeSpan.FromMilliseconds(16);

    /// <summary>
    /// The least time between two changes of the selection while a marquee is dragged. Every change is told to the
    /// rest of the window, which counts the selection and its size; over thousands of rows that is not for every
    /// pointer move.
    /// </summary>
    private const long MarqueeSelectionIntervalMilliseconds = 50;

    /// <summary>How far past the pane's edge the rectangle is drawn before the pane's edge cuts it.</summary>
    private const double MarqueeOverdraw = 8;

    /// <summary>
    /// How many moves in a row may find the rows on screen out of place before the marquee ends. A list reports a
    /// scroll while it is still laying its rows out; rows that stay out of place have really changed (a pane
    /// resized in the Tiles view).
    /// </summary>
    private const int MarqueeMisfitLimit = 6;

    private MarqueeDrag? _marquee;
    private MarqueePress? _marqueePress;
    private DispatcherTimer? _marqueeTimer;

    /// <summary>A marquee is giving the pane's plain list several runs of rows: it tells of the selection once, after them.</summary>
    private bool _marqueeChangingSelection;

    private void OnPrimaryMarqueePressed(object sender, PointerRoutedEventArgs e) => OnMarqueePressed(sender, e, PaneId.Primary);

    private void OnSecondaryMarqueePressed(object sender, PointerRoutedEventArgs e) => OnMarqueePressed(sender, e, PaneId.Secondary);

    private void OnPrimaryFilePointerPressed(object sender, PointerRoutedEventArgs e) => OnFilePointerPressed(sender, e, PaneId.Primary);

    private void OnSecondaryFilePointerPressed(object sender, PointerRoutedEventArgs e) => OnFilePointerPressed(sender, e, PaneId.Secondary);

    /// <summary>The list that shows the pane's rows now, and the pane's marquee rectangle and its canvas.</summary>
    private (ListViewBase List, Canvas Canvas, Rectangle Rect) MarqueeParts(PaneId pane)
    {
        var secondary = pane == PaneId.Secondary;
        ListViewBase list = MarqueeDetails(pane) is { } details
            ? details.MarqueeList
            : secondary ? SecondaryFileList : PrimaryFileList;
        return (list, secondary ? SecondaryMarqueeCanvas : PrimaryMarqueeCanvas, secondary ? SecondaryMarqueeRect : PrimaryMarqueeRect);
    }

    /// <summary>The pane's Details view when that is what shows its rows: it keeps them in a list of its own.</summary>
    private DetailsFileListView? MarqueeDetails(PaneId pane)
    {
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        return details.Visibility == Visibility.Visible ? details : null;
    }

    /// <summary>A press the list did not handle. On the blank space around the rows, the marquee starts at once.</summary>
    private void OnMarqueePressed(object sender, PointerRoutedEventArgs e, PaneId pane)
    {
        if (_marquee is not null || sender is not UIElement container)
        {
            return;
        }

        var (list, canvas, _) = MarqueeParts(pane);
        if (!e.GetCurrentPoint(container).Properties.IsLeftButtonPressed
            || IsInsideRow(e.OriginalSource as DependencyObject, list)
            || IsInsideAControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _marqueePress = null;
        if (BeginMarquee(pane, container, e.Pointer, e.GetCurrentPoint(canvas).Position, e.KeyModifiers))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Every press in the file area, handled by the list or not. One on the empty part of a row is remembered: a
    /// click selects the row as before, and a drag from there becomes a marquee.
    /// </summary>
    private void OnFilePointerPressed(object sender, PointerRoutedEventArgs e, PaneId pane)
    {
        _marqueePress = null;
        if (_marquee is not null || sender is not UIElement container)
        {
            return;
        }

        var (list, canvas, _) = MarqueeParts(pane);
        var source = e.OriginalSource as DependencyObject;
        if (!IsInsideRow(source, list) || IsInsideAControl(source))
        {
            return;
        }

        var rowView = RowViewAt(source);
        if (!MarqueeStart.FromRow(
                mouseOrPen: e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Mouse or Microsoft.UI.Input.PointerDeviceType.Pen,
                leftButton: e.GetCurrentPoint(container).Properties.IsLeftButtonPressed,
                onIconOrName: rowView?.IsOnIconOrName(e) ?? false,
                renaming: rowView?.IsRenaming ?? false))
        {
            return;
        }

        _marqueePress = new MarqueePress(pane, container, e.Pointer, e.GetCurrentPoint(canvas).Position, e.KeyModifiers);
    }

    /// <summary>The pointer moved after a press on the empty part of a row: once it has moved far enough, a marquee.</summary>
    private void OnFilePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueePress is not { } press || _marquee is not null || e.Pointer.PointerId != press.Pointer.PointerId)
        {
            return;
        }

        var (_, canvas, _) = MarqueeParts(press.Pane);
        var point = e.GetCurrentPoint(canvas);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _marqueePress = null;
            return;
        }

        if (MarqueeStart.HasMoved(press.Start.X, press.Start.Y, point.Position.X, point.Position.Y) && StartMarqueeFromPress())
        {
            UpdateMarquee(point.Position);
            e.Handled = true;
        }
    }

    private void OnFilePointerEnded(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueePress?.Pointer.PointerId == e.Pointer.PointerId)
        {
            _marqueePress = null;
        }
    }

    /// <summary>
    /// The press on a row's empty part has become a drag: the marquee starts where the press was. While the row
    /// still holds the pointer the file area cannot take it, and the press stays remembered: the list calls
    /// <see cref="MarqueeTakesListDrag"/> a few pixels later, when the row has let the pointer go.
    /// </summary>
    private bool StartMarqueeFromPress()
    {
        if (_marqueePress is not { } press || !BeginMarquee(press.Pane, press.Container, press.Pointer, press.Start, press.Modifiers))
        {
            return false;
        }

        _marqueePress = null;
        return true;
    }

    /// <summary>
    /// Whether a drag of rows the list is about to start belongs to a drag-select instead: a marquee is being
    /// dragged, or the press was on the empty part of a row and the list saw it move before this window did. The
    /// list's own drag is then called off.
    /// </summary>
    private bool MarqueeTakesListDrag() => _marquee is not null || StartMarqueeFromPress();

    private bool BeginMarquee(PaneId pane, UIElement container, Pointer pointer, Point start, VirtualKeyModifiers modifiers)
    {
        var (list, canvas, rect) = MarqueeParts(pane);
        if (!container.CapturePointer(pointer))
        {
            return false;
        }

        var toggle = (modifiers & VirtualKeyModifiers.Control) != 0;
        var initial = IndexRanges.Empty;
        if (toggle)
        {
            initial = IndexRanges.FromRuns(list.SelectedRanges.Select(range => new IndexRange(range.FirstIndex, (int)range.Length)));
        }
        else
        {
            list.SelectedItems.Clear();
        }

        var samples = MarqueeSamples(list, canvas);
        var layout = ReadMarqueeLayout(list, samples);
        var (originX, originY) = layout is not null ? layout.Origin(samples[0]) : (0d, 0d);
        var drag = new MarqueeDrag
        {
            Pane = pane,
            List = list,
            Container = container,
            Canvas = canvas,
            Rect = rect,
            Pointer = pointer,
            Details = MarqueeDetails(pane),
            Scroller = FindDescendant<ScrollViewer>(list),
            Layout = layout,
            Anchor = new Point(start.X - originX, start.Y - originY),
            Start = start,
            Position = start,
            Toggle = toggle,
            Initial = initial,
            Applied = initial,
            Desired = initial,
            LastTick = Environment.TickCount64,
        };
        _marquee = drag;
        list.Items.VectorChanged += OnMarqueeRowsChanged;
        if (drag.Scroller is { } scroller)
        {
            scroller.ViewChanged += OnMarqueeListScrolled;
        }

        if (_marqueeTimer is null)
        {
            _marqueeTimer = new DispatcherTimer { Interval = MarqueeTick };
            _marqueeTimer.Tick += OnMarqueeTick;
        }

        _marqueeTimer.Start();
        rect.Visibility = Visibility.Visible;
        UpdateMarquee(start);
        return true;
    }

    /// <summary>The rows on screen, as the pane's marquee canvas sees them.</summary>
    private static List<MarqueeSample> MarqueeSamples(ListViewBase list, UIElement canvas)
    {
        var samples = new List<MarqueeSample>();
        foreach (var (index, container) in DetailsFileListView.RealizedContainers(list))
        {
            if (container.ActualWidth <= 0 || container.ActualHeight <= 0)
            {
                continue;
            }

            var bounds = container.TransformToVisual(canvas)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            samples.Add(new MarqueeSample(index, bounds.X, bounds.Y, bounds.Width, bounds.Height));
        }

        return samples;
    }

    /// <summary>Where the list's rows lie, read from the rows on screen and, for tiles, from what their panel says.</summary>
    private static MarqueeLayout? ReadMarqueeLayout(ListViewBase list, IReadOnlyList<MarqueeSample> samples)
    {
        double? pitchX = null;
        double? pitchY = null;
        int? columns = null;
        if (list.ItemsPanelRoot is ItemsWrapGrid { ItemWidth: > 0, ItemHeight: > 0 } tiles)
        {
            pitchX = tiles.ItemWidth;
            pitchY = tiles.ItemHeight;
            if (tiles.ActualWidth > 0)
            {
                columns = Math.Max(1, (int)Math.Floor(tiles.ActualWidth / tiles.ItemWidth));
            }
        }

        return MarqueeLayout.FromSamples(list.Items.Count, samples, pitchX, pitchY, columns);
    }

    private void OnMarqueePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_marquee is not { } drag || e.Pointer.PointerId != drag.Pointer.PointerId)
        {
            return;
        }

        UpdateMarquee(e.GetCurrentPoint(drag.Canvas).Position);
        e.Handled = true;
    }

    private void OnMarqueePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_marquee is not { } drag || e.Pointer.PointerId != drag.Pointer.PointerId)
        {
            return;
        }

        UpdateMarquee(e.GetCurrentPoint(drag.Canvas).Position);
        FinishMarquee();
        e.Handled = true;
    }

    private void OnMarqueePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_marquee is { } drag && e.Pointer.PointerId == drag.Pointer.PointerId)
        {
            FinishMarquee();
        }
    }

    /// <summary>
    /// Something took the pointer from the file area: the marquee ends with what it has selected. A row that loses
    /// the pointer to the marquee reports the same event from further down; that one is not the file area's.
    /// </summary>
    private void OnFilePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_marquee is { } drag && e.Pointer.PointerId == drag.Pointer.PointerId && ReferenceEquals(e.OriginalSource, drag.Container))
        {
            FinishMarquee();
        }
    }

    /// <summary>
    /// The wheel while a marquee is dragged scrolls the list. The file area holds the pointer then, so the list
    /// itself does not get the wheel.
    /// </summary>
    private void OnFilePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_marquee is not { } drag)
        {
            return;
        }

        var turned = e.GetCurrentPoint(drag.Canvas).Properties.MouseWheelDelta;
        ScrollMarqueeList(drag, MarqueeScroll.WheelStep(turned, drag.Layout?.PitchY ?? 28));
        e.Handled = true;
    }

    /// <summary>
    /// The pointer or the list has moved: the rectangle from where the marquee started to the pointer, and the rows
    /// it touches. Both ends are in the list's own space, so a scrolled list changes neither the start nor the rows
    /// already passed.
    /// </summary>
    private void UpdateMarquee(Point position)
    {
        if (_marquee is not { } drag)
        {
            return;
        }

        drag.Position = position;
        drag.Moved |= MarqueeStart.HasMoved(drag.Start.X, drag.Start.Y, position.X, position.Y);
        if (!ReferenceEquals(MarqueeParts(drag.Pane).List, drag.List))
        {
            // The pane changed its view under the marquee: its rows are in another list now.
            FinishMarquee(applyPending: false);
            return;
        }

        var samples = MarqueeSamples(drag.List, drag.Canvas);
        if (drag.Layout is null && drag.List.Items.Count > 0)
        {
            // The rows were not laid out yet when the marquee started. The list cannot have scrolled since.
            drag.Layout = ReadMarqueeLayout(drag.List, samples);
            if (drag.Layout is { } late)
            {
                var (lateX, lateY) = late.Origin(samples[0]);
                drag.Anchor = new Point(drag.Start.X - lateX, drag.Start.Y - lateY);
            }
        }

        var (originX, originY) = (0d, 0d);
        if (drag.Layout is { } layout)
        {
            if (samples.Count == 0)
            {
                // Nothing is laid out at this moment of a scroll; the next move or the next step has rows again.
                return;
            }

            if (!layout.Fits(samples))
            {
                // A scroll is reported while the list is still laying its rows out: wait for the next move. Rows
                // that stay out of place have changed: the marquee ends with what it has selected.
                if (++drag.Misfits >= MarqueeMisfitLimit)
                {
                    FinishMarquee(applyPending: false);
                }

                return;
            }

            drag.Misfits = 0;
            (originX, originY) = layout.Origin(samples[0]);
        }

        var (x, y, width, height) = MarqueeSelection.Bounds(drag.Anchor.X, drag.Anchor.Y, position.X - originX, position.Y - originY);
        drag.Desired = drag.Layout is null
            ? drag.Initial
            : MarqueeSelection.Resolve(drag.Initial, drag.Layout.Touched(x, y, width, height), drag.Toggle);
        ShowMarqueeRect(drag, x + originX, y + originY, width, height);
        ApplyMarqueeSelection(drag, force: false);
    }

    /// <summary>
    /// A row was added to the list, taken from it or moved in it while a marquee is dragged: the folder was
    /// refreshed, sorted or left. The marquee knows its rows by where they are in the list, so it ends here, with
    /// what it has selected, and selects nothing by a place that is another row's now.
    /// </summary>
    private void OnMarqueeRowsChanged(Windows.Foundation.Collections.IObservableVector<object> sender, Windows.Foundation.Collections.IVectorChangedEventArgs e)
        => FinishMarquee(applyPending: false);

    /// <summary>Draws the rectangle, given in the pane's space. The part outside the pane is cut off at its edge.</summary>
    private static void ShowMarqueeRect(MarqueeDrag drag, double x, double y, double width, double height)
    {
        var (paneWidth, paneHeight) = (drag.Canvas.ActualWidth, drag.Canvas.ActualHeight);
        if (drag.Canvas.Clip is not RectangleGeometry { } clip || clip.Rect.Width != paneWidth || clip.Rect.Height != paneHeight)
        {
            drag.Canvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, paneWidth, paneHeight) };
        }

        // A rectangle that reaches thousands of rows up is drawn only as far as just past the edge.
        var left = Math.Clamp(x, -MarqueeOverdraw, paneWidth + MarqueeOverdraw);
        var top = Math.Clamp(y, -MarqueeOverdraw, paneHeight + MarqueeOverdraw);
        var right = Math.Clamp(x + width, -MarqueeOverdraw, paneWidth + MarqueeOverdraw);
        var bottom = Math.Clamp(y + height, -MarqueeOverdraw, paneHeight + MarqueeOverdraw);
        Canvas.SetLeft(drag.Rect, left);
        Canvas.SetTop(drag.Rect, top);
        drag.Rect.Width = Math.Max(0, right - left);
        drag.Rect.Height = Math.Max(0, bottom - top);
    }

    /// <summary>
    /// Gives the list the selection the marquee should have made by now: only the runs of rows that differ from
    /// what it was given before, so ten thousand rows passed are not selected again on every move. The rest of the
    /// window is told once, after the last run, not for each of them.
    /// </summary>
    private void ApplyMarqueeSelection(MarqueeDrag drag, bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - drag.LastApplied < MarqueeSelectionIntervalMilliseconds)
        {
            return;
        }

        var (select, deselect) = MarqueeSelection.Change(drag.Applied, drag.Desired);
        if (select.Runs.Count == 0 && deselect.Runs.Count == 0)
        {
            return;
        }

        // A list with no selection scrolls to the first row it is given. After a scroll that row would be where
        // the marquee started, far from the pointer: the first row given is one that is on screen.
        var first = drag.Applied.Runs.Count == 0 ? MarqueeFirstRow(drag, select) : null;
        drag.LastApplied = now;
        drag.Applied = drag.Desired;
        if (drag.Details is { } details)
        {
            details.ChangeSelection(deselect.Runs, select.Runs, first);
            return;
        }

        _marqueeChangingSelection = true;
        try
        {
            foreach (var run in deselect.Runs)
            {
                drag.List.DeselectRange(new ItemIndexRange(run.Start, (uint)run.Length));
            }

            if (first is { } index)
            {
                drag.List.SelectRange(new ItemIndexRange(index, 1));
            }

            foreach (var run in select.Runs)
            {
                drag.List.SelectRange(new ItemIndexRange(run.Start, (uint)run.Length));
            }
        }
        finally
        {
            _marqueeChangingSelection = false;
        }

        if (CompleteVirtualSelection(drag.Pane, drag.List)) return;
        var ranges = drag.List.SelectedRanges;
        var newest = ranges.Count > 0 && ranges[^1].LastIndex < drag.List.Items.Count
            ? drag.List.Items[ranges[^1].LastIndex] as FileRow
            : null;
        SelectionChangedTo(drag.Pane, newest, ReferenceEquals(drag.List, ActiveFileList));
    }

    /// <summary>The row to give a list without a selection first: one of <paramref name="select"/> on screen, nearest the pointer.</summary>
    private static int? MarqueeFirstRow(MarqueeDrag drag, IndexRanges select)
    {
        if (select.Runs.Count == 0)
        {
            return null;
        }

        var samples = MarqueeSamples(drag.List, drag.Canvas);
        if (samples.Count == 0)
        {
            return null;
        }

        var nearest = samples.MinBy(sample =>
            Math.Abs(sample.X + sample.Width / 2 - drag.Position.X) + Math.Abs(sample.Y + sample.Height / 2 - drag.Position.Y));
        return MarqueeSelection.FirstToSelect(select, samples.Select(sample => sample.Index), nearest.Index);
    }

    /// <summary>
    /// While a marquee is dragged: scrolls the list a step when the pointer is near the top or bottom edge of the
    /// pane or past it, and gives the list the selection a pointer move left for later.
    /// </summary>
    private void OnMarqueeTick(object? sender, object e)
    {
        if (_marquee is not { } drag)
        {
            _marqueeTimer?.Stop();
            return;
        }

        var now = Environment.TickCount64;
        var seconds = (now - drag.LastTick) / 1000d;
        drag.LastTick = now;
        if (drag.Moved)
        {
            ScrollMarqueeList(drag, MarqueeScroll.Step(drag.Position.Y, drag.Canvas.ActualHeight, seconds));
        }

        ApplyMarqueeSelection(drag, force: false);
    }

    /// <summary>Scrolls the list by <paramref name="step"/> pixels, as far as it goes. The marquee follows in <see cref="OnMarqueeListScrolled"/>.</summary>
    private static void ScrollMarqueeList(MarqueeDrag drag, double step)
    {
        if (step == 0 || drag.Scroller is not { } scroller)
        {
            return;
        }

        // A step is asked for before the one before it has been laid out: each starts where the last one aimed.
        var from = drag.RequestedOffset ?? scroller.VerticalOffset;
        var target = Math.Clamp(from + step, 0, scroller.ScrollableHeight);
        if (Math.Abs(target - scroller.VerticalOffset) < 0.01)
        {
            drag.RequestedOffset = null;
            return;
        }

        drag.RequestedOffset = target;
        scroller.ChangeView(null, target, null, disableAnimation: true);
    }

    private void OnMarqueeListScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_marquee is not { } drag)
        {
            return;
        }

        // The list has got where it was last asked to go; an earlier request's report leaves the newer one standing.
        if (!e.IsIntermediate && drag.RequestedOffset is { } requested
            && drag.Scroller is { } scroller && Math.Abs(scroller.VerticalOffset - requested) < 0.5)
        {
            drag.RequestedOffset = null;
        }

        UpdateMarquee(drag.Position);
    }

    private void FinishMarquee(bool applyPending = true)
    {
        if (_marquee is not { } drag)
        {
            return;
        }

        _marquee = null;
        _marqueeTimer?.Stop();
        drag.List.Items.VectorChanged -= OnMarqueeRowsChanged;
        if (drag.Scroller is { } scroller)
        {
            scroller.ViewChanged -= OnMarqueeListScrolled;
        }

        if (applyPending)
        {
            ApplyMarqueeSelection(drag, force: true);
        }

        drag.Rect.Visibility = Visibility.Collapsed;
        drag.Rect.Width = 0;
        drag.Rect.Height = 0;
        drag.Container.ReleasePointerCapture(drag.Pointer);
    }

    /// <summary>Whether <paramref name="source"/>, the original source of a pointer event, lies in one of the list's rows.</summary>
    private static bool IsInsideRow(DependencyObject? source, ListViewBase list)
    {
        while (source is not null)
        {
            if (source is ListViewItem) return true;
            if (ReferenceEquals(source, list)) return false;
            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    /// <summary>Whether <paramref name="source"/> lies in a button or a text box of its row: those take their own presses.</summary>
    private static bool IsInsideAControl(DependencyObject? source)
    {
        for (var element = source; element is not null and not ListViewItem; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or TextBox)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The row view <paramref name="source"/> lies in, or the one of the row whose edge was pressed.</summary>
    private static FileRowView? RowViewAt(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is FileRowView view)
            {
                return view;
            }

            if (element is ListViewItem item)
            {
                return FindDescendant<FileRowView>(item);
            }
        }

        return null;
    }
}
