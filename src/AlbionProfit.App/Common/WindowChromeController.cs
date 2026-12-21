// Adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// Common/WindowChromeController.cs, licensed GPL-3.0. Drag, maximize and button glyphs
// follow the original; the WM_NCHITTEST hook was added so a borderless window keeps
// native resize edges, caption dragging and Windows Aero Snap.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WpfPoint = System.Windows.Point;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfRadioButton = System.Windows.Controls.RadioButton;
using WpfSlider = System.Windows.Controls.Slider;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfListView = System.Windows.Controls.ListView;
using WpfDataGrid = System.Windows.Controls.DataGrid;

namespace AlbionProfit.App.Common;

public sealed class WindowChromeController : IDisposable
{
    private const int WmNcHitTest = 0x0084;
    private const int WmDpiChanged = 0x02E0;
    private const int MonitorDefaultToNearest = 0x00000002;
    private const int HtClient = 1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int ResizeBorder = 6;
    private const int RestoreButtonContent = 2;
    private const int MaximizeButtonContent = 1;

    private readonly Window _window;
    private readonly Button _maximizeButton;
    private readonly ResizeMode _restoredResizeMode;
    private readonly ResizeMode? _maximizedResizeMode;
    private readonly int _headerHeight;
    private readonly double _captionButtonAreaWidth;
    private bool _isMaximized;
    private HwndSource? _source;

    // Cached DPI for the monitor the window currently lives on. WM_DPICHANGED
    // refreshes it as soon as the window crosses onto a differently-scaled monitor,
    // so resize hit testing and header drag convert DIPs with the new scale instead
    // of the one the window was created with.
    private DpiScale _dpi = new(1d, 1d);

    public WindowChromeController(
        Window window,
        Button maximizeButton,
        ResizeMode restoredResizeMode,
        ResizeMode? maximizedResizeMode = null,
        int headerHeight = 90,
        double captionButtonAreaWidth = 110)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _maximizeButton = maximizeButton ?? throw new ArgumentNullException(nameof(maximizeButton));
        _restoredResizeMode = restoredResizeMode;
        _maximizedResizeMode = maximizedResizeMode;
        _headerHeight = headerHeight;
        _captionButtonAreaWidth = captionButtonAreaWidth;
        _isMaximized = window.WindowState == WindowState.Maximized;

        UpdateMaximizeButtonContent();
        _window.StateChanged += Window_StateChanged;
        _window.SourceInitialized += Window_SourceInitialized;
    }

    private bool _pendingMaximizedDrag;
    private bool _manualDrag;
    private System.Drawing.Point _dragStart;
    private System.Drawing.Point _lastCursor;

    public void DragMoveOnMouseDown(MouseButtonEventArgs? e)
    {
        if (e is null || e.ChangedButton != MouseButton.Left
            || e.ButtonState != MouseButtonState.Pressed || e.ClickCount != 1)
            return;

        if (_window.WindowState == WindowState.Maximized)
        {
            // Maximized headers are HTCLIENT (the hook bails out), so WPF's DragMove
            // refuses to move. Defer restoration until the pointer passes the drag
            // threshold: a plain click must leave the window maximized.
            _pendingMaximizedDrag = true;
            _dragStart = System.Windows.Forms.Cursor.Position;
            return;
        }

        try
        {
            _window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // WPF rejects DragMove when the mouse state changed between event and call.
        }
    }

    /// <summary>Continues a header drag that began on a maximized window.</summary>
    public void ContinueHeaderDrag(WpfMouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndHeaderDrag();
            return;
        }

        var cursor = System.Windows.Forms.Cursor.Position;
        if (_pendingMaximizedDrag)
        {
            if (Math.Abs(cursor.X - _dragStart.X) + Math.Abs(cursor.Y - _dragStart.Y) < 4) return;
            RestoreProportionallyUnder(cursor);
            _pendingMaximizedDrag = false;
            _manualDrag = true;
            _lastCursor = cursor;
            return;
        }

        if (!_manualDrag) return;
        var scale = _dpi.DpiScaleX;
        _window.Left += (cursor.X - _lastCursor.X) / scale;
        _window.Top += (cursor.Y - _lastCursor.Y) / scale;
        _lastCursor = cursor;
    }

    public void EndHeaderDrag()
    {
        _pendingMaximizedDrag = false;
        _manualDrag = false;
    }

    private void RestoreProportionallyUnder(System.Drawing.Point cursor)
    {
        var dpi = _dpi;
        // The primary monitor's DIP work area is wrong here: the cursor is a physical
        // virtual-desktop point. Ask Windows for the monitor under the cursor and use
        // its physical work rect (taskbar already removed).
        var work = GetWorkAreaUnder(cursor);
        var (ratioX, ratioY) = ComputeWorkAreaRatio(
            cursor.X, cursor.Y, work.Left, work.Top, work.Right, work.Bottom);

        Restore();
        var width = Math.Max(1d, _window.ActualWidth * dpi.DpiScaleX);
        var height = Math.Max(1d, _window.ActualHeight * dpi.DpiScaleY);
        _window.Left = (cursor.X - ratioX * width) / dpi.DpiScaleX;
        _window.Top = (cursor.Y - ratioY * height) / dpi.DpiScaleY;
    }

    /// <summary>Pure ratio math; cursor and work rect are both physical pixels.</summary>
    private static (double RatioX, double RatioY) ComputeWorkAreaRatio(
        int cursorX, int cursorY, int workLeft, int workTop, int workRight, int workBottom)
    {
        var workWidth = Math.Max(1d, (double)workRight - workLeft);
        var workHeight = Math.Max(1d, (double)workBottom - workTop);
        return (
            Math.Clamp((cursorX - workLeft) / workWidth, 0, 1),
            Math.Clamp((cursorY - workTop) / workHeight, 0, 1));
    }

    private static Rect GetWorkAreaUnder(System.Drawing.Point cursor)
    {
        var monitor = MonitorFromPoint(new NativePoint(cursor.X, cursor.Y), MonitorDefaultToNearest);
        var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            return info.RcWork;

        // Defensive fallback: the primary screen in physical pixels if the API fails.
        return new Rect
        {
            Left = 0,
            Top = 0,
            Right = GetSystemMetrics(0),  // SM_CXSCREEN
            Bottom = GetSystemMetrics(1), // SM_CYSCREEN
        };
    }

    /// <summary>Header drag/double-click handler; ignores clicks that originated on controls.</summary>
    public void HandleHeaderMouseDown(MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInteractive(source)) return;
        DragMoveOnMouseDown(e);
        ToggleMaximizeOnDoubleClick(e);
    }

    public void ToggleMaximizeOnDoubleClick(MouseButtonEventArgs? e)
    {
        if (e is null || e.ChangedButton != MouseButton.Left) return;
        // WPF keeps incrementing ClickCount on rapid sequences (3, 4, ...); every
        // even click is another double-click.
        if (e.ClickCount % 2 != 0) return;
        ToggleMaximize();
        e.Handled = true;
    }

    public void ToggleMaximize()
    {
        if (_isMaximized) Restore();
        else Maximize();
    }

    private void Maximize()
    {
        // A borderless maximized window is already work-area sized plus its invisible
        // resize frame; capping MaxHeight would leave a desktop strip at the bottom.
        if (_maximizedResizeMode.HasValue) _window.ResizeMode = _maximizedResizeMode.Value;
        _window.WindowState = WindowState.Maximized;
        _isMaximized = true;
        UpdateMaximizeButtonContent();
    }

    private void Restore()
    {
        _window.WindowState = WindowState.Normal;
        _window.MaxHeight = double.PositiveInfinity; // clear any externally applied cap
        _window.ResizeMode = _restoredResizeMode;
        _isMaximized = false;
        UpdateMaximizeButtonContent();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        _isMaximized = _window.WindowState == WindowState.Maximized;
        UpdateMaximizeButtonContent();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(_window).Handle);
        _dpi = VisualTreeHelper.GetDpi(_window);
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDpiChanged)
        {
            // wParam holds the new monitor's DPI: LOWORD = dpiX, HIWORD = dpiY
            // (96 = 100%). Refresh the cached scale before the next hit test or
            // drag so DIP conversions follow the monitor immediately. Leave
            // `handled` false so Windows still applies the suggested rectangle.
            var dpiRaw = wParam.ToInt64();
            var dpiX = (short)(dpiRaw & 0xFFFF);
            var dpiY = (short)((dpiRaw >> 16) & 0xFFFF);
            if (dpiX > 0 && dpiY > 0)
                _dpi = new DpiScale(dpiX / 96d, dpiY / 96d);
            return IntPtr.Zero;
        }

        // While a maximized-header drag is pending or running the header must stay
        // HTCLIENT: once it becomes HTCAPTION Windows sends WM_NCMOUSEMOVE and WPF
        // stops raising MouseMove/MouseUp, so the manual drag would freeze mid-way.
        if (message != WmNcHitTest || _window.WindowState == WindowState.Maximized
            || _pendingMaximizedDrag || _manualDrag)
            return IntPtr.Zero;
        if (!GetWindowRect(hwnd, out var rect)) return IntPtr.Zero;

        var raw = lParam.ToInt64();
        var x = (short)(raw & 0xFFFF);
        var y = (short)((raw >> 16) & 0xFFFF);

        var scale = _dpi;
        var resizePhysical = ResizeBorder * Math.Max(scale.DpiScaleX, scale.DpiScaleY);
        var left = Math.Abs(x - rect.Left) <= resizePhysical;
        var right = Math.Abs(x - rect.Right) <= resizePhysical;
        var top = Math.Abs(y - rect.Top) <= resizePhysical;
        var bottom = Math.Abs(y - rect.Bottom) <= resizePhysical;

        int? hit = (left, top) switch
        {
            (true, true) => HtTopLeft,
            (true, false) when bottom => HtBottomLeft,
            (true, _) => HtLeft,
            _ => null
        };
        hit ??= (right, top) switch
        {
            (true, true) => HtTopRight,
            (true, false) when bottom => HtBottomRight,
            (true, _) => HtRight,
            _ => null
        };
        hit ??= top ? HtTop : bottom ? HtBottom : null;

        if (hit is null)
        {
            // WM_NCHITTEST coordinates are physical pixels; the layout is in DIPs.
            var headerPhysical = _headerHeight * scale.DpiScaleY;
            var buttonsPhysical = _captionButtonAreaWidth * scale.DpiScaleX;
            var inHeader = y >= rect.Top && y <= rect.Top + headerPhysical;
            var overButtons = x >= rect.Right - buttonsPhysical;
            if (!inHeader || overButtons) return IntPtr.Zero;

            // Never claim a header point that is over an interactive control: the
            // combobox, alerts button and window buttons must keep receiving input.
            var point = new WpfPoint((x - rect.Left) / scale.DpiScaleX, (y - rect.Top) / scale.DpiScaleY);
            var visual = VisualTreeHelper.HitTest(_window, point)?.VisualHit;
            if (visual is not null && IsInteractive(visual))
            {
                handled = true;
                return new IntPtr(HtClient);
            }
            // The header background is a native caption: with WS_MAXIMIZEBOX present
            // Windows handles drag (including Aero Snap) and double-click maximize.
            // Points over interactive controls were already returned as HTCLIENT above.
            hit = HtCaption;
        }

        handled = true;
        return new IntPtr(hit.Value);
    }

    private static bool IsInteractive(DependencyObject element)
    {
        while (element is not null)
        {
            if (element is WpfButtonBase or WpfComboBox or WpfTextBox or WpfCheckBox or WpfRadioButton
                or WpfSlider or WpfListBox or WpfListView or WpfDataGrid)
                return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private void UpdateMaximizeButtonContent() =>
        _maximizeButton.Content = _isMaximized ? RestoreButtonContent : MaximizeButtonContent;

    public void Dispose()
    {
        _window.SourceInitialized -= Window_SourceInitialized;
        _window.StateChanged -= Window_StateChanged;
        _source?.RemoveHook(WndProc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;

        public NativePoint(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public int DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, int dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
