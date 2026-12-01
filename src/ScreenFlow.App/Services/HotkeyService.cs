using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenFlow.App.Interop;

namespace ScreenFlow.App.Services;

public sealed class HotkeyService : IDisposable
{
    public const int HotkeyStartStopId = 1001;
    public const int HotkeyPauseResumeId = 1002;
    public const int HotkeyScreenshotId = 1003;
    public const int HotkeyDrawId = 1004;

    private HwndSource? _hwndSource;
    private nint _hwnd;

    public event Action? StartStopPressed;
    public event Action? PauseResumePressed;
    public event Action? ScreenshotPressed;
    public event Action? DrawPressed;

    public void Initialize(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    public void RegisterAll(string startStop, string pauseResume, string screenshot, string draw = "Ctrl+Shift+D")
    {
        UnregisterAll();
        TryRegister(HotkeyStartStopId, startStop);
        TryRegister(HotkeyPauseResumeId, pauseResume);
        TryRegister(HotkeyScreenshotId, screenshot);
        TryRegister(HotkeyDrawId, draw);
    }

    public void UnregisterAll()
    {
        if (_hwnd == nint.Zero) return;
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyStartStopId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyPauseResumeId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyScreenshotId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyDrawId);
    }

    private void TryRegister(int id, string shortcut)
    {
        if (_hwnd == nint.Zero || string.IsNullOrWhiteSpace(shortcut)) return;
        if (TryParseShortcut(shortcut, out uint mods, out uint vk))
        {
            NativeMethods.RegisterHotKey(_hwnd, id, mods | NativeMethods.MOD_NOREPEAT, vk);
        }
    }

    private static bool TryParseShortcut(string shortcut, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    break;
                case "SHIFT":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    break;
                case "ALT":
                    modifiers |= NativeMethods.MOD_ALT;
                    break;
                case "WIN":
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                default:
                    if (Enum.TryParse<Key>(part, ignoreCase: true, out var wpfKey))
                    {
                        vk = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
                    }
                    break;
            }
        }

        return vk != 0;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            switch (id)
            {
                case HotkeyStartStopId:
                    StartStopPressed?.Invoke();
                    handled = true;
                    break;
                case HotkeyPauseResumeId:
                    PauseResumePressed?.Invoke();
                    handled = true;
                    break;
                case HotkeyScreenshotId:
                    ScreenshotPressed?.Invoke();
                    handled = true;
                    break;
                case HotkeyDrawId:
                    DrawPressed?.Invoke();
                    handled = true;
                    break;
            }
        }
        return nint.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _hwndSource?.RemoveHook(WndProc);
    }
}
