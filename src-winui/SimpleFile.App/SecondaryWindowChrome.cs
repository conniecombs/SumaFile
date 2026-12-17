using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace SimpleFile.App;

/// <summary>
/// One place for secondary-window setup: title, icon, backdrop, presenter flags, a DPI-aware
/// initial size (AppWindow.Resize takes physical pixels) and the app theme, which is pushed to
/// every live window when the user changes it. Windows that pass <c>cancel</c> / <c>primary</c>
/// also get Escape and Ctrl+Enter accelerators on their content root.
/// </summary>
internal static class SecondaryWindowChrome
{
    private static readonly List<WeakReference<Window>> LiveWindows = [];
    private static ElementTheme _theme = ElementTheme.Default;

    public static void Apply(
        Window window,
        string? title,
        int logicalWidth,
        int logicalHeight,
        bool mica = true,
        Action? cancel = null,
        Action? primary = null)
    {
        if (title is not null)
        {
            window.Title = title;
        }

        AppIcon.ApplyTo(window);
        if (mica)
        {
            window.SystemBackdrop = new MicaBackdrop();
        }

        Resize(window, logicalWidth, logicalHeight);
        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
        }

        ApplyThemeTo(window, _theme);
        RegisterAccelerators(window, cancel, primary);
        lock (LiveWindows)
        {
            LiveWindows.RemoveAll(reference => !reference.TryGetTarget(out _));
            LiveWindows.Add(new WeakReference<Window>(window));
        }

        window.Closed += (_, _) =>
        {
            lock (LiveWindows)
            {
                LiveWindows.RemoveAll(reference => !reference.TryGetTarget(out var live) || ReferenceEquals(live, window));
            }
        };
    }

    /// <summary>
    /// Keeps the window from being made smaller than its content's minimum, given in DIPs. A window dragged
    /// below it cut its content off: the Settings window's Save and Cancel left the window. On a display
    /// that cannot hold the minimum the window may be as small as the display's work area, and the content's
    /// own minimum is lowered to what it then has, so that it scrolls. Call it after <see cref="Apply"/>.
    /// </summary>
    public static void ApplyMinimum(Window window, int contentWidth, int contentHeight)
    {
        try
        {
            var appWindow = window.AppWindow;
            var size = appWindow.Size;
            var client = appWindow.ClientSize;
            var work = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
            var fitted = SimpleFile.Core.WindowMinimum.Fit(
                contentWidth,
                contentHeight,
                ScaleFor(window),
                size.Width - client.Width,
                size.Height - client.Height,
                work?.Width ?? 0,
                work?.Height ?? 0);
            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = fitted.WindowWidth;
                presenter.PreferredMinimumHeight = fitted.WindowHeight;
            }

            if (window.Content is FrameworkElement root)
            {
                root.MinWidth = fitted.ContentWidth;
                root.MinHeight = fitted.ContentHeight;
            }

            // As it opens the window is no smaller than that, and no larger than the display holds.
            var width = Math.Max(size.Width, fitted.WindowWidth);
            var height = Math.Max(size.Height, fitted.WindowHeight);
            if (work is { Width: > 0, Height: > 0 } area)
            {
                width = Math.Min(width, area.Width);
                height = Math.Min(height, area.Height);
            }

            if (width != size.Width || height != size.Height)
            {
                appWindow.Resize(new SizeInt32(width, height));
            }
        }
        catch (Exception)
        {
            // A window without a minimum is the window as it was.
        }
    }

    /// <summary>The secondary windows that are open: the UI smoke looks at each for controls it cuts off.</summary>
    public static IReadOnlyList<Window> OpenWindows()
    {
        lock (LiveWindows)
        {
            return [.. LiveWindows.Select(reference => reference.TryGetTarget(out var window) ? window : null).OfType<Window>()];
        }
    }

    /// <summary>
    /// The open window whose content is on <paramref name="root"/>: one of the secondary windows, or
    /// <paramref name="main"/>, the main window, which is not among them. Null when no open window has that root.
    /// </summary>
    public static Window? WindowFor(XamlRoot? root, Window? main)
    {
        if (root is null)
        {
            return null;
        }

        foreach (var window in OpenWindows())
        {
            if (ReferenceEquals(RootOf(window), root))
            {
                return window;
            }
        }

        return main is not null && ReferenceEquals(RootOf(main), root) ? main : null;
    }

    /// <summary>Brings <paramref name="window"/> to the front, restored when it is minimized.</summary>
    public static void BringToFront(Window window)
    {
        try
        {
            if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            {
                presenter.Restore();
            }

            window.Activate();
        }
        catch (Exception)
        {
            // The window is closing: there is nothing to bring to the front.
        }
    }

    /// <summary>The root of the window's content, or null when the window has none or it is already gone.</summary>
    private static XamlRoot? RootOf(Window window)
    {
        try
        {
            return window.Content?.XamlRoot;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Escape runs <paramref name="cancel"/>; Ctrl+Enter runs <paramref name="primary"/>.</summary>
    private static void RegisterAccelerators(Window window, Action? cancel, Action? primary)
    {
        if (window.Content is not UIElement root || (cancel is null && primary is null))
        {
            return;
        }

        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        if (cancel is not null)
        {
            AddAccelerator(root, VirtualKey.Escape, VirtualKeyModifiers.None, cancel);
        }

        if (primary is not null)
        {
            AddAccelerator(root, VirtualKey.Enter, VirtualKeyModifiers.Control, primary);
        }
    }

    /// <summary>
    /// Adds a key chord of the window's own, on its content root. It does not fire behind a popup open in
    /// the window, as the window's Escape and Ctrl+Enter do not.
    /// </summary>
    public static void AddAccelerator(Window window, VirtualKey key, VirtualKeyModifiers modifiers, Action invoke)
    {
        if (window.Content is UIElement root)
        {
            root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
            AddAccelerator(root, key, modifiers, invoke);
        }
    }

    private static void AddAccelerator(UIElement root, VirtualKey key, VirtualKeyModifiers modifiers, Action invoke)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            // A ContentDialog, flyout or ComboBox dropdown open in this window owns the key:
            // Escape closes that popup, not the whole window.
            if (HasOpenPopup(root))
            {
                return;
            }

            args.Handled = true;
            invoke();
        };
        root.KeyboardAccelerators.Add(accelerator);
    }

    /// <summary>True when a popup other than a hover tooltip is open on <paramref name="root"/>'s XamlRoot.</summary>
    private static bool HasOpenPopup(UIElement root)
    {
        if (root.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        return VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
            .Any(popup => popup.IsOpen && popup.Child is not Microsoft.UI.Xaml.Controls.ToolTip);
    }

    /// <summary>Resizes to a size given in device-independent pixels.</summary>
    public static void Resize(Window window, int logicalWidth, int logicalHeight)
    {
        var scale = ScaleFor(window);
        window.AppWindow.Resize(new SizeInt32(PhysicalPixels(logicalWidth, scale), PhysicalPixels(logicalHeight, scale)));
    }

    /// <summary>A DIP length in physical pixels; saturates instead of overflowing, whatever the length and scale.</summary>
    private static int PhysicalPixels(int logical, double scale) =>
        (int)Math.Clamp(Math.Round(logical * scale), 0, int.MaxValue);

    public static double ScaleFor(Window window)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var dpi = GetDpiForWindow(hwnd);
            if (dpi > 0)
            {
                return dpi / 96.0;
            }
        }
        catch
        {
            // Fall through to the unscaled size.
        }

        return 1.0;
    }

    /// <summary>Applies the app theme now and to every window opened through <see cref="Apply"/> later.</summary>
    public static void ApplyTheme(ElementTheme theme)
    {
        _theme = theme;
        Window[] live;
        lock (LiveWindows)
        {
            live = LiveWindows
                .Select(reference => reference.TryGetTarget(out var window) ? window : null)
                .OfType<Window>()
                .ToArray();
        }

        foreach (var window in live)
        {
            ApplyThemeTo(window, theme);
        }
    }

    private static void ApplyThemeTo(Window window, ElementTheme theme)
    {
        if (window.Content is FrameworkElement root)
        {
            root.RequestedTheme = theme;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
