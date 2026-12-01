using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenFlow.App.Interop;

namespace ScreenFlow.App.UI;

public partial class FloatingControlBar : Window
{
    public event Action? PauseResumeRequested;
    public event Action? StopRequested;
    public event Action? MuteMicRequested;
    public event Action? MoveRegionRequested;
    public event Action? DrawRequested;

    public FloatingControlBar(bool isRegionMode)
    {
        InitializeComponent();

        if (isRegionMode)
        {
            BtnMoveRegion.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) =>
        {
            var workArea = SystemParameters.WorkArea;
            Left = (workArea.Width - ActualWidth) / 2 + workArea.Left;
            Top = workArea.Bottom - ActualHeight - 24;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        // Hide floating control bar from all capture engines (WGC, DXGI, GDI)
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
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

    private void OnDragBar(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => PauseResumeRequested?.Invoke();
    private void OnStopClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
    private void OnMuteMicClick(object sender, RoutedEventArgs e) => MuteMicRequested?.Invoke();
    private void OnMoveRegionClick(object sender, RoutedEventArgs e) => MoveRegionRequested?.Invoke();
    private void OnDrawClick(object sender, RoutedEventArgs e) => DrawRequested?.Invoke();
}
