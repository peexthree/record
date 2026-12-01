using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.UI.Overlays;

public partial class AnnotationOverlayWindow : Window
{
    public enum DrawTool { Pencil, Arrow, Rect, Marker, Text, Blur, Eraser }

    public event Action? DrawingModeExited;

    private DrawTool _currentTool = DrawTool.Pencil;
    private bool _isDrawing;
    private System.Windows.Point _startPt;
    private Polyline? _activePolyline;
    private UIElement? _activeShape;
    private nint _hwnd;

    public AnnotationOverlayWindow(bool autoFadeDefault)
    {
        InitializeComponent();
        ChkAutoFade.IsChecked = autoFadeDefault;

        Loaded += (_, _) =>
        {
            var bounds = DpiHelper.GetVirtualScreenBounds();
            double dpi = DpiHelper.GetDpiScaleForWindow(this);
            Left = bounds.X / dpi;
            Top = bounds.Y / dpi;
            Width = bounds.Width / dpi;
            Height = bounds.Height / dpi;
        };

        DrawCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        DrawCanvas.MouseMove += OnCanvasMouseMove;
        DrawCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
    }

    public void SetInteractive(bool interactive)
    {
        if (_hwnd == nint.Zero) return;

        int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        if (interactive)
        {
            NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle & ~NativeMethods.WS_EX_TRANSPARENT);
            DrawToolbar.Visibility = Visibility.Visible;
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(2, 0, 0, 0));
            Activate();
        }
        else
        {
            NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TRANSPARENT);
            DrawToolbar.Visibility = Visibility.Collapsed;
            Background = System.Windows.Media.Brushes.Transparent;
        }
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && Enum.TryParse<DrawTool>(btn.Tag?.ToString(), out var tool))
        {
            _currentTool = tool;
            DrawCanvas.Cursor = tool == DrawTool.Text ? System.Windows.Input.Cursors.IBeam : System.Windows.Input.Cursors.Pen;
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e) => DrawCanvas.Children.Clear();

    private void OnFinishDrawClick(object sender, RoutedEventArgs e)
    {
        SetInteractive(false);
        DrawingModeExited?.Invoke();
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DrawToolbar.IsMouseOver) return;

        _startPt = e.GetPosition(DrawCanvas);

        if (_currentTool == DrawTool.Eraser)
        {
            var hit = VisualTreeHelper.HitTest(DrawCanvas, _startPt);
            if (hit?.VisualHit is UIElement el && el != DrawCanvas)
            {
                DrawCanvas.Children.Remove(el);
            }
            return;
        }

        if (_currentTool == DrawTool.Text)
        {
            var tb = new System.Windows.Controls.TextBox
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 15, 23, 42)),
                Foreground = System.Windows.Media.Brushes.Yellow,
                BorderBrush = System.Windows.Media.Brushes.DeepSkyBlue,
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(6, 3, 6, 3),
                MinWidth = 80
            };
            Canvas.SetLeft(tb, _startPt.X);
            Canvas.SetTop(tb, _startPt.Y);
            DrawCanvas.Children.Add(tb);
            tb.Focus();
            tb.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    tb.IsReadOnly = true;
                    tb.BorderThickness = new Thickness(0);
                    Keyboard.ClearFocus();
                    ScheduleAutoFadeIfEnabled(tb);
                }
            };
            return;
        }

        _isDrawing = true;
        DrawCanvas.CaptureMouse();

        if (_currentTool is DrawTool.Pencil or DrawTool.Marker)
        {
            _activePolyline = new Polyline
            {
                Stroke = _currentTool == DrawTool.Marker
                    ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(130, 250, 204, 21))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)),
                StrokeThickness = _currentTool == DrawTool.Marker ? 18 : 3.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            _activePolyline.Points.Add(_startPt);
            DrawCanvas.Children.Add(_activePolyline);
            _activeShape = _activePolyline;
        }
        else if (_currentTool == DrawTool.Rect)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
                StrokeThickness = 3,
                RadiusX = 4,
                RadiusY = 4
            };
            Canvas.SetLeft(rect, _startPt.X);
            Canvas.SetTop(rect, _startPt.Y);
            DrawCanvas.Children.Add(rect);
            _activeShape = rect;
        }
        else if (_currentTool == DrawTool.Blur)
        {
            // Privacy Blur block: frosted/pixelated opaque shield hiding sensitive data
            var blurBox = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(245, 30, 41, 59)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Effect = new BlurEffect { Radius = 12 }
            };
            Canvas.SetLeft(blurBox, _startPt.X);
            Canvas.SetTop(blurBox, _startPt.Y);
            DrawCanvas.Children.Add(blurBox);
            _activeShape = blurBox;
        }
        else if (_currentTool == DrawTool.Arrow)
        {
            var line = new Line
            {
                X1 = _startPt.X,
                Y1 = _startPt.Y,
                X2 = _startPt.X,
                Y2 = _startPt.Y,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 63, 94)),
                StrokeThickness = 4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Triangle
            };
            DrawCanvas.Children.Add(line);
            _activeShape = line;
        }
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDrawing) return;
        var pt = e.GetPosition(DrawCanvas);

        if (_currentTool is DrawTool.Pencil or DrawTool.Marker && _activePolyline != null)
        {
            _activePolyline.Points.Add(pt);
        }
        else if (_currentTool == DrawTool.Arrow && _activeShape is Line line)
        {
            line.X2 = pt.X;
            line.Y2 = pt.Y;
        }
        else if (_activeShape is FrameworkElement fe)
        {
            double x = Math.Min(_startPt.X, pt.X);
            double y = Math.Min(_startPt.Y, pt.Y);
            fe.Width = Math.Max(4, Math.Abs(pt.X - _startPt.X));
            fe.Height = Math.Max(4, Math.Abs(pt.Y - _startPt.Y));
            Canvas.SetLeft(fe, x);
            Canvas.SetTop(fe, y);
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing) return;
        _isDrawing = false;
        DrawCanvas.ReleaseMouseCapture();

        if (_currentTool == DrawTool.Arrow && _activeShape is Line line)
        {
            // Add arrowhead
            var head = CreateArrowHead(new System.Windows.Point(line.X1, line.Y1), new System.Windows.Point(line.X2, line.Y2));
            DrawCanvas.Children.Add(head);
            ScheduleAutoFadeIfEnabled(head);
        }

        if (_currentTool == DrawTool.Blur && _activeShape is Border blurBox && blurBox.Width >= 8 && blurBox.Height >= 8)
        {
            ApplyRealPixelateBlur(blurBox);
        }
        else if (_activeShape != null && _currentTool != DrawTool.Blur)
        {
            ScheduleAutoFadeIfEnabled(_activeShape);
        }

        _activePolyline = null;
        _activeShape = null;
    }

    private void ApplyRealPixelateBlur(Border blurBox)
    {
        try
        {
            var topLeft = blurBox.PointToScreen(new System.Windows.Point(0, 0));
            var bottomRight = blurBox.PointToScreen(new System.Windows.Point(blurBox.Width, blurBox.Height));
            int px = (int)Math.Round(topLeft.X);
            int py = (int)Math.Round(topLeft.Y);
            int pw = Math.Max(4, (int)Math.Round(bottomRight.X - topLeft.X));
            int ph = Math.Max(4, (int)Math.Round(bottomRight.Y - topLeft.Y));

            blurBox.Visibility = Visibility.Hidden;
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);

            using var bmp = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(px, py, 0, 0, new System.Drawing.Size(pw, ph));
            }

            // Downscale then upscale with NearestNeighbor for crisp privacy pixelation
            int smallW = Math.Max(2, pw / 14);
            int smallH = Math.Max(2, ph / 14);
            using var small = new System.Drawing.Bitmap(smallW, smallH);
            using (var gSmall = System.Drawing.Graphics.FromImage(small))
            {
                gSmall.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                gSmall.DrawImage(bmp, 0, 0, smallW, smallH);
            }

            using var pixelated = new System.Drawing.Bitmap(pw, ph);
            using (var gPix = System.Drawing.Graphics.FromImage(pixelated))
            {
                gPix.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                gPix.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                gPix.DrawImage(small, 0, 0, pw, ph);
            }

            using var ms = new System.IO.MemoryStream();
            pixelated.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;

            var imgSource = new System.Windows.Media.Imaging.BitmapImage();
            imgSource.BeginInit();
            imgSource.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            imgSource.StreamSource = ms;
            imgSource.EndInit();
            imgSource.Freeze();

            blurBox.Background = new ImageBrush(imgSource) { Stretch = Stretch.Fill };
            blurBox.Effect = null;
            blurBox.Visibility = Visibility.Visible;
        }
        catch
        {
            blurBox.Visibility = Visibility.Visible;
        }
    }

    private static Polygon CreateArrowHead(System.Windows.Point p1, System.Windows.Point p2)
    {
        double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
        double len = 14;
        double spread = 0.45;

        var p3 = new System.Windows.Point(p2.X - len * Math.Cos(angle - spread), p2.Y - len * Math.Sin(angle - spread));
        var p4 = new System.Windows.Point(p2.X - len * Math.Cos(angle + spread), p2.Y - len * Math.Sin(angle + spread));

        return new Polygon
        {
            Points = new PointCollection { p2, p3, p4 },
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 63, 94))
        };
    }

    private void ScheduleAutoFadeIfEnabled(UIElement element)
    {
        if (ChkAutoFade.IsChecked != true) return;

        var anim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(500))
        {
            BeginTime = TimeSpan.FromSeconds(3)
        };
        anim.Completed += (_, _) => DrawCanvas.Children.Remove(element);
        element.BeginAnimation(OpacityProperty, anim);
    }
}
