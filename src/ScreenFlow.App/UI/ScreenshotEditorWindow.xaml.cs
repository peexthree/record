using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ScreenFlow.App.UI;

public partial class ScreenshotEditorWindow : Window
{
    private enum ToolKind { Arrow, Rect, Pencil, Blur, Text }

    private readonly string _filePath;
    private BitmapSource? _sourceBitmap;
    private ToolKind _tool = ToolKind.Arrow;
    private bool _isDrawing;
    private System.Windows.Point _startPt;
    private Polyline? _activePolyline;
    private UIElement? _activeShape;

    public ScreenshotEditorWindow(string filePath)
    {
        InitializeComponent();
        _filePath = filePath;
        LoadImage();
    }

    private void LoadImage()
    {
        if (!File.Exists(_filePath)) return;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(_filePath);
        bmp.EndInit();
        bmp.Freeze();

        _sourceBitmap = bmp;
        BaseImage.Source = bmp;
        RenderSurface.Width = bmp.PixelWidth;
        RenderSurface.Height = bmp.PixelHeight;
        AnnotCanvas.Width = bmp.PixelWidth;
        AnnotCanvas.Height = bmp.PixelHeight;
    }

    private void OnToolSelect(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && Enum.TryParse<ToolKind>(rb.Tag?.ToString(), out var t))
        {
            _tool = t;
            AnnotCanvas.Cursor = t == ToolKind.Text ? System.Windows.Input.Cursors.IBeam : System.Windows.Input.Cursors.Cross;
        }
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        _startPt = e.GetPosition(AnnotCanvas);

        if (_tool == ToolKind.Text)
        {
            var tb = new System.Windows.Controls.TextBox
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 15, 23, 42)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246)),
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(6, 2, 6, 2),
                MinWidth = 100
            };
            Canvas.SetLeft(tb, _startPt.X);
            Canvas.SetTop(tb, _startPt.Y);
            tb.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    var label = new TextBlock
                    {
                        Text = tb.Text,
                        Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(250, 204, 21)),
                        FontSize = 22,
                        FontWeight = FontWeights.Bold
                    };
                    Canvas.SetLeft(label, Canvas.GetLeft(tb));
                    Canvas.SetTop(label, Canvas.GetTop(tb));
                    AnnotCanvas.Children.Remove(tb);
                    if (!string.IsNullOrWhiteSpace(label.Text))
                        AnnotCanvas.Children.Add(label);
                }
            };
            AnnotCanvas.Children.Add(tb);
            tb.Focus();
            return;
        }

        _isDrawing = true;
        AnnotCanvas.CaptureMouse();

        if (_tool == ToolKind.Pencil)
        {
            _activePolyline = new Polyline
            {
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)),
                StrokeThickness = 4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            _activePolyline.Points.Add(_startPt);
            AnnotCanvas.Children.Add(_activePolyline);
            _activeShape = _activePolyline;
        }
        else if (_tool == ToolKind.Rect)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
                StrokeThickness = 4,
                RadiusX = 4,
                RadiusY = 4
            };
            Canvas.SetLeft(rect, _startPt.X);
            Canvas.SetTop(rect, _startPt.Y);
            AnnotCanvas.Children.Add(rect);
            _activeShape = rect;
        }
        else if (_tool == ToolKind.Blur)
        {
            var blurBox = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184)),
                BorderThickness = new Thickness(1)
            };
            Canvas.SetLeft(blurBox, _startPt.X);
            Canvas.SetTop(blurBox, _startPt.Y);
            AnnotCanvas.Children.Add(blurBox);
            _activeShape = blurBox;
        }
        else if (_tool == ToolKind.Arrow)
        {
            var line = new Line
            {
                X1 = _startPt.X,
                Y1 = _startPt.Y,
                X2 = _startPt.X,
                Y2 = _startPt.Y,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 63, 94)),
                StrokeThickness = 5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Triangle
            };
            AnnotCanvas.Children.Add(line);
            _activeShape = line;
        }
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDrawing) return;
        var pt = e.GetPosition(AnnotCanvas);

        if (_tool == ToolKind.Pencil && _activePolyline != null)
        {
            _activePolyline.Points.Add(pt);
        }
        else if (_tool == ToolKind.Arrow && _activeShape is Line line)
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
        AnnotCanvas.ReleaseMouseCapture();

        if (_tool == ToolKind.Arrow && _activeShape is Line line)
        {
            AnnotCanvas.Children.Add(CreateArrowHead(new System.Windows.Point(line.X1, line.Y1), new System.Windows.Point(line.X2, line.Y2)));
        }
        else if (_tool == ToolKind.Blur && _activeShape is Border blurBox && _sourceBitmap != null && blurBox.Width >= 8 && blurBox.Height >= 8)
        {
            ApplyPixelateFromBitmap(blurBox);
        }

        _activePolyline = null;
        _activeShape = null;
    }

    private void ApplyPixelateFromBitmap(Border blurBox)
    {
        if (_sourceBitmap == null) return;
        int x = Math.Clamp((int)Canvas.GetLeft(blurBox), 0, _sourceBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Canvas.GetTop(blurBox), 0, _sourceBitmap.PixelHeight - 1);
        int w = Math.Clamp((int)blurBox.Width, 2, _sourceBitmap.PixelWidth - x);
        int h = Math.Clamp((int)blurBox.Height, 2, _sourceBitmap.PixelHeight - y);

        var cropped = new CroppedBitmap(_sourceBitmap, new Int32Rect(x, y, w, h));
        int smallW = Math.Max(2, w / 14);
        int smallH = Math.Max(2, h / 14);

        var tb = new TransformedBitmap(cropped, new ScaleTransform((double)smallW / w, (double)smallH / h));
        var back = new TransformedBitmap(tb, new ScaleTransform((double)w / smallW, (double)h / smallH));
        blurBox.Background = new ImageBrush(back) { Stretch = Stretch.Fill };
        blurBox.BorderThickness = new Thickness(0);
    }

    private static Polygon CreateArrowHead(System.Windows.Point p1, System.Windows.Point p2)
    {
        double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
        double len = 18;
        double spread = 0.45;
        return new Polygon
        {
            Points = new PointCollection
            {
                p2,
                new System.Windows.Point(p2.X - len * Math.Cos(angle - spread), p2.Y - len * Math.Sin(angle - spread)),
                new System.Windows.Point(p2.X - len * Math.Cos(angle + spread), p2.Y - len * Math.Sin(angle + spread))
            },
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 63, 94))
        };
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (AnnotCanvas.Children.Count > 0)
            AnnotCanvas.Children.RemoveAt(AnnotCanvas.Children.Count - 1);
    }

    private void OnClearClick(object sender, RoutedEventArgs e) => AnnotCanvas.Children.Clear();

    private RenderTargetBitmap RenderEditedBitmap()
    {
        int w = (int)RenderSurface.Width;
        int h = (int)RenderSurface.Height;
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(RenderSurface);
        return rtb;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var rtb = RenderEditedBitmap();
        System.Windows.Clipboard.SetImage(rtb);
        BtnCopy.Content = "✅ Скопировано!";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var rtb = RenderEditedBitmap();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(_filePath);
        encoder.Save(fs);
        BtnSave.Content = "✅ Сохранено!";
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_filePath))
            Process.Start("explorer.exe", $"/select,\"{_filePath}\"");
    }
}
