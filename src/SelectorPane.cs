using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WinSnipper;

/// <summary>
/// One monitor's share of the selector drawing: the frozen screenshot, the dim
/// with its hole, the selection outline and the size badge. Positions arrive in
/// physical screen pixels and are converted with this window's own origin and
/// DPI, so every monitor draws its part of one selection.
/// </summary>
internal sealed class SelectorVisuals
{
    private readonly FrameworkElement _root;
    private readonly Image _image;
    private readonly Rectangle _selection;
    private readonly Border _badge;
    private readonly TextBlock _badgeText;

    // One reused even-odd geometry: [whole pane, selection]. Only the hole
    // moves during a drag, so a mouse move allocates nothing.
    private readonly RectangleGeometry _outer = new();
    private readonly RectangleGeometry _hole = new();

    /// <summary>This window's monitor (clipped to the capture), physical px.</summary>
    internal Int32Rect Pane { get; private set; }

    /// <summary>The captured virtual screen the image covers, physical px.</summary>
    internal Int32Rect Screen { get; private set; }

    internal SelectorVisuals(FrameworkElement root, Image image, Path dim, Rectangle selection,
        Border badge, TextBlock badgeText)
    {
        _root = root;
        _image = image;
        _selection = selection;
        _badge = badge;
        _badgeText = badgeText;
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(_outer);
        group.Children.Add(_hole);
        dim.Data = group;
    }

    private double Scale => VisualTreeHelper.GetDpi(_root).DpiScaleX;

    internal void Place(Int32Rect pane, Int32Rect screen)
    {
        Pane = pane;
        Screen = screen;
        double s = Scale;
        Canvas.SetLeft(_image, (screen.X - pane.X) / s);
        Canvas.SetTop(_image, (screen.Y - pane.Y) / s);
        _image.Width = screen.Width / s;
        _image.Height = screen.Height / s;
    }

    /// <summary>Draws a selection (physical px), or clears it when null.</summary>
    internal void Draw(Rect? selectionPx, string? badge)
    {
        double s = Scale;
        var full = new Rect(0, 0, _root.ActualWidth, _root.ActualHeight);
        if (_outer.Rect != full) _outer.Rect = full;
        if (selectionPx is not { } px)
        {
            _hole.Rect = Rect.Empty;
            _selection.Visibility = _badge.Visibility = Visibility.Collapsed;
            return;
        }
        var r = new Rect((px.X - Pane.X) / s, (px.Y - Pane.Y) / s, px.Width / s, px.Height / s);

        // A hole reaching past the pane would invert under even-odd.
        var hole = Rect.Intersect(r, full);
        _hole.Rect = hole.IsEmpty ? Rect.Empty : hole;
        if (hole.IsEmpty)
        {
            _selection.Visibility = _badge.Visibility = Visibility.Collapsed;
            return;
        }

        _selection.Visibility = Visibility.Visible;
        Canvas.SetLeft(_selection, r.X);
        Canvas.SetTop(_selection, r.Y);
        _selection.Width = r.Width;
        _selection.Height = r.Height;

        if (badge is null)
        {
            _badge.Visibility = Visibility.Collapsed;
            return;
        }
        bool changed = _badgeText.Text != badge;
        if (changed) _badgeText.Text = badge;
        _badge.Visibility = Visibility.Visible;
        if (changed || _badge.DesiredSize.Width == 0)
            _badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = _badge.DesiredSize.Width;
        double bh = _badge.DesiredSize.Height;
        double bx = Math.Clamp(r.Right - bw, 4, Math.Max(4, full.Width - bw - 4));
        double by = r.Bottom + 8;
        if (by + bh > full.Height - 4) by = r.Bottom - bh - 8;
        Canvas.SetLeft(_badge, bx);
        Canvas.SetTop(_badge, by);
    }
}

/// <summary>
/// A selector window for one of the monitors the main <see cref="SnipOverlay"/>
/// is not on. It draws and forwards the mouse; the overlay owns the selection,
/// the keyboard and the modal loop.
///
/// The selector used to be one window across the whole desktop. WPF leaks about
/// one desktop-sized GPU buffer every time such a multi-monitor window is shown
/// (25 MB per snip at 5760 x 1080, 1.4 GB after two days, 2026-11-30); windows
/// that each stay on one monitor do not.
/// </summary>
internal sealed class SelectorPane : Window
{
    private readonly SnipOverlay _owner;
    internal SelectorVisuals Visuals { get; }
    internal Image ScreenImage { get; }

    internal SelectorPane(SnipOverlay owner)
    {
        _owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;

        ScreenImage = new Image { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(ScreenImage, BitmapScalingMode.NearestNeighbor);
        var imageLayer = new Canvas { IsHitTestVisible = false };
        imageLayer.Children.Add(ScreenImage);
        var dim = new Path { Fill = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0)), IsHitTestVisible = false };
        var selection = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0x53, 0xA7, 0xFF)),
            StrokeThickness = 1.5,
            Visibility = Visibility.Collapsed,
        };
        var badgeText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontFamily = new FontFamily("Consolas") };
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x1B, 0x1E, 0x23)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 3, 7, 3),
            Visibility = Visibility.Collapsed,
            Child = badgeText,
        };
        var marks = new Canvas { IsHitTestVisible = false };
        marks.Children.Add(selection);
        marks.Children.Add(badge);
        var root = new Grid();
        root.Children.Add(imageLayer);
        root.Children.Add(dim);
        root.Children.Add(marks);
        Content = root;
        Visuals = new SelectorVisuals(root, ScreenImage, dim, selection, badge, badgeText);
        root.SizeChanged += (_, _) => _owner.RedrawPanes();
    }

    /// <summary>Moves the hidden pane onto its monitor and points it at the capture.</summary>
    internal void Place(Int32Rect pane, Int32Rect screen, ImageSource? image, bool live)
    {
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        MoveWindow(hwnd, pane.X, pane.Y, pane.Width, pane.Height, false);
        ScreenImage.Source = image;
        ScreenImage.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        Visuals.Place(pane, screen);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Never take focus from the overlay: Esc and the mode keys go there.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    // The overlay owns the selection. Each pane captures its own drag (plain
    // WPF capture), and every position is read from the cursor in screen pixels.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _owner.PointerDown(this);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _owner.PointerMove();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _owner.PointerUp(overModeBar: false);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        _owner.PointerCancel();
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern long SetWindowLongPtr(IntPtr hWnd, int index, long value);
}
