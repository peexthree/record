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
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfPoint = System.Windows.Point;
using WpfBrushes = System.Windows.Media.Brushes;

namespace ScreenFlow.App.UI.Overlays;

public partial class AnnotationOverlayWindow : Window
{
    public enum DrawTool { Pointer, Pencil, Marker, Line, Arrow, Rect, Ellipse, Text, Number, Blur, Eraser }

    public event Action? DrawingModeExited;

    private DrawTool _currentTool = DrawTool.Pencil;
    private WpfColor _currentColor = WpfColor.FromRgb(239, 68, 68);
    private double _currentThickness = 4.0;
    private int _stepCounter = 1;
    private readonly Stack<List<UIElement>> _undoStack = new();

    private bool _isDrawing;
    private WpfPoint _startPt;
    private Polyline? _activePolyline;
    private UIElement? _activeShape;
    private nint _hwnd;

    // Dock dragging state
    private bool _isDraggingToolbar;
    private WpfPoint _toolbarDragStart;
    private double _toolbarStartX;
    private double _toolbarStartY;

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

            UpdateToolHighlights();
            UpdateThicknessHighlights();
        };

        DrawCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        DrawCanvas.MouseMove += OnCanvasMouseMove;
        DrawCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
        KeyDown += OnKeyDown;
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
            ApplyPointerPassThrough();
            Activate();
        }
        else
        {
            NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TRANSPARENT);
            DrawToolbar.Visibility = Visibility.Collapsed;
            Background = WpfBrushes.Transparent;
        }
    }

    private void ApplyPointerPassThrough()
    {
        bool isPointer = _currentTool == DrawTool.Pointer;
        DrawCanvas.IsHitTestVisible = !isPointer;
        Background = isPointer
            ? WpfBrushes.Transparent
            : new SolidColorBrush(WpfColor.FromArgb(2, 0, 0, 0));

        DrawCanvas.Cursor = _currentTool switch
        {
            DrawTool.Pointer => System.Windows.Input.Cursors.Arrow,
            DrawTool.Text => System.Windows.Input.Cursors.IBeam,
            DrawTool.Number or DrawTool.Eraser => System.Windows.Input.Cursors.Hand,
            _ => System.Windows.Input.Cursors.Pen
        };
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && Enum.TryParse<DrawTool>(btn.Tag?.ToString(), out var tool))
        {
            _currentTool = tool;
            ApplyPointerPassThrough();
            UpdateToolHighlights();
        }
    }

    private void OnThicknessClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && double.TryParse(btn.Tag?.ToString(), out double thickness))
        {
            _currentThickness = thickness;
            UpdateThicknessHighlights();
        }
    }

    private void OnColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            try
            {
                _currentColor = (WpfColor)WpfColorConverter.ConvertFromString(hex);
                foreach (var child in ColorGrid.Children.OfType<System.Windows.Controls.Button>())
                {
                    bool active = ReferenceEquals(child, btn);
                    child.BorderBrush = active
                        ? WpfBrushes.White
                        : new SolidColorBrush(WpfColor.FromRgb(51, 65, 85));
                    child.BorderThickness = new Thickness(active ? 1.8 : 1);
                }
            }
            catch { }
        }
    }

    private void UpdateToolHighlights()
    {
        foreach (var child in ToolsGrid.Children.OfType<System.Windows.Controls.Button>())
        {
            if (child.Tag is not string tag) continue;
            bool active = tag == _currentTool.ToString();
            if (tag == "Blur")
            {
                child.Background = new SolidColorBrush(active ? WpfColor.FromRgb(37, 99, 235) : WpfColor.FromRgb(30, 58, 138));
                child.BorderBrush = new SolidColorBrush(active ? WpfColor.FromRgb(96, 165, 250) : WpfColor.FromRgb(51, 65, 85));
            }
            else
            {
                child.Background = new SolidColorBrush(active ? WpfColor.FromRgb(30, 64, 175) : WpfColor.FromRgb(30, 41, 59));
                child.BorderBrush = new SolidColorBrush(active ? WpfColor.FromRgb(56, 189, 248) : WpfColor.FromRgb(51, 65, 85));
            }
        }
    }

    private void UpdateThicknessHighlights()
    {
        foreach (var child in ThicknessGrid.Children.OfType<System.Windows.Controls.Button>())
        {
            if (child.Tag is not string tag || !double.TryParse(tag, out double t)) continue;
            bool active = Math.Abs(t - _currentThickness) < 0.1;
            child.Background = new SolidColorBrush(active ? WpfColor.FromRgb(30, 64, 175) : WpfColor.FromRgb(30, 41, 59));
            child.BorderBrush = new SolidColorBrush(active ? WpfColor.FromRgb(56, 189, 248) : WpfColor.FromRgb(51, 65, 85));
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => UndoLast();

    private void UndoLast()
    {
        while (_undoStack.Count > 0)
        {
            var group = _undoStack.Pop();
            bool removedAny = false;
            foreach (var el in group)
            {
                if (DrawCanvas.Children.Contains(el))
                {
                    DrawCanvas.Children.Remove(el);
                    removedAny = true;
                }
            }
            if (removedAny) break;
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        DrawCanvas.Children.Clear();
        _undoStack.Clear();
        _stepCounter = 1;
    }

    private void OnFinishDrawClick(object sender, RoutedEventArgs e)
    {
        SetInteractive(false);
        DrawingModeExited?.Invoke();
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            UndoLast();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OnFinishDrawClick(this, new RoutedEventArgs());
        }
    }

    #region Dock Dragging

    private void OnToolbarDragStart(object sender, MouseButtonEventArgs e)
    {
        _isDraggingToolbar = true;
        _toolbarDragStart = e.GetPosition(this);
        _toolbarStartX = ToolbarTranslate.X;
        _toolbarStartY = ToolbarTranslate.Y;
        ToolbarDragHandle.CaptureMouse();
        e.Handled = true;
    }

    private void OnToolbarDragMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingToolbar) return;
        var cur = e.GetPosition(this);
        ToolbarTranslate.X = _toolbarStartX + (cur.X - _toolbarDragStart.X);
        ToolbarTranslate.Y = _toolbarStartY + (cur.Y - _toolbarDragStart.Y);
    }

    private void OnToolbarDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingToolbar) return;
        _isDraggingToolbar = false;
        ToolbarDragHandle.ReleaseMouseCapture();
    }

    #endregion

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DrawToolbar.IsMouseOver || _currentTool == DrawTool.Pointer) return;

        _startPt = e.GetPosition(DrawCanvas);

        if (_currentTool == DrawTool.Eraser)
        {
            var hit = VisualTreeHelper.HitTest(DrawCanvas, _startPt);
            if (hit?.VisualHit is DependencyObject dep)
            {
                UIElement? rootChild = FindCanvasChild(dep);
                if (rootChild != null)
                {
                    DrawCanvas.Children.Remove(rootChild);
                }
            }
            return;
        }

        if (_currentTool == DrawTool.Number)
        {
            var badge = CreateNumberBadge(_stepCounter++, _currentColor);
            Canvas.SetLeft(badge, _startPt.X - 15);
            Canvas.SetTop(badge, _startPt.Y - 15);
            DrawCanvas.Children.Add(badge);
            _undoStack.Push(new List<UIElement> { badge });
            ScheduleAutoFadeIfEnabled(badge);
            return;
        }

        if (_currentTool == DrawTool.Text)
        {
            var tb = new System.Windows.Controls.TextBox
            {
                Background = new SolidColorBrush(WpfColor.FromArgb(215, 15, 23, 42)),
                Foreground = new SolidColorBrush(_currentColor),
                BorderBrush = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248)),
                FontSize = Math.Max(14, _currentThickness * 3 + 6),
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(6, 3, 6, 3),
                MinWidth = 80
            };
            Canvas.SetLeft(tb, _startPt.X);
            Canvas.SetTop(tb, _startPt.Y);
            DrawCanvas.Children.Add(tb);
            _undoStack.Push(new List<UIElement> { tb });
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
            var strokeColor = _currentTool == DrawTool.Marker
                ? WpfColor.FromArgb(120, _currentColor.R, _currentColor.G, _currentColor.B)
                : _currentColor;

            _activePolyline = new Polyline
            {
                Stroke = new SolidColorBrush(strokeColor),
                StrokeThickness = _currentTool == DrawTool.Marker ? _currentThickness * 3.5 : _currentThickness,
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
                Stroke = new SolidColorBrush(_currentColor),
                StrokeThickness = _currentThickness,
                RadiusX = 4,
                RadiusY = 4
            };
            Canvas.SetLeft(rect, _startPt.X);
            Canvas.SetTop(rect, _startPt.Y);
            DrawCanvas.Children.Add(rect);
            _activeShape = rect;
        }
        else if (_currentTool == DrawTool.Ellipse)
        {
            var ellipse = new Ellipse
            {
                Stroke = new SolidColorBrush(_currentColor),
                StrokeThickness = _currentThickness
            };
            Canvas.SetLeft(ellipse, _startPt.X);
            Canvas.SetTop(ellipse, _startPt.Y);
            DrawCanvas.Children.Add(ellipse);
            _activeShape = ellipse;
        }
        else if (_currentTool == DrawTool.Blur)
        {
            var blurBox = new Border
            {
                Background = new SolidColorBrush(WpfColor.FromArgb(245, 30, 41, 59)),
                BorderBrush = new SolidColorBrush(WpfColor.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Effect = new BlurEffect { Radius = 12 }
            };
            Canvas.SetLeft(blurBox, _startPt.X);
            Canvas.SetTop(blurBox, _startPt.Y);
            DrawCanvas.Children.Add(blurBox);
            _activeShape = blurBox;
        }
        else if (_currentTool is DrawTool.Arrow or DrawTool.Line)
        {
            var line = new Line
            {
                X1 = _startPt.X,
                Y1 = _startPt.Y,
                X2 = _startPt.X,
                Y2 = _startPt.Y,
                Stroke = new SolidColorBrush(_currentColor),
                StrokeThickness = _currentThickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = _currentTool == DrawTool.Arrow ? PenLineCap.Triangle : PenLineCap.Round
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
        else if (_currentTool is DrawTool.Arrow or DrawTool.Line && _activeShape is Line line)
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

        var group = new List<UIElement>();
        if (_activeShape != null)
            group.Add(_activeShape);

        if (_currentTool == DrawTool.Arrow && _activeShape is Line line)
        {
            var head = CreateArrowHead(new WpfPoint(line.X1, line.Y1), new WpfPoint(line.X2, line.Y2), _currentColor, _currentThickness);
            DrawCanvas.Children.Add(head);
            group.Add(head);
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

        if (group.Count > 0)
            _undoStack.Push(group);

        _activePolyline = null;
        _activeShape = null;
    }

    private UIElement? FindCanvasChild(DependencyObject dep)
    {
        DependencyObject? cur = dep;
        while (cur != null && cur != DrawCanvas)
        {
            if (VisualTreeHelper.GetParent(cur) == DrawCanvas)
                return cur as UIElement;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static Border CreateNumberBadge(int number, WpfColor color)
    {
        return new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(color),
            BorderBrush = WpfBrushes.White,
            BorderThickness = new Thickness(2),
            Child = new TextBlock
            {
                Text = number.ToString(),
                Foreground = WpfBrushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private void ApplyRealPixelateBlur(Border blurBox)
    {
        try
        {
            var topLeft = blurBox.PointToScreen(new WpfPoint(0, 0));
            var bottomRight = blurBox.PointToScreen(new WpfPoint(blurBox.Width, blurBox.Height));
            int px = (int)Math.Round(topLeft.X);
            int py = (int)Math.Round(topLeft.Y);
            int pw = Math.Max(4, (int)Math.Round(bottomRight.X - topLeft.X));
            int ph = Math.Max(4, (int)Math.Round(bottomRight.Y - topLeft.Y));

            blurBox.Visibility = Visibility.Hidden;
            using var screenBmp = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(screenBmp))
            {
                g.CopyFromScreen(px, py, 0, 0, new System.Drawing.Size(pw, ph));
            }

            int blockW = Math.Max(2, pw / 12);
            int blockH = Math.Max(2, ph / 12);
            using var small = new System.Drawing.Bitmap(blockW, blockH);
            using (var gSmall = System.Drawing.Graphics.FromImage(small))
            {
                gSmall.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                gSmall.DrawImage(screenBmp, 0, 0, blockW, blockH);
            }

            using var pixelated = new System.Drawing.Bitmap(pw, ph);
            using (var gBig = System.Drawing.Graphics.FromImage(pixelated))
            {
                gBig.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                gBig.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                gBig.DrawImage(small, 0, 0, pw, ph);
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

    private static Polygon CreateArrowHead(WpfPoint p1, WpfPoint p2, WpfColor color, double thickness)
    {
        double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
        double len = Math.Max(12, thickness * 3.2);
        double spread = 0.45;

        var p3 = new WpfPoint(p2.X - len * Math.Cos(angle - spread), p2.Y - len * Math.Sin(angle - spread));
        var p4 = new WpfPoint(p2.X - len * Math.Cos(angle + spread), p2.Y - len * Math.Sin(angle + spread));

        return new Polygon
        {
            Points = new PointCollection { p2, p3, p4 },
            Fill = new SolidColorBrush(color)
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
