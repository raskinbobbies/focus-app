using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FocusApp;

/// The toast as an overlay (owner, 2026-12-04: "the undo toast should be an overlay instead of changing window
/// sizes"). It used to be a layout row, so showing it shrank the content area and every attached app window was
/// resized, and resized back when it went. Now it floats over the bottom of the content area in a window of its own
/// (OverlayWindow, like the sidebar and the email panel: owned by this window, never in the taskbar, never
/// activated by showing or a click), sized to the message and placed by ToastPlace. It follows this window (moved,
/// resized, minimised, hidden, DPI) and goes where ZPlace says in the z-order, over the attached app windows.
/// Nothing in the layout changes when it shows or hides. F6 reaches its buttons (outside this window's Tab order).
public partial class ViewWindow
{
    /// The toast. Its window is _toast; show messages with ShowToast.
    public readonly Toast ToastBar = new();
    OverlayWindow _toast = null!;
    bool _toastByKeys; // F6 brought the keys in; until it loses them or the message goes

    void InitToast()
    {
        // A click on Undo or ✕ leaves the keys where they are: the view or its app keeps them.
        _toast = new OverlayWindow(ToastBar, "Notification") { ClickWithoutActivating = () => true };
        ToastBar.Changed += PlaceToast;
        Host.SizeChanged += (_, _) => PlaceToast();
        LocationChanged += (_, _) => PlaceToast();
        IsVisibleChanged += (_, _) => PlaceToast();
        StateChanged += (_, _) => PlaceToast();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceToast, DispatcherPriority.Loaded);
        _toast.DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceToast, DispatcherPriority.Loaded);
        _toast.Deactivated += (_, _) => _toastByKeys = false;
        _toast.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F6 || Keyboard.Modifiers != ModifierKeys.None) return;
            _toastByKeys = false;
            Activate();
            PositionActiveWindow(activate: true);
            e.Handled = true;
        };
        var closed = false; // Windows destroys owned windows with their owner
        _toast.Closed += (_, _) => closed = true;
        Closed += (_, _) => { if (!closed) _toast.CloseForGood(); };
    }

    /// Float the toast over the content area's bottom centre (screen pixels), or hide its window.
    void PlaceToast()
    {
        if (_toast == null) return; // before InitToast
        var hostSize = Host.ActualWidth >= 1 && Host.ActualHeight >= 1 && PresentationSource.FromVisual(Host) != null;
        var viewVisible = IsVisible && _hwnd != IntPtr.Zero && Host.IsVisible;
        var minimised = WindowState == WindowState.Minimized || _hwnd != IntPtr.Zero && Native.IsIconic(_hwnd);
        if (!ToastPlace.Shows(ToastBar.Visibility == Visibility.Visible, viewVisible, minimised, hostSize))
        {
            var hadKeys = _toastByKeys; // before Hide: hiding the active window runs Deactivated, which clears it
            _toast.Hide();
            if (ToastPlace.KeysBackToView(hadKeys, ToastBar.Visibility == Visibility.Visible))
            {
                _toastByKeys = false; // the message went (Esc, a button, its time): the keys go back to the view
                Activate();
                PositionActiveWindow(activate: true);
            }
            return;
        }
        var tl = Host.PointToScreen(new Point(0, 0));
        var br = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
        var px = (br.X - tl.X) / Host.ActualWidth;
        ToastBar.MaxWidth = ToastPlace.MaxWidth(Host.ActualWidth);
        ToastBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = ToastBar.DesiredSize;
        var box = ToastPlace.At(
            new Box((int)Math.Round(tl.X), (int)Math.Round(tl.Y), (int)Math.Round(br.X), (int)Math.Round(br.Y)),
            (int)Math.Ceiling(size.Width * px), (int)Math.Ceiling(size.Height * px),
            (int)Math.Round(ToastPlace.GapDips * px), (int)Math.Round(ToastPlace.BelowDips * px));
        _toast.Place(_hwnd, new Native.RECT { Left = box.Left, Top = box.Top, Right = box.Right, Bottom = box.Bottom }, ZPlace);
        if (_toast.IsTopmost) _topWatch.Start();
    }

    /// F6 into the toast (when one is shown): keyboard focus on its first button.
    bool FocusToast()
    {
        if (!_toast.IsVisible) return false;
        _toastByKeys = true;
        _toast.Activate();
        Dispatcher.BeginInvoke(() => ToastBar.FocusFirst(), DispatcherPriority.Loaded);
        return true;
    }
}
