using System.Windows;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using WinFormsScreen = System.Windows.Forms.Screen;

namespace ScreenFlow.App.Services;

public static class DpiHelper
{
    public static List<MonitorInfo> GetMonitors()
    {
        var result = new List<MonitorInfo>();
        int index = 1;

        foreach (var screen in WinFormsScreen.AllScreens)
        {
            var pt = new NativeMethods.POINT
            {
                X = screen.Bounds.Left + screen.Bounds.Width / 2,
                Y = screen.Bounds.Top + screen.Bounds.Height / 2
            };
            nint hMonitor = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);

            double dpiScale = 1.0;
            if (hMonitor != nint.Zero && NativeMethods.GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0)
            {
                dpiScale = dpiX / 96.0;
            }

            result.Add(new MonitorInfo(
                DeviceName: screen.DeviceName,
                FriendlyName: $"Экран {index++}",
                X: screen.Bounds.X,
                Y: screen.Bounds.Y,
                Width: screen.Bounds.Width,
                Height: screen.Bounds.Height,
                DpiScale: dpiScale,
                IsPrimary: screen.Primary,
                HMonitor: hMonitor));
        }

        return result;
    }

    public static CaptureRegion GetVirtualScreenBounds()
    {
        int left = WinFormsScreen.AllScreens.Min(s => s.Bounds.Left);
        int top = WinFormsScreen.AllScreens.Min(s => s.Bounds.Top);
        int right = WinFormsScreen.AllScreens.Max(s => s.Bounds.Right);
        int bottom = WinFormsScreen.AllScreens.Max(s => s.Bounds.Bottom);

        return new CaptureRegion(left, top, right - left, bottom - top);
    }

    public static double GetDpiScaleForWindow(Window window)
    {
        var source = PresentationSource.FromVisual(window);
        if (source?.CompositionTarget != null)
        {
            return source.CompositionTarget.TransformToDevice.M11;
        }
        return 1.0;
    }
}
