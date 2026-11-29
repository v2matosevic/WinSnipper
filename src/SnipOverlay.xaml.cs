using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinSnipper;

/// <summary>
/// Fullscreen selection overlay across the whole virtual screen with three
/// pick modes: drag a region, click a window, or click a screen. For snips it
/// shows a frozen screenshot; for recordings it runs "live" (transparent over
/// the real desktop, so nothing appears to freeze). All selection math is in
/// physical screen pixels so results are pixel-exact regardless of DPI.
///
/// The reusable selector is one window per monitor: this one on the cursor's
/// monitor (mode bar, keyboard, modal loop) and a <see cref="SelectorPane"/>
/// on each other monitor. A single window across several monitors leaked one
/// desktop-sized GPU buffer per show.
/// </summary>
public partial class SnipOverlay : Window
{
    private enum PickMode { Region, Window, Screen }

    private Int32Rect _vs; // the captured virtual screen; SelectionPx is relative to it
    private readonly SelectorVisuals _visuals;
    private readonly List<SelectorPane> _panes = new();
    private Rect? _selectionPx; // what the panes draw, physical screen px
    private string? _badge;
    private readonly bool _live;
    private PickMode _mode = PickMode.Region;
    private bool _dragging;
    private bool _done;
    private bool _accepted;
    private bool _reusable;
    internal bool IsReusable => _reusable;
    internal bool IsClosed { get; private set; }
    private static SnipOverlay? _visibleOverlay;
    private static bool _captureReserved;
    private Point _startPx;
    private Point _curPx;
    private bool _visualsQueued;
    private bool _recordingSelection;

    // Hover target for Window/Screen modes, in physical screen px.
    private Int32Rect? _hover;
    private List<Int32Rect>? _windows; // top-level window rects, topmost first
    private List<Int32Rect>? _screens;

    /// <summary>Selected region relative to the virtual screen origin, in pixels.</summary>
    public Int32Rect? SelectionPx { get; private set; }

    /// <summary>True while any selection overlay is on screen — the snip and
    /// record hotkeys must not stack two fullscreen overlays.</summary>
    public static bool IsOpen => _captureReserved || _visibleOverlay is not null;

    // Reserve before awaiting capture: the recording selector must not open
    // over a screenshot whose pixels are still being prepared.
    internal static IDisposable? TryReserveCapture()
    {
        if (IsOpen) return null;
        _captureReserved = true;
        return new Reservation();
    }

    private sealed class Reservation : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _captureReserved = false;
        }
    }

    /// <summary>Frozen-screenshot overlay (snips). Shows the shot, dims around the selection.</summary>
    public SnipOverlay(BitmapSource screenshot, Int32Rect virtualScreenPx) : this(virtualScreenPx, live: false)
    {
        ScreenImage.Source = screenshot;
    }

    /// <summary>Live overlay (recording): transparent over the real desktop, light dim.</summary>
    public SnipOverlay(Int32Rect virtualScreenPx) : this(virtualScreenPx, live: true) { }

    private SnipOverlay(Int32Rect virtualScreenPx, bool live)
    {
        if (live)
            AllowsTransparency = true; // must be set before the HWND exists
        InitializeComponent();
        if (live)
            Background = Brushes.Transparent; // after InitializeComponent — XAML sets Black
        _visuals = new SelectorVisuals(RootGrid, ScreenImage, DimPath, SelRect, SizeBadge, SizeText);
        Closed += (_, _) =>
        {
            IsClosed = true;
            CancelPendingVisuals();
            if (ReferenceEquals(_visibleOverlay, this)) _visibleOverlay = null;
            if (_reusable) ScreenCapture.RetireShared(ScreenImage.Source);
            ScreenImage.Source = null;
            foreach (var pane in _panes) pane.Close();
            _panes.Clear();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _visibleOverlay = this;
                // Shown after the modal loop has disabled the app's other
                // windows, so the panes stay enabled for the mouse.
                foreach (var pane in _panes) pane.Show();
            }
            else
            {
                CancelPendingVisuals();
                if (ReferenceEquals(_visibleOverlay, this)) _visibleOverlay = null;
                foreach (var pane in _panes) pane.Hide();
            }
        };
        Closing += (_, e) =>
        {
            // Alt+F4 cancels selection without destroying the reusable HWND.
            // Idle Close and application shutdown still tear the window down.
            if (_reusable && IsVisible && !Dispatcher.HasShutdownStarted)
            {
                e.Cancel = true;
                Finish(false);
            }
        };
        RootGrid.SizeChanged += (_, _) => RedrawPanes();
        _vs = virtualScreenPx;
        _live = live;
        _visuals.Place(virtualScreenPx, virtualScreenPx);
        if (live)
        {
            ScreenImage.Visibility = Visibility.Collapsed;
            // Alpha 1: visually nothing, but every pixel stays click-testable
            // (alpha 0 in a layered window would let clicks fall through).
            RootGrid.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            DimPath.Fill = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0));
        }
        Loaded += (_, _) =>
        {
            if (ShowActivated) { Activate(); Focus(); }
            Place();
            RedrawPanes();
            PositionModeBar();
        };
        PositionModeBar();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Place();
    }

    /// <summary>Puts this window on its monitor and fits the image to it.</summary>
    private void Place()
    {
        var pane = _visuals.Pane;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            MoveWindow(hwnd, pane.X, pane.Y, pane.Width, pane.Height, false);
        _visuals.Place(pane, _vs);
    }

    /// <summary>
    /// Splits the capture into one window per monitor: this one on the
    /// cursor's monitor, a pane on each other. Bounds that cover no monitor
    /// (tests) keep a single window over the whole capture.
    /// </summary>
    private void LayoutPanes(Int32Rect bounds)
    {
        _vs = bounds;
        var monitors = new List<Int32Rect>();
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var r = System.Drawing.Rectangle.Intersect(screen.Bounds,
                new System.Drawing.Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            if (r.Width > 0 && r.Height > 0) monitors.Add(new Int32Rect(r.X, r.Y, r.Width, r.Height));
        }
        if (_live || monitors.Count == 0) monitors = new List<Int32Rect> { bounds };
        var cursor = CursorPx();
        var mine = monitors.FirstOrDefault(m => cursor.X >= m.X && cursor.X < m.X + m.Width
                                              && cursor.Y >= m.Y && cursor.Y < m.Y + m.Height, monitors[0]);
        monitors.Remove(mine);

        // Reuse the hidden panes. A pane stays on its monitor; one moves only
        // when the cursor's monitor changed, to the monitor this window left.
        var free = new List<SelectorPane>(_panes);
        var assigned = new SelectorPane?[monitors.Count];
        for (int i = 0; i < monitors.Count; i++)
        {
            assigned[i] = free.FirstOrDefault(p => p.Visuals.Pane == monitors[i]);
            if (assigned[i] is { } kept) free.Remove(kept);
        }
        _panes.Clear();
        for (int i = 0; i < monitors.Count; i++)
        {
            var pane = assigned[i];
            if (pane is null && free.Count > 0) { pane = free[0]; free.RemoveAt(0); }
            pane ??= new SelectorPane(this);
            pane.Place(monitors[i], bounds, ScreenImage.Source, _live);
            _panes.Add(pane);
        }
        foreach (var extra in free) extra.Close();

        _visuals.Place(mine, bounds);
        Place();
    }

    /// <summary>Selector panes on the other monitors (tests cloak them).</summary>
    internal IReadOnlyList<Window> Panes => _panes;

    /// <summary>Parse and lay out an empty screenshot overlay while idle.
    /// Retain its hidden HWNDs, but no desktop pixels or visible window.</summary>
    internal static SnipOverlay PrepareScreenshot()
    {
        var overlay = new SnipOverlay(ScreenCapture.VirtualScreenBounds(), live: false);
        overlay._reusable = true;
        if (overlay.Content is UIElement content)
        {
            content.Measure(new Size(400, 300));
            content.Arrange(new Rect(0, 0, 400, 300));
        }
        new WindowInteropHelper(overlay).EnsureHandle();
        overlay.LayoutPanes(overlay._vs);
        return overlay;
    }

    internal void SetScreenshot(BitmapSource screenshot, Int32Rect bounds)
    {
        CancelPendingVisuals();
        _done = _accepted = _dragging = false;
        SelectionPx = _hover = null;
        _windows = _screens = null;
        _startPx = _curPx = default;
        ReleasePointer();
        SetMode(PickMode.Region);
        ScreenImage.Source = screenshot;
        LayoutPanes(bounds); // Monitors and the cursor may have moved since preparation.
        ShowSelection(null, null);
        PositionModeBar();
    }

    internal void SetRecordingSelection()
    {
        _recordingSelection = true;
        PurposeText.Text = "Record";
        PurposeText.Foreground = Brushes.IndianRed;
        UpdateHint();
        PositionModeBar();
    }

    private void PositionModeBar()
    {
        var monitor = Monitors.FromCursor();
        var origin = _visuals.Pane;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        ModeBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double left = (monitor.Left - origin.X) / scale + Math.Max(8, (monitor.Width / scale - ModeBar.DesiredSize.Width) / 2);
        ModeBar.HorizontalAlignment = HorizontalAlignment.Left;
        ModeBar.Margin = new Thickness(left, (monitor.Top - origin.Y) / scale + 20, 0, 0);
    }

    internal bool ShowScreenshotSelection()
    {
        using var stage = UiWatchdog.Enter("selector");
        ShowDialog(); // Hide ends the modal loop and restores application focus.
        return _accepted; // DialogResult would close the reusable window.
    }

    internal void ClearScreenshot()
    {
        CancelPendingVisuals();
        if (IsVisible) Hide();
        // Keep the session capture surface attached: the next capture's
        // Invalidate() only reaches the render thread while a visual holds it,
        // and a detached one reshows its GPU copy of an older screen (black
        // monitors, 2026-10-29). It is one shared bitmap, so this costs nothing.
        _windows = _screens = null;
        _hover = SelectionPx = null;
        _dragging = false;
        ReleasePointer();
    }

    /// <summary>
    /// Builds one overlay and throws it away so the first real hotkey press is
    /// not also the first time WPF parses this window, resolves its styles and
    /// lays it out. It is never shown: no window is created, nothing appears.
    /// </summary>
    public static void Warm(BitmapSource screenshot, Int32Rect virtualScreenPx)
    {
        if (IsOpen) return; // a real capture is in flight — leave it alone
        SnipOverlay? overlay = null;
        try
        {
            overlay = new SnipOverlay(screenshot, virtualScreenPx);
            if (overlay.Content is UIElement content)
            {
                content.Measure(new Size(400, 300));
                content.Arrange(new Rect(0, 0, 400, 300));
            }
        }
        finally
        {
            try { overlay?.Close(); } catch { }
        }
    }

    // ---------- mode switching ----------

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (HintText is null) return; // initial IsChecked fires during InitializeComponent
        _mode = sender == ModeWindowBtn ? PickMode.Window
              : sender == ModeScreenBtn ? PickMode.Screen
              : PickMode.Region;
        UpdateHint();
        CancelPendingVisuals();
        _dragging = false;
        _hover = null;
        ShowSelection(null, null);
        if (_mode == PickMode.Window) _windows ??= EnumerateWindowRects();
        if (_mode == PickMode.Screen) _screens ??= EnumerateScreenRects();
        RefreshHover();
    }

    private void UpdateHint()
    {
        HintText.Text = _mode switch
        {
            PickMode.Window => _recordingSelection ? "Click a window to record   ·   Esc cancels" : "Click a window   ·   Esc to cancel",
            PickMode.Screen => _recordingSelection ? "Click a screen to record   ·   Esc cancels" : "Click a screen   ·   Esc to cancel",
            _ => _recordingSelection ? "Drag an area to record   ·   Esc cancels" : "Drag to select   ·   Esc to cancel",
        };
    }

    private void SetMode(PickMode mode)
    {
        (mode switch
        {
            PickMode.Window => ModeWindowBtn,
            PickMode.Screen => ModeScreenBtn,
            _ => ModeRegionBtn,
        }).IsChecked = true;
    }

    // ---------- mouse ----------

    // The panes on the other monitors forward their mouse here. Positions are
    // always read from the cursor in screen pixels, so it does not matter
    // which window the event arrived on.

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (ModeBar.IsMouseOver) return;
        PointerDown(this);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        PointerMove();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        PointerUp(ModeBar.IsMouseOver);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        PointerCancel();
    }

    /// <summary>Starts a region drag; the window it began on keeps the mouse.</summary>
    internal void PointerDown(UIElement source)
    {
        if (_done || _mode != PickMode.Region) return;
        _dragging = true;
        _startPx = _curPx = CursorPx();
        source.CaptureMouse();
        UpdateRegionVisuals();
    }

    internal void PointerCancel() => Finish(false);

    private static void ReleasePointer()
    {
        if (Mouse.Captured is not null) Mouse.Capture(null);
    }

    internal void PointerMove()
    {
        if (_done) return;
        if (_mode == PickMode.Region)
        {
            if (!_dragging) return;
            _curPx = CursorPx();
            QueueVisuals();
        }
        else
        {
            QueueVisuals();
        }
    }

    // Mouse devices can deliver thousands of events per second. Keep the
    // latest coordinates and draw once at the next compositor frame.
    private void QueueVisuals()
    {
        if (_visualsQueued) return;
        _visualsQueued = true;
        CompositionTarget.Rendering += RenderPendingVisuals;
    }

    private void CancelPendingVisuals()
    {
        if (!_visualsQueued) return;
        _visualsQueued = false;
        CompositionTarget.Rendering -= RenderPendingVisuals;
    }

    private void RenderPendingVisuals(object? sender, EventArgs e)
    {
        CancelPendingVisuals();
        if (_done) return;
        if (_mode == PickMode.Region) { if (_dragging) UpdateRegionVisuals(); }
        else RefreshHover();
    }

    internal void PointerUp(bool overModeBar)
    {
        if (_done || (overModeBar && !_dragging)) return;

        if (_mode != PickMode.Region)
        {
            RefreshHover(); // Accept the actual release position, even before the next render.
            if (_hover is { } target)
                FinishWith(target.X - _vs.X, target.Y - _vs.Y, target.Width, target.Height);
            return;
        }

        if (!_dragging) return;
        _dragging = false;
        ReleasePointer();
        _curPx = CursorPx();

        int x = (int)Math.Round(Math.Min(_startPx.X, _curPx.X)) - _vs.X;
        int y = (int)Math.Round(Math.Min(_startPx.Y, _curPx.Y)) - _vs.Y;
        int w = (int)Math.Round(Math.Abs(_curPx.X - _startPx.X));
        int h = (int)Math.Round(Math.Abs(_curPx.Y - _startPx.Y));
        FinishWith(x, y, w, h);
    }

    private void FinishWith(int x, int y, int w, int h)
    {
        x = Math.Clamp(x, 0, _vs.Width);
        y = Math.Clamp(y, 0, _vs.Height);
        w = Math.Clamp(w, 0, _vs.Width - x);
        h = Math.Clamp(h, 0, _vs.Height - y);

        if (w < 4 || h < 4)
        {
            Finish(false);
            return;
        }

        SelectionPx = new Int32Rect(x, y, w, h);
        Finish(true);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Finish(false);
                break;
            case Key.D1 or Key.R:
                SetMode(PickMode.Region);
                break;
            case Key.D2 or Key.W:
                SetMode(PickMode.Window);
                break;
            case Key.D3 or Key.S:
                SetMode(PickMode.Screen);
                break;
        }
    }

    private void Finish(bool ok)
    {
        if (_done) return;
        _done = true;
        CancelPendingVisuals();
        ReleasePointer();
        if (_reusable)
        {
            _accepted = ok;
            Hide();
        }
        else DialogResult = ok;
    }

    // ---------- hover pick (Window / Screen modes) ----------

    private void RefreshHover()
    {
        if (_mode == PickMode.Region) return;
        var p = CursorPx();
        var list = _mode == PickMode.Window ? _windows : _screens;
        Int32Rect? hit = null;
        if (list is not null)
        {
            foreach (var r in list) // topmost first
            {
                if (p.X >= r.X && p.X < r.X + r.Width && p.Y >= r.Y && p.Y < r.Y + r.Height)
                {
                    hit = r;
                    break;
                }
            }
        }
        if (_hover == hit) return;
        _hover = hit;
        ShowHighlight(hit);
    }

    private void ShowHighlight(Int32Rect? rectPx)
    {
        if (rectPx is not { } r) ShowSelection(null, null);
        else ShowSelection(new Rect(r.X, r.Y, r.Width, r.Height), $"{r.Width} × {r.Height}");
    }

    private void UpdateRegionVisuals()
    {
        int pw = (int)Math.Round(Math.Abs(_curPx.X - _startPx.X));
        int ph = (int)Math.Round(Math.Abs(_curPx.Y - _startPx.Y));
        ShowSelection(new Rect(_startPx, _curPx), $"{pw} × {ph}");
    }

    /// <summary>Draws one selection (physical screen px) across every monitor.</summary>
    private void ShowSelection(Rect? selectionPx, string? badge)
    {
        _selectionPx = selectionPx;
        _badge = badge;
        RedrawPanes();
    }

    /// <summary>
    /// Redraws the current selection in this window and every pane. The size
    /// badge goes to the monitor holding the selection's bottom-right corner.
    /// </summary>
    internal void RedrawPanes()
    {
        SelectorVisuals? badgeOwner = null;
        if (_selectionPx is { } s)
        {
            double cx = s.Right - 1, cy = s.Bottom - 1;
            bool Holds(SelectorVisuals v) => cx >= v.Pane.X && cx < v.Pane.X + v.Pane.Width
                                          && cy >= v.Pane.Y && cy < v.Pane.Y + v.Pane.Height;
            badgeOwner = Holds(_visuals) ? _visuals : _panes.Select(p => p.Visuals).FirstOrDefault(Holds) ?? _visuals;
        }
        _visuals.Draw(_selectionPx, ReferenceEquals(badgeOwner, _visuals) ? _badge : null);
        foreach (var pane in _panes)
            pane.Visuals.Draw(_selectionPx, ReferenceEquals(badgeOwner, pane.Visuals) ? _badge : null);
    }

    private static Point CursorPx()
    {
        GetCursorPos(out var p);
        return new Point(p.X, p.Y);
    }

    // ---------- window / screen enumeration ----------

    private List<Int32Rect> EnumerateScreenRects()
    {
        var list = new List<Int32Rect>();
        foreach (var s in System.Windows.Forms.Screen.AllScreens)
            list.Add(new Int32Rect(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height));
        return list;
    }

    /// <summary>Visible top-level windows in z-order (topmost first), DWM frame bounds in px.</summary>
    private List<Int32Rect> EnumerateWindowRects()
    {
        var list = new List<Int32Rect>();
        int ownPid = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out int pid);
            if (pid == ownPid) return true; // this overlay, thumbs, HUD

            long ex = GetWindowLongPtr(hwnd, -20 /* GWL_EXSTYLE */);
            if ((ex & 0x80) != 0) return true; // WS_EX_TOOLWINDOW

            // Cloaked windows (UWP ghosts, other virtual desktops) look
            // visible but aren't on screen.
            if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var cls = new StringBuilder(64);
            GetClassName(hwnd, cls, 64);
            string c = cls.ToString();
            if (c is "Progman" or "WorkerW") return true; // wallpaper layers

            if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) != 0)
                if (!GetWindowRect(hwnd, out r)) return true;

            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 30 || h < 30) return true;
            list.Add(new Int32Rect(r.Left, r.Top, w, h));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // ---------- P/Invoke ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
}
