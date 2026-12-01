using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services;

public static class WindowEnumerator
{
    public static List<WindowInfo> GetOpenWindows(nint excludeHwnd = 0)
    {
        var windows = new List<WindowInfo>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeHwnd)
                return true;

            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
                return true;

            // Skip cloaked UWP/background windows
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int len = NativeMethods.GetWindowTextLength(hwnd);
            if (len == 0)
                return true;

            var sb = new StringBuilder(len + 1);
            NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();

            if (string.IsNullOrWhiteSpace(title) || title == "Program Manager")
                return true;

            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out NativeMethods.RECT rect, Marshal.SizeOf<NativeMethods.RECT>()) != 0)
            {
                NativeMethods.GetWindowRect(hwnd, out rect);
            }

            if (rect.Width < 50 || rect.Height < 50)
                return true;

            string processName = "";
            try
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                using var proc = Process.GetProcessById((int)pid);
                processName = proc.ProcessName;
            }
            catch
            {
                // Ignore inaccessible system processes
            }

            windows.Add(new WindowInfo(hwnd, title, processName, rect.Width, rect.Height));
            return true;
        }, nint.Zero);

        return windows;
    }
}
