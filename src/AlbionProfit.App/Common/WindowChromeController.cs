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

        // Header background is reported as HTCAPTION, so Windows owns the move loop:
        // a plain click leaves a maximized window maximized, a drag restores it after
        // the drag threshold and continues, and Aero Snap works. This managed path is
        // only reached for client-designated header areas.
        try
        {
            _window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // WPF rejects DragMove when the mouse state changed between event and call.
        }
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

        var scale = VisualTreeHelper.GetDpi(_window);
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
