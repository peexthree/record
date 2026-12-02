using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.UI;

public partial class RegionSelectorWindow : Window
{
    private readonly CaptureRegion _virtualBounds;
    private readonly bool _moveOnlyMode;
    private double _dpiScale = 1.0;

    private enum ResizeHandle
    {
        None,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    private const double MinSelectionDip = 16.0;
    private const double EdgeHitMarginDip = 8.0;
    private const double CornerHitMarginDip = 12.0;

    private AspectRatioPreset _preset = AspectRatioPreset.Free;
    private Rect _selectionDip;
    private bool _isDrawing;
    private bool _isDraggingBox;
    private ResizeHandle _activeHandle = ResizeHandle.None;
    private Rect _resizeStartRect;
    private System.Windows.Point _startPoint;
    private System.Windows.Point _dragOffset;

    public enum RegionSelectionAction
    {
        Cancel,
        Confirm,
        StartRecording,
        TakeScreenshot
    }

    public CaptureRegion? SelectedRegion { get; private set; }
    public RegionSelectionAction ResultAction { get; private set; } = RegionSelectionAction.Cancel;

    public RegionSelectorWindow(CaptureRegion initialRegion, bool moveOnlyMode = false)
    {
        InitializeComponent();
        _moveOnlyMode = moveOnlyMode;
        _virtualBounds = DpiHelper.GetVirtualScreenBounds();

        Loaded += OnLoaded;
        ToolbarPanel.SizeChanged += (_, _) => PositionToolbar();
        KeyDown += OnKeyDown;
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;

        if (_moveOnlyMode)
        {
            LblAspect.Visibility = Visibility.Collapsed;
            BtnFree.Visibility = Visibility.Collapsed;
            Btn16x9.Visibility = Visibility.Collapsed;
            Btn9x16.Visibility = Visibility.Collapsed;
            Btn1x1.Visibility = Visibility.Collapsed;
            Btn4x3.Visibility = Visibility.Collapsed;
            ToolbarDivider.Visibility = Visibility.Collapsed;
            BtnStartRecord.Visibility = Visibility.Collapsed;
            BtnRegionScreenshot.Visibility = Visibility.Collapsed;
            ResizeHandles.Visibility = Visibility.Collapsed;
        }

        // Convert physical pixel initialRegion to DIP after Loaded
        SelectedRegion = initialRegion;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _dpiScale = DpiHelper.GetDpiScaleForWindow(this);

        Left = _virtualBounds.X / _dpiScale;
        Top = _virtualBounds.Y / _dpiScale;
        Width = _virtualBounds.Width / _dpiScale;
        Height = _virtualBounds.Height / _dpiScale;

        var init = SelectedRegion ?? new CaptureRegion(100, 100, 1280, 720);
        double x = (init.X - _virtualBounds.X) / _dpiScale;
        double y = (init.Y - _virtualBounds.Y) / _dpiScale;
        double w = init.Width / _dpiScale;
        double h = init.Height / _dpiScale;

        _selectionDip = new Rect(
            Math.Clamp(x, 0, Math.Max(0, Width - 50)),
            Math.Clamp(y, 0, Math.Max(0, Height - 50)),
            Math.Clamp(w, 32, Width),
            Math.Clamp(h, 32, Height));

        UpdateVisuals();
        Focus();
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && Enum.TryParse<AspectRatioPreset>(btn.Tag?.ToString(), out var preset))
        {
            _preset = preset;
            if (_preset != AspectRatioPreset.Free)
            {
                double ratio = GetAspectRatio(_preset);
                double w = _selectionDip.Width;
                double h = w / ratio;
                if (_selectionDip.Y + h > Height)
                {
                    h = Height - _selectionDip.Y;
                    w = h * ratio;
                }
                _selectionDip = new Rect(_selectionDip.X, _selectionDip.Y, Math.Max(32, w), Math.Max(32, h));
                UpdateVisuals();
            }
        }
    }

    private static double GetAspectRatio(AspectRatioPreset preset) => preset switch
    {
        AspectRatioPreset.Ratio16x9 => 16.0 / 9.0,
        AspectRatioPreset.Ratio9x16 => 9.0 / 16.0,
        AspectRatioPreset.Ratio1x1 => 1.0,
        AspectRatioPreset.Ratio4x3 => 4.0 / 3.0,
        _ => 0.0
    };

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ToolbarPanel.IsMouseOver) return;

        var pos = e.GetPosition(RootGrid);

        if (!_moveOnlyMode)
        {
            var handle = HitTestHandle(pos);
            if (handle != ResizeHandle.None)
            {
                _activeHandle = handle;
                _resizeStartRect = _selectionDip;
                _startPoint = pos;
                CaptureMouse();
                return;
            }
        }

        if (_selectionDip.Contains(pos))
        {
            _isDraggingBox = true;
            _dragOffset = new System.Windows.Point(pos.X - _selectionDip.X, pos.Y - _selectionDip.Y);
            CaptureMouse();
        }
        else if (!_moveOnlyMode)
        {
            _isDrawing = true;
            _startPoint = pos;
            _selectionDip = new Rect(pos.X, pos.Y, 1, 1);
            CaptureMouse();
            UpdateVisuals();
        }
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(RootGrid);

        if (_activeHandle != ResizeHandle.None)
        {
            ResizeSelection(pos);
            UpdateVisuals();
            return;
        }

        if (_isDraggingBox)
        {
            double nx = Math.Clamp(pos.X - _dragOffset.X, 0, Math.Max(0, Width - _selectionDip.Width));
            double ny = Math.Clamp(pos.Y - _dragOffset.Y, 0, Math.Max(0, Height - _selectionDip.Height));
            _selectionDip = new Rect(nx, ny, _selectionDip.Width, _selectionDip.Height);
            UpdateVisuals();
        }
        else if (_isDrawing)
        {
            double x = Math.Min(_startPoint.X, pos.X);
            double y = Math.Min(_startPoint.Y, pos.Y);
            double w = Math.Abs(pos.X - _startPoint.X);
            double h = Math.Abs(pos.Y - _startPoint.Y);

            if (_preset != AspectRatioPreset.Free)
            {
                double ratio = GetAspectRatio(_preset);
                h = w / ratio;
                if (pos.Y < _startPoint.Y)
                    y = _startPoint.Y - h;
            }

            _selectionDip = new Rect(
                Math.Clamp(x, 0, Width - MinSelectionDip),
                Math.Clamp(y, 0, Height - MinSelectionDip),
                Math.Clamp(w, MinSelectionDip, Width - Math.Clamp(x, 0, Width - MinSelectionDip)),
                Math.Clamp(h, MinSelectionDip, Height - Math.Clamp(y, 0, Height - MinSelectionDip)));

            UpdateVisuals();
        }
        else
        {
            UpdateCursor(pos);
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDrawing || _isDraggingBox || _activeHandle != ResizeHandle.None)
        {
            _isDrawing = false;
            _isDraggingBox = false;
            _activeHandle = ResizeHandle.None;
            ReleaseMouseCapture();
            UpdateCursor(e.GetPosition(RootGrid));
        }
    }

    private ResizeHandle HitTestHandle(System.Windows.Point pos)
    {
        if (_moveOnlyMode || _selectionDip.Width <= 0 || _selectionDip.Height <= 0)
            return ResizeHandle.None;

        double left = _selectionDip.Left;
        double right = _selectionDip.Right;
        double top = _selectionDip.Top;
        double bottom = _selectionDip.Bottom;

        if (pos.X < left - CornerHitMarginDip || pos.X > right + CornerHitMarginDip ||
            pos.Y < top - CornerHitMarginDip || pos.Y > bottom + CornerHitMarginDip)
        {
            return ResizeHandle.None;
        }

        // Corners take priority so they remain easy to grab even on small selections
        bool cornerLeft = Math.Abs(pos.X - left) <= CornerHitMarginDip;
        bool cornerRight = Math.Abs(pos.X - right) <= CornerHitMarginDip;
        bool cornerTop = Math.Abs(pos.Y - top) <= CornerHitMarginDip;
        bool cornerBottom = Math.Abs(pos.Y - bottom) <= CornerHitMarginDip;

        if (cornerLeft && cornerTop) return ResizeHandle.TopLeft;
        if (cornerRight && cornerTop) return ResizeHandle.TopRight;
        if (cornerLeft && cornerBottom) return ResizeHandle.BottomLeft;
        if (cornerRight && cornerBottom) return ResizeHandle.BottomRight;

        // Edges
        bool nearLeft = Math.Abs(pos.X - left) <= EdgeHitMarginDip && pos.Y >= top - EdgeHitMarginDip && pos.Y <= bottom + EdgeHitMarginDip;
        bool nearRight = Math.Abs(pos.X - right) <= EdgeHitMarginDip && pos.Y >= top - EdgeHitMarginDip && pos.Y <= bottom + EdgeHitMarginDip;
        bool nearTop = Math.Abs(pos.Y - top) <= EdgeHitMarginDip && pos.X >= left - EdgeHitMarginDip && pos.X <= right + EdgeHitMarginDip;
        bool nearBottom = Math.Abs(pos.Y - bottom) <= EdgeHitMarginDip && pos.X >= left - EdgeHitMarginDip && pos.X <= right + EdgeHitMarginDip;

        if (nearLeft) return ResizeHandle.Left;
        if (nearRight) return ResizeHandle.Right;
        if (nearTop) return ResizeHandle.Top;
        if (nearBottom) return ResizeHandle.Bottom;

        return ResizeHandle.None;
    }

    private void UpdateCursor(System.Windows.Point pos)
    {
        if (ToolbarPanel.IsMouseOver)
        {
            Cursor = System.Windows.Input.Cursors.Arrow;
            return;
        }

        var handle = HitTestHandle(pos);
        Cursor = handle switch
        {
            ResizeHandle.TopLeft or ResizeHandle.BottomRight => System.Windows.Input.Cursors.SizeNWSE,
            ResizeHandle.TopRight or ResizeHandle.BottomLeft => System.Windows.Input.Cursors.SizeNESW,
            ResizeHandle.Top or ResizeHandle.Bottom => System.Windows.Input.Cursors.SizeNS,
            ResizeHandle.Left or ResizeHandle.Right => System.Windows.Input.Cursors.SizeWE,
            _ when _selectionDip.Contains(pos) => System.Windows.Input.Cursors.SizeAll,
            _ => _moveOnlyMode ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Cross
        };
    }

    private void ResizeSelection(System.Windows.Point pos)
    {
        double dx = pos.X - _startPoint.X;
        double dy = pos.Y - _startPoint.Y;

        double left = _resizeStartRect.Left;
        double top = _resizeStartRect.Top;
        double right = _resizeStartRect.Right;
        double bottom = _resizeStartRect.Bottom;

        bool hasLeft = _activeHandle is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft;
        bool hasRight = _activeHandle is ResizeHandle.TopRight or ResizeHandle.Right or ResizeHandle.BottomRight;
        bool hasTop = _activeHandle is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight;
        bool hasBottom = _activeHandle is ResizeHandle.BottomLeft or ResizeHandle.Bottom or ResizeHandle.BottomRight;

        if (_preset == AspectRatioPreset.Free)
        {
            if (hasLeft) left = Math.Clamp(left + dx, 0, right - MinSelectionDip);
            if (hasRight) right = Math.Clamp(right + dx, left + MinSelectionDip, Width);
            if (hasTop) top = Math.Clamp(top + dy, 0, bottom - MinSelectionDip);
            if (hasBottom) bottom = Math.Clamp(bottom + dy, top + MinSelectionDip, Height);

            _selectionDip = new Rect(left, top, right - left, bottom - top);
            return;
        }

        double ratio = GetAspectRatio(_preset);
        double minW = Math.Max(MinSelectionDip, MinSelectionDip * ratio);
        double minH = Math.Max(MinSelectionDip, MinSelectionDip / ratio);

        // Edge-only resize with locked aspect ratio: expand/shrink symmetrically on the perpendicular axis
        if (_activeHandle is ResizeHandle.Top or ResizeHandle.Bottom)
        {
            double anchorY = hasTop ? bottom : top;
            double maxH = hasTop ? anchorY : Height - anchorY;
            double candH = _resizeStartRect.Height + (hasTop ? -dy : dy);
            double newH = Math.Clamp(candH, minH, Math.Min(maxH, Width / ratio));
            double newW = newH * ratio;
            double centerX = (_resizeStartRect.Left + _resizeStartRect.Right) / 2.0;
            double newLeft = Math.Clamp(centerX - newW / 2.0, 0, Math.Max(0, Width - newW));
            double newTop = hasTop ? anchorY - newH : anchorY;
            _selectionDip = new Rect(newLeft, newTop, newW, newH);
            return;
        }

        if (_activeHandle is ResizeHandle.Left or ResizeHandle.Right)
        {
            double anchorX = hasLeft ? right : left;
            double maxW = hasLeft ? anchorX : Width - anchorX;
            double candW = _resizeStartRect.Width + (hasLeft ? -dx : dx);
            double newW = Math.Clamp(candW, minW, Math.Min(maxW, Height * ratio));
            double newH = newW / ratio;
            double centerY = (_resizeStartRect.Top + _resizeStartRect.Bottom) / 2.0;
            double newTop = Math.Clamp(centerY - newH / 2.0, 0, Math.Max(0, Height - newH));
            double newLeft = hasLeft ? anchorX - newW : anchorX;
            _selectionDip = new Rect(newLeft, newTop, newW, newH);
            return;
        }

        // Corner resize with locked aspect ratio: opposite corner stays anchored
        double cAnchorX = hasLeft ? right : left;
        double cAnchorY = hasTop ? bottom : top;
        double cMaxW = hasLeft ? cAnchorX : Width - cAnchorX;
        double cMaxH = hasTop ? cAnchorY : Height - cAnchorY;
        double cMaxAllowedW = Math.Min(cMaxW, cMaxH * ratio);

        double cCandW = _resizeStartRect.Width + (hasLeft ? -dx : dx);
        double cCandH = _resizeStartRect.Height + (hasTop ? -dy : dy);
        double desiredW = (cCandW / ratio >= cCandH) ? cCandW : cCandH * ratio;

        double finalW = Math.Clamp(desiredW, minW, Math.Max(minW, cMaxAllowedW));
        double finalH = finalW / ratio;
        double finalLeft = hasLeft ? cAnchorX - finalW : cAnchorX;
        double finalTop = hasTop ? cAnchorY - finalH : cAnchorY;

        _selectionDip = new Rect(finalLeft, finalTop, finalW, finalH);
    }

    private void UpdateVisuals()
    {
        SelectionBox.Margin = new Thickness(_selectionDip.X, _selectionDip.Y, 0, 0);
        SelectionBox.Width = _selectionDip.Width;
        SelectionBox.Height = _selectionDip.Height;

        int pxW = Math.Max(16, ((int)Math.Round(_selectionDip.Width * _dpiScale)) & ~1);
        int pxH = Math.Max(16, ((int)Math.Round(_selectionDip.Height * _dpiScale)) & ~1);
        SizeBadgeText.Text = $"{pxW} × {pxH} px";

        var full = new RectangleGeometry(new Rect(0, 0, Width, Height));
        var hole = new RectangleGeometry(_selectionDip);
        DimOverlay.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);

        PositionToolbar();
    }

    private void PositionToolbar()
    {
        if (Width <= 0 || Height <= 0) return;

        double tbW = ToolbarPanel.ActualWidth > 0 ? ToolbarPanel.ActualWidth : 680;
        double tbH = ToolbarPanel.ActualHeight > 0 ? ToolbarPanel.ActualHeight : 42;
        const double gap = 10;
        const double margin = 8;

        double left = _selectionDip.Left + (_selectionDip.Width - tbW) / 2.0;
        left = Math.Clamp(left, margin, Math.Max(margin, Width - tbW - margin));

        double top = _selectionDip.Bottom + gap;
        if (top + tbH + margin > Height)
        {
            double above = _selectionDip.Top - tbH - gap;
            top = above >= margin ? above : Math.Max(margin, Height - tbH - margin);
        }

        ToolbarPanel.Margin = new Thickness(left, top, 0, 0);
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FinalizeSelection(RegionSelectionAction.Confirm);
        }
        else if (e.Key == Key.Space && !_moveOnlyMode)
        {
            e.Handled = true;
            FinalizeSelection(RegionSelectionAction.StartRecording);
        }
        else if (e.Key == Key.Escape)
        {
            SelectedRegion = null;
            ResultAction = RegionSelectionAction.Cancel;
            DialogResult = false;
            Close();
        }
    }

    private void OnStartRecordingClick(object sender, RoutedEventArgs e) =>
        FinalizeSelection(RegionSelectionAction.StartRecording);

    private void OnScreenshotClick(object sender, RoutedEventArgs e) =>
        FinalizeSelection(RegionSelectionAction.TakeScreenshot);

    private void OnConfirmClick(object sender, RoutedEventArgs e) =>
        FinalizeSelection(RegionSelectionAction.Confirm);

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        SelectedRegion = null;
        ResultAction = RegionSelectionAction.Cancel;
        DialogResult = false;
        Close();
    }

    private void FinalizeSelection(RegionSelectionAction action)
    {
        int pxX = _virtualBounds.X + (int)Math.Round(_selectionDip.X * _dpiScale);
        int pxY = _virtualBounds.Y + (int)Math.Round(_selectionDip.Y * _dpiScale);
        int pxW = (int)Math.Round(_selectionDip.Width * _dpiScale);
        int pxH = (int)Math.Round(_selectionDip.Height * _dpiScale);

        SelectedRegion = new CaptureRegion(pxX, pxY, pxW, pxH).NormalizeEven();
        ResultAction = action;
        DialogResult = true;
        Close();
    }
}
