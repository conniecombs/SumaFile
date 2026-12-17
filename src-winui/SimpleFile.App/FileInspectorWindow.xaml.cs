using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class FileInspectorWindow : Window
{
    private readonly string _path;
    private readonly DispatcherTimer _tail = new() { Interval = TimeSpan.FromSeconds(1.25) };
    private CancellationTokenSource? _read;
    private string? _matchedQuery;
    private bool _live;
    internal FilePage? Page { get; private set; }
    internal bool Reading => _read is not null;
    private bool _readingTail;
    private bool Busy => Reading && !_readingTail;
    private InspectMode Mode => (InspectMode)Math.Max(0, Format.SelectedIndex);

    internal FileInspectorWindow(string path, ContentHit? searchResult = null)
    {
        _path = path;
        InitializeComponent();
        FileName.Text = Path.GetFileName(path);
        Location.Text = path;
        ToolTipService.SetToolTip(Location, path);
        SecondaryWindowChrome.Apply(this, $"{FileName.Text} · File viewer", 990, 735, cancel: CancelOrClose);
        SecondaryWindowChrome.ApplyMinimum(this, 748, 460);
        Format.ItemsSource = Enum.GetValues<InspectMode>().Select(FileInspector.Name).ToArray();
        Format.SelectedIndex = 0;
        Key(VirtualKey.F, () => Focus(Query));
        Key(VirtualKey.G, () => Focus(Address));
        Key(VirtualKey.Home, () => Jump(First, null!));
        Key(VirtualKey.End, () => Jump(Last, null!));
        Key(VirtualKey.PageUp, () => Jump(PreviousPage, null!));
        Key(VirtualKey.PageDown, () => Jump(NextPage, null!));
        Key(VirtualKey.F3, () => Find(FindNext, null!), VirtualKeyModifiers.None);
        Key(VirtualKey.F3, () => Find(FindPrevious, null!), VirtualKeyModifiers.Shift);
        Key(VirtualKey.F5, () => ReloadFile(Reload, null!), VirtualKeyModifiers.None);
        _tail.Tick += (_, _) =>
        {
            if (_live && !Reading && Follow.IsChecked == true)
                _ = LoadAsync(0, tail: true);
        };
        Closed += (_, _) =>
        {
            _live = false;
            _tail.Stop();
            _read?.Cancel();
        };
        Body.Loaded += (_, _) =>
        {
            if (_live) return;
            _live = true;
            _ = LoadAsync(0, origin: searchResult);
        };
    }

    private static void Focus(TextBox box)
    {
        box.Focus(FocusState.Programmatic);
        box.SelectAll();
    }

    private void Key(VirtualKey key, Action action, VirtualKeyModifiers modifiers = VirtualKeyModifiers.Control)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        shortcut.Invoked += (_, args) =>
        {
            args.Handled = true;
            if (!Busy) action();
        };
        Body.KeyboardAccelerators.Add(shortcut);
    }

    private void FieldKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || Busy) return;
        e.Handled = true;
        if (ReferenceEquals(sender, Query)) Find(FindNext, e);
        else Jump(Go, e);
    }

    private void CancelOrClose()
    {
        if (Busy) _read!.Cancel();
        else Close();
    }

    private void StopReading(object sender, RoutedEventArgs args) => _read?.Cancel();

    private void StopFollowing()
    {
        _tail.Stop();
        if (_readingTail) _read?.Cancel();
        Follow.IsChecked = false;
    }

    private void FollowEnd(object sender, RoutedEventArgs args)
    {
        if (Follow.IsChecked != true)
        {
            StopFollowing();
            Status.Text = "Stopped following. The last block stays visible.";
            return;
        }
        _tail.Start();
        _ = LoadAsync(0, tail: true);
    }

    private void ChangeWrap(object sender, RoutedEventArgs args) => UpdateWrapping();

    private void UpdateWrapping()
    {
        var wrap = Wrap.IsChecked == true && Page?.Mode != InspectMode.Hex;
        PageText.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        Viewport.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Viewport.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
    }

    private void ChangeFormat(object sender, SelectionChangedEventArgs args)
    {
        if (!_live || Busy) return;
        StopFollowing();
        _ = LoadAsync(Page?.Start ?? 0, reload: true);
    }

    private void ReloadFile(object sender, RoutedEventArgs args)
    {
        StopFollowing();
        _ = LoadAsync(Page?.Start ?? 0, reload: true);
    }

    private void Jump(object sender, RoutedEventArgs args)
    {
        if (Busy || Page is not { } page || sender is Button { IsEnabled: false }) return;
        StopFollowing();
        try
        {
            if (ReferenceEquals(sender, Go) && FileInspector.ParseLine(Address.Text) is { } line)
            {
                _ = LoadAsync(0, line: line);
                return;
            }
            long offset = ReferenceEquals(sender, First) ? 0 : ReferenceEquals(sender, Last) ? page.Length :
                ReferenceEquals(sender, PreviousPage) ? page.Previous : ReferenceEquals(sender, NextPage) ? page.End :
                FileInspector.ParseOffset(Address.Text, page.Length);
            _ = LoadAsync(offset);
        }
        catch (InvalidDataException error) { Status.Text = error.Message; }
    }

    private void Find(object sender, RoutedEventArgs args)
    {
        if (Busy || Page is null) return;
        StopFollowing();
        if (Query.Text.Length == 0) Focus(Query);
        else _ = LoadAsync(0, search: Query.Text, previous: ReferenceEquals(sender, FindPrevious));
    }

    private void EnableControls()
    {
        bool ready = !Reading && Page is not null;
        First.IsEnabled = PreviousPage.IsEnabled = ready && Page!.Start > 0;
        Last.IsEnabled = NextPage.IsEnabled = ready && !Page!.Last;
        Go.IsEnabled = Address.IsEnabled = Query.IsEnabled = FindNext.IsEnabled = FindPrevious.IsEnabled = ready;
        Wrap.IsEnabled = ready && Page!.Mode != InspectMode.Hex;
        Reload.IsEnabled = Format.IsEnabled = Follow.IsEnabled = !Reading;
        Stop.Visibility = Reading ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadAsync(long offset, bool tail = false, bool reload = false, string? search = null, bool previous = false,
        ContentHit? origin = null, long? line = null)
    {
        if (!_live || Busy || (tail && Reading)) return;
        if (_readingTail) _read?.Cancel();
        _readingTail = tail;
        using var work = new CancellationTokenSource();
        _read = work;
        var focus = Body.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as TextBox : null;
        if (!tail) EnableControls();
        try
        {
            var page = Page;
            var mode = reload || page is null || tail ? Mode : page.Mode;
            FileHit? hit = null;
            bool wrapped = false;
            Progress<double> ProgressSink() => new(value =>
            {
                if (_live && _read == work) Progress.Value = value;
            });
            if (line is { } requested && page is not null)
            {
                Status.Text = $"Going to line {requested:N0}…";
                Progress.Value = 0;
                offset = await FileInspector.LineOffsetAsync(_path, page, requested, ProgressSink(), work.Token);
            }
            if (search is not null && page is not null)
            {
                Status.Text = "Searching…";
                Progress.Value = 0;
                (hit, wrapped) = await FileInspector.FindAsync(_path, page, search, previous,
                    search == _matchedQuery, ProgressSink(), work.Token);
                if (!_live) return;
                if (hit is null)
                {
                    Status.Text = "No matches in this file.";
                    return;
                }
                offset = hit.Value.Offset;
            }
            var current = await FileInspector.ReadAsync(_path, mode, offset, work.Token,
                reload || tail ? null : page?.Version, tail, hit, origin);
            if (!_live || _read != work || work.IsCancellationRequested) return;
            if (origin is not null)
            {
                hit = current.Match;
                if (hit is not null && current.Highlights is [{ } span] && span.Length <= 1024)
                {
                    var text = current.Display.Substring(span.Start, span.Length);
                    if (text == origin.Matched && !text.Any(char.IsControl)) Query.Text = search = text;
                }
            }
            _matchedQuery = search;
            if (!tail || page?.Version != current.Version || page.End != current.End || page.Display != current.Display)
                ShowPage(current, tail || line is not null && offset == current.Length);
            Status.Text = tail ? "Following the end of the file. Clear Follow end to stop."
                : line is not null ? $"Line {line:N0}   ·   Byte {offset:N0}   ·   0x{offset:X}"
                : origin is not null && hit is null ? "The file differs from the search result. Showing the current file without a highlight."
                : origin is not null && hit is { } found ? $"Search result   ·   Line {origin.Line:N0}   ·   Byte {found.Offset:N0}   ·   {found.Length:N0} bytes"
                : hit is { } result ? $"{(wrapped ? "Wrapped · " : "")}Match at byte {result.Offset:N0}   ·   0x{result.Offset:X}   ·   {result.Length:N0} bytes"
                : current.Length == 0 ? "Empty file."
                : "Ctrl+F to find   ·   Ctrl+G for a byte or line (L42)   ·   Ctrl+Page Up or Page Down to move by block";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (_live && _read == work && !tail) Status.Text = "Stopped. The last block stays visible.";
        }
        catch (Exception error)
        {
            if (!_live || _read != work) return;
            StopFollowing();
            Status.Text = error.Message;
            if (reload && Page is not null) Format.SelectedIndex = (int)Page.Mode;
        }
        finally
        {
            if (_read == work)
            {
                _read = null;
                _readingTail = false;
            }
            if (_live && _read is null)
            {
                Progress.Value = Page is { Length: > 0 } shown ? (double)shown.End / shown.Length : 0;
                EnableControls();
                if (focus is not null && !tail) focus.Focus(FocusState.Programmatic);
            }
        }
    }

    private void ShowPage(FilePage page, bool tail)
    {
        Page = page;
        Query.PlaceholderText = page.Mode == InspectMode.Hex ? "Find bytes, e.g. 50 4B 03 04" : "Find exact text, match case";
        UpdateWrapping();
        PageText.TextHighlighters.Clear();
        PageText.Text = page.Display;
        if (page.Highlights.Length > 0)
        {
            var selected = new TextHighlighter
            {
                Background = ThemeResourceLookup.Brush(Body, "SfAccentSoftBrush"),
                Foreground = ThemeResourceLookup.Brush(Body, "SfTextPrimaryBrush"),
            };
            foreach (var span in page.Highlights)
                selected.Ranges.Add(new TextRange { StartIndex = span.Start, Length = span.Length });
            PageText.TextHighlighters.Add(selected);
        }
        Kind.Text = $"{FileInspector.Name(page.Mode)}   ·   Read-only";
        Position.Text = page.Length == 0 ? "0 bytes" :
            $"Bytes {page.Start:N0}–{page.End - 1:N0}   ·   {page.Length:N0} total   ·   {100.0 * page.End / page.Length:N2}%";
        ToolTipService.SetToolTip(Position, Position.Text);
        if (!tail) Address.Text = "";
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_live && ReferenceEquals(Page, page))
                Viewport.ChangeView(0, tail ? Viewport.ScrollableHeight : 0, null, disableAnimation: true);
        });
    }
}
