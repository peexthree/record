using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services;
using WpfPoint = System.Windows.Point;
using WpfCursors = System.Windows.Input.Cursors;

namespace ScreenFlow.App.UI.Overlays;

public partial class RecordingBorderOverlay : Window
{
    public event Action<CaptureRegion>? RegionChanged;

    private enum DragMode
    {
        None,
        Move,
        Left,
        Right,
        Top,
        Bottom,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }

    private const int BorderPadDip = 6;
    private const double EdgeHitDip = 10;
    private const double CornerHitDip = 16;
    private const int MinSizePx = 64;

    private CaptureRegion _region;
    private readonly CaptureRegion _virtualBounds;
    private DragMode _dragMode = DragMode.None;
    private WpfPoint _dragStartScreen;
    private CaptureRegion _dragStartRegion;
    private nint _hwnd;

    public RecordingBorderOverlay(CaptureRegion region)
    {
        InitializeComponent();
        _region = region.NormalizeEven();
        _dragStartRegion = _region;
        _virtualBounds = DpiHelper.GetVirtualScreenBounds();

        Loaded += (_, _) => UpdateBounds(_region);
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TOOLWINDOW);
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void UpdateBounds(CaptureRegion region)
    {
        _region = region.NormalizeEven();
        if (_dragMode == DragMode.None)
        {
            _dragStartRegion = _region;
        }

        double dpi = DpiHelper.GetDpiScaleForWindow(this);
        if (_hwnd != nint.Zero)
        {
            int padPx = (int)Math.Round(BorderPadDip * dpi);
            NativeMethods.SetWindowPos(
                _hwnd,
                nint.Zero,
                _region.X - padPx,
                _region.Y - padPx,
                _region.Width + padPx * 2,
                _region.Height + padPx * 2,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            Left = (_region.X / dpi) - BorderPadDip;
            Top = (_region.Y / dpi) - BorderPadDip;
            Width = (_region.Width / dpi) + BorderPadDip * 2;
            Height = (_region.Height / dpi) + BorderPadDip * 2;
        }
        SizeBadgeText.Text = $"✥ {_region.Width}×{_region.Height}";
    }

    private DragMode HitTest(WpfPoint pos)
    {
        if (DragPill.IsMouseOver) return DragMode.Move;

        bool left = pos.X <= CornerHitDip;
        bool right = pos.X >= ActualWidth - CornerHitDip;
        bool top = pos.Y <= CornerHitDip;
        bool bottom = pos.Y >= ActualHeight - CornerHitDip;

        if (left && top) return DragMode.TopLeft;
        if (right && top) return DragMode.TopRight;
        if (left && bottom) return DragMode.BottomLeft;
        if (right && bottom) return DragMode.BottomRight;

        if (pos.X <= EdgeHitDip) return DragMode.Left;
        if (pos.X >= ActualWidth - EdgeHitDip) return DragMode.Right;
        if (pos.Y <= EdgeHitDip) return DragMode.Top;
        if (pos.Y >= ActualHeight - EdgeHitDip) return DragMode.Bottom;

        return DragMode.None;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(this);
        _dragMode = HitTest(pos);
        if (_dragMode == DragMode.None) return;

        _dragStartScreen = PointToScreen(pos);
        _dragStartRegion = _region;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragMode == DragMode.None)
        {
            var mode = HitTest(e.GetPosition(this));
            Cursor = mode switch
            {
                DragMode.Move => WpfCursors.SizeAll,
                DragMode.TopLeft or DragMode.BottomRight => WpfCursors.SizeNWSE,
                DragMode.TopRight or DragMode.BottomLeft => WpfCursors.SizeNESW,
                DragMode.Left or DragMode.Right => WpfCursors.SizeWE,
                DragMode.Top or DragMode.Bottom => WpfCursors.SizeNS,
                _ => WpfCursors.Arrow
            };
            return;
        }

        var curScreen = PointToScreen(e.GetPosition(this));
        int dx = (int)Math.Round(curScreen.X - _dragStartScreen.X);
        int dy = (int)Math.Round(curScreen.Y - _dragStartScreen.Y);

        int x = _dragStartRegion.X;
        int y = _dragStartRegion.Y;
        int w = _dragStartRegion.Width;
        int h = _dragStartRegion.Height;

        if (_dragMode == DragMode.Move)
        {
            x = Math.Clamp(x + dx, _virtualBounds.X, _virtualBounds.X + _virtualBounds.Width - w);
            y = Math.Clamp(y + dy, _virtualBounds.Y, _virtualBounds.Y + _virtualBounds.Height - h);
        }
        else
        {
            int right = x + w;
            int bottom = y + h;

            if (_dragMode is DragMode.Left or DragMode.TopLeft or DragMode.BottomLeft)
            {
                int newX = Math.Clamp(x + dx, _virtualBounds.X, right - MinSizePx);
                int evenW = Math.Max(MinSizePx, (right - newX) & ~1);
                x = right - evenW;
                w = evenW;
            }
            if (_dragMode is DragMode.Right or DragMode.TopRight or DragMode.BottomRight)
            {
                int newRight = Math.Clamp(right + dx, x + MinSizePx, _virtualBounds.X + _virtualBounds.Width);
                w = Math.Max(MinSizePx, (newRight - x) & ~1);
            }
            if (_dragMode is DragMode.Top or DragMode.TopLeft or DragMode.TopRight)
            {
                int newY = Math.Clamp(y + dy, _virtualBounds.Y, bottom - MinSizePx);
                int evenH = Math.Max(MinSizePx, (bottom - newY) & ~1);
                y = bottom - evenH;
                h = evenH;
            }
            if (_dragMode is DragMode.Bottom or DragMode.BottomLeft or DragMode.BottomRight)
            {
                int newBottom = Math.Clamp(bottom + dy, y + MinSizePx, _virtualBounds.Y + _virtualBounds.Height);
                h = Math.Max(MinSizePx, (newBottom - y) & ~1);
            }
        }

        var updated = new CaptureRegion(x, y, w, h).NormalizeEven();
        if (updated != _region)
        {
            UpdateBounds(updated);
            RegionChanged?.Invoke(updated);
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;
        _dragMode = DragMode.None;
        _dragStartRegion = _region;
        ReleaseMouseCapture();
    }
}
