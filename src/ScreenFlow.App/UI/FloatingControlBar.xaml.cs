using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.UI;

public partial class FloatingControlBar : Window
{
    public event Action? PauseResumeRequested;
    public event Action? StopRequested;
    public event Action? MuteMicRequested;
    public event Action? MoveRegionRequested;
    public event Action? ScreenshotRequested;
    public event Action? DrawRequested;

    private readonly bool _isRegionMode;
    private CaptureRegion? _region;
    private bool _isCollapsed;

    public FloatingControlBar(bool isRegionMode, CaptureRegion? region = null)
    {
        InitializeComponent();
        _isRegionMode = isRegionMode;
        _region = region;

        if (_isRegionMode)
        {
            BtnMoveRegion.Visibility = Visibility.Visible;
            if (_region != null)
            {
                RegionSizeBadge.Visibility = Visibility.Visible;
                RegionSizeText.Text = $"{_region.Width}×{_region.Height}";
            }
        }

        Loaded += (_, _) => PositionBar();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        // Hide floating control bar from all capture engines (WGC, DXGI, GDI)
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    private void PositionBar()
    {
        var workArea = SystemParameters.WorkArea;
        if (_isRegionMode && _region != null)
        {
            double dpi = DpiHelper.GetDpiScaleForWindow(this);
            double regLeft = _region.X / dpi;
            double regTop = _region.Y / dpi;
            double regRight = (_region.X + _region.Width) / dpi;
            double regBottom = (_region.Y + _region.Height) / dpi;

            // Dock just above the recording frame (Bandicam-style), or below if near top edge
            double targetLeft = Math.Clamp(regRight - ActualWidth, workArea.Left + 8, Math.Max(workArea.Left + 8, workArea.Right - ActualWidth - 8));
            double aboveTop = regTop - ActualHeight - 8;
            double targetTop = aboveTop >= workArea.Top + 4
                ? aboveTop
                : Math.Min(workArea.Bottom - ActualHeight - 8, regBottom + 8);

            Left = targetLeft;
            Top = targetTop;
            return;
        }

        Left = (workArea.Width - ActualWidth) / 2 + workArea.Left;
        Top = workArea.Bottom - ActualHeight - 24;
    }

    public void UpdateRegion(CaptureRegion region)
    {
        _region = region;
        if (_isRegionMode)
        {
            RegionSizeBadge.Visibility = Visibility.Visible;
            RegionSizeText.Text = $"{region.Width}×{region.Height}";
        }
    }

    public void UpdateTimer(TimeSpan elapsed)
    {
        TimerText.Text = elapsed.ToString(@"hh\:mm\:ss");
    }

    public void UpdateState(bool isPaused, bool isMicMuted)
    {
        BtnPause.Content = isPaused ? "▶ Продолжить" : "⏸ Пауза";
        BtnMoveRegion.IsEnabled = isPaused;
        RecDot.Fill = isPaused
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(234, 179, 8))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));

        BtnMuteMic.Content = isMicMuted ? "🔇 Выкл" : "🎙 Вкл";
        BtnMuteMic.Background = isMicMuted
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(185, 28, 28))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85));
    }

    private void OnCollapseClick(object sender, RoutedEventArgs e)
    {
        _isCollapsed = !_isCollapsed;
        var vis = _isCollapsed ? Visibility.Collapsed : Visibility.Visible;
        EqualizerControl.Visibility = vis;
        BtnMuteMic.Visibility = vis;
        BtnScreenshot.Visibility = vis;
        BtnDraw.Visibility = vis;
        BtnMoveRegion.Visibility = (!_isCollapsed && _isRegionMode) ? Visibility.Visible : Visibility.Collapsed;
        RegionSizeBadge.Visibility = (!_isCollapsed && _isRegionMode && _region != null) ? Visibility.Visible : Visibility.Collapsed;
        BtnCollapse.Content = _isCollapsed ? "⌃" : "⌄";
    }

    private void OnDragBar(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => PauseResumeRequested?.Invoke();
    private void OnStopClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
    private void OnMuteMicClick(object sender, RoutedEventArgs e) => MuteMicRequested?.Invoke();
    private void OnMoveRegionClick(object sender, RoutedEventArgs e) => MoveRegionRequested?.Invoke();
    private void OnScreenshotClick(object sender, RoutedEventArgs e) => ScreenshotRequested?.Invoke();
    private void OnDrawClick(object sender, RoutedEventArgs e) => DrawRequested?.Invoke();
}
