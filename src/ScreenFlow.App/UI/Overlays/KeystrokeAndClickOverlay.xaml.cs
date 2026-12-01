using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.UI.Overlays;

public partial class KeystrokeAndClickOverlay : Window
{
    private readonly DispatcherTimer _keyHideTimer;
    private double _dpiScale = 1.0;
    private int _vLeft;
    private int _vTop;

    public KeystrokeAndClickOverlay()
    {
        InitializeComponent();
        _keyHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _keyHideTimer.Tick += (_, _) =>
        {
            _keyHideTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            KeyBadge.BeginAnimation(OpacityProperty, fade);
        };

        Loaded += (_, _) =>
        {
            var bounds = DpiHelper.GetVirtualScreenBounds();
            _vLeft = bounds.X;
            _vTop = bounds.Y;
            _dpiScale = DpiHelper.GetDpiScaleForWindow(this);
            Left = bounds.X / _dpiScale;
            Top = bounds.Y / _dpiScale;
            Width = bounds.Width / _dpiScale;
            Height = bounds.Height / _dpiScale;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW);
    }

    public void ShowKeyCombo(string combo)
    {
        Dispatcher.BeginInvoke(() =>
        {
            KeyBadgeText.Text = combo;
            KeyBadge.BeginAnimation(OpacityProperty, null);
            KeyBadge.Opacity = 1.0;
            _keyHideTimer.Stop();
            _keyHideTimer.Start();
        });
    }

    public void ShowClickRipple(int screenX, int screenY, bool isRightButton)
    {
        Dispatcher.BeginInvoke(() =>
        {
            double x = (screenX - _vLeft) / _dpiScale;
            double y = (screenY - _vTop) / _dpiScale;

            var color = isRightButton
                ? System.Windows.Media.Color.FromRgb(244, 63, 94)
                : System.Windows.Media.Color.FromRgb(56, 189, 248);

            var ring = new Ellipse
            {
                Width = 36,
                Height = 36,
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 3,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(45, color.R, color.G, color.B)),
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(0.3, 0.3)
            };

            Canvas.SetLeft(ring, x - 18);
            Canvas.SetTop(ring, y - 18);
            RippleCanvas.Children.Add(ring);

            var sb = new Storyboard();
            var sx = new DoubleAnimation(0.3, 1.4, TimeSpan.FromMilliseconds(360)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var sy = new DoubleAnimation(0.3, 1.4, TimeSpan.FromMilliseconds(360)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var op = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(360));

            Storyboard.SetTarget(sx, ring);
            Storyboard.SetTargetProperty(sx, new PropertyPath("RenderTransform.ScaleX"));
            Storyboard.SetTarget(sy, ring);
            Storyboard.SetTargetProperty(sy, new PropertyPath("RenderTransform.ScaleY"));
            Storyboard.SetTarget(op, ring);
            Storyboard.SetTargetProperty(op, new PropertyPath("Opacity"));

            sb.Children.Add(sx);
            sb.Children.Add(sy);
            sb.Children.Add(op);
            sb.Completed += (_, _) => RippleCanvas.Children.Remove(ring);
            sb.Begin();
        });
    }
}
