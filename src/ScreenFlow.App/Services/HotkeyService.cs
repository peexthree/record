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

    public List<string> RegisterAll(string startStop, string pauseResume, string screenshot, string draw = "Ctrl+Shift+D")
    {
        UnregisterAll();
        var conflicts = new List<string>();
        if (!TryRegister(HotkeyStartStopId, startStop) && !string.IsNullOrWhiteSpace(startStop))
            conflicts.Add($"Старт/Стоп ({startStop})");
        if (!TryRegister(HotkeyPauseResumeId, pauseResume) && !string.IsNullOrWhiteSpace(pauseResume))
            conflicts.Add($"Пауза ({pauseResume})");
        if (!TryRegister(HotkeyScreenshotId, screenshot) && !string.IsNullOrWhiteSpace(screenshot))
            conflicts.Add($"Скриншот ({screenshot})");
        if (!TryRegister(HotkeyDrawId, draw) && !string.IsNullOrWhiteSpace(draw))
            conflicts.Add($"Рисование ({draw})");
        return conflicts;
    }

    public void UnregisterAll()
    {
        if (_hwnd == nint.Zero) return;
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyStartStopId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyPauseResumeId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyScreenshotId);
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyDrawId);
    }

    private bool TryRegister(int id, string shortcut)
    {
        if (_hwnd == nint.Zero || string.IsNullOrWhiteSpace(shortcut)) return true;
        if (TryParseShortcut(shortcut, out uint mods, out uint vk))
        {
            return NativeMethods.RegisterHotKey(_hwnd, id, mods | NativeMethods.MOD_NOREPEAT, vk);
        }
        return false;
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
