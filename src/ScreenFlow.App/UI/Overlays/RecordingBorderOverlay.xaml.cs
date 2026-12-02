using System.Windows;
using System.Windows.Interop;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.UI.Overlays;

public partial class RecordingBorderOverlay : Window
{
    public RecordingBorderOverlay(CaptureRegion region)
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateBounds(region);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW);
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void UpdateBounds(CaptureRegion region)
    {
        double dpi = DpiHelper.GetDpiScaleForWindow(this);
        Left = (region.X - 2) / dpi;
        Top = (region.Y - 2) / dpi;
        Width = (region.Width + 4) / dpi;
        Height = (region.Height + 4) / dpi;
        SizeBadgeText.Text = $"{region.Width}×{region.Height}";
    }
}
