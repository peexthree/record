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

    private AspectRatioPreset _preset = AspectRatioPreset.Free;
    private Rect _selectionDip;
    private bool _isDrawing;
    private bool _isDraggingBox;
    private System.Windows.Point _startPoint;
    private System.Windows.Point _dragOffset;

    public CaptureRegion? SelectedRegion { get; private set; }

    public RegionSelectorWindow(CaptureRegion initialRegion, bool moveOnlyMode = false)
    {
        InitializeComponent();
        _moveOnlyMode = moveOnlyMode;
        _virtualBounds = DpiHelper.GetVirtualScreenBounds();

        Loaded += OnLoaded;
        KeyDown += OnKeyDown;
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;

        if (_moveOnlyMode)
        {
            BtnFree.Visibility = Visibility.Collapsed;
            Btn16x9.Visibility = Visibility.Collapsed;
            Btn9x16.Visibility = Visibility.Collapsed;
            Btn1x1.Visibility = Visibility.Collapsed;
            Btn4x3.Visibility = Visibility.Collapsed;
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
                Math.Clamp(x, 0, Width - 16),
                Math.Clamp(y, 0, Height - 16),
                Math.Clamp(w, 16, Width - x),
                Math.Clamp(h, 16, Height - y));

            UpdateVisuals();
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDrawing || _isDraggingBox)
        {
            _isDrawing = false;
            _isDraggingBox = false;
            ReleaseMouseCapture();
        }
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
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Confirm();
        }
        else if (e.Key == Key.Escape)
        {
            SelectedRegion = null;
            DialogResult = false;
            Close();
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => Confirm();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        SelectedRegion = null;
        DialogResult = false;
        Close();
    }

    private void Confirm()
    {
        int pxX = _virtualBounds.X + (int)Math.Round(_selectionDip.X * _dpiScale);
        int pxY = _virtualBounds.Y + (int)Math.Round(_selectionDip.Y * _dpiScale);
        int pxW = (int)Math.Round(_selectionDip.Width * _dpiScale);
        int pxH = (int)Math.Round(_selectionDip.Height * _dpiScale);

        SelectedRegion = new CaptureRegion(pxX, pxY, pxW, pxH).NormalizeEven();
        DialogResult = true;
        Close();
    }
}
