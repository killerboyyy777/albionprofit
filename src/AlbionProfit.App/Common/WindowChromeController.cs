// Adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// Common/WindowChromeController.cs, licensed GPL-3.0. Drag, maximize and button glyphs
// follow the original; the WM_NCHITTEST hook was added so a borderless window keeps
// native resize edges, caption dragging and Windows Aero Snap.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace AlbionProfit.App.Common;

public sealed class WindowChromeController : IDisposable
{
    private const int WmNcHitTest = 0x0084;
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

    public void DragMoveOnMouseDown(MouseButtonEventArgs? e)
    {
        if (e is null || e.ChangedButton != MouseButton.Left
            || e.ButtonState != MouseButtonState.Pressed || e.ClickCount != 1)
            return;

        try
        {
            _window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // WPF rejects DragMove when the mouse state changed between event and call.
        }
    }

    public void ToggleMaximizeOnDoubleClick(MouseButtonEventArgs? e)
    {
        if (e is null || e.ChangedButton != MouseButton.Left || e.ClickCount != 2) return;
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
        _window.MaxHeight = SystemParameters.WorkArea.Height;
        if (_maximizedResizeMode.HasValue) _window.ResizeMode = _maximizedResizeMode.Value;
        _window.WindowState = WindowState.Maximized;
        _isMaximized = true;
        UpdateMaximizeButtonContent();
    }

    private void Restore()
    {
        _window.WindowState = WindowState.Normal;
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
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmNcHitTest || _window.WindowState == WindowState.Maximized)
            return IntPtr.Zero;
        if (!GetWindowRect(hwnd, out var rect)) return IntPtr.Zero;

        var raw = lParam.ToInt64();
        var x = (short)(raw & 0xFFFF);
        var y = (short)((raw >> 16) & 0xFFFF);

        var left = Math.Abs(x - rect.Left) <= ResizeBorder;
        var right = Math.Abs(x - rect.Right) <= ResizeBorder;
        var top = Math.Abs(y - rect.Top) <= ResizeBorder;
        var bottom = Math.Abs(y - rect.Bottom) <= ResizeBorder;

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
            var inHeader = y >= rect.Top && y <= rect.Top + _headerHeight;
            var overButtons = x >= rect.Right - _captionButtonAreaWidth;
            if (!inHeader || overButtons) return IntPtr.Zero;
            hit = HtCaption;
        }

        handled = true;
        return new IntPtr(hit.Value);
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
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
}
