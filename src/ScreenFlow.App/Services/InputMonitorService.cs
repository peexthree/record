using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace ScreenFlow.App.Services;

public sealed class InputMonitorService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;

    private delegate nint LowLevelProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int x;
        public int y;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private LowLevelProc? _kbProc;
    private LowLevelProc? _mouseProc;
    private nint _kbHook;
    private nint _mouseHook;
    private volatile bool _isPaused;

    public event Action<string>? KeyComboPressed;
    public event Action<int, int, bool>? MouseClicked; // (screenX, screenY, isRightButton)

    public void SetPaused(bool paused) => _isPaused = paused;

    public void Start(bool monitorKeys, bool monitorMouse)
    {
        Stop();
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        nint hMod = GetModuleHandle(curModule?.ModuleName);

        if (monitorKeys)
        {
            _kbProc = KeyboardHookCallback;
            _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hMod, 0);
        }

        if (monitorMouse)
        {
            _mouseProc = MouseHookCallback;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        }
    }

    public void Stop()
    {
        if (_kbHook != nint.Zero)
        {
            UnhookWindowsHookEx(_kbHook);
            _kbHook = nint.Zero;
        }
        if (_mouseHook != nint.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = nint.Zero;
        }
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (!_isPaused && nCode >= 0 && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN))
        {
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var key = KeyInterop.KeyFromVirtualKey((int)kb.vkCode);

            // Ignore standalone modifier keys
            if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
            {
                var parts = new List<string>(5);
                if ((GetAsyncKeyState(0x11) & 0x8000) != 0) parts.Add("Ctrl");
                if ((GetAsyncKeyState(0x12) & 0x8000) != 0) parts.Add("Alt");
                if ((GetAsyncKeyState(0x10) & 0x8000) != 0) parts.Add("Shift");
                if ((GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0) parts.Add("Win");

                parts.Add(FormatKeyName(key));
                string combo = string.Join(" + ", parts);
                ThreadPool.QueueUserWorkItem(_ => KeyComboPressed?.Invoke(combo));
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (!_isPaused && nCode >= 0 && (wParam == WM_LBUTTONDOWN || wParam == WM_RBUTTONDOWN))
        {
            var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            int x = ms.x;
            int y = ms.y;
            bool isRight = wParam == WM_RBUTTONDOWN;
            ThreadPool.QueueUserWorkItem(_ => MouseClicked?.Invoke(x, y, isRight));
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static string FormatKeyName(Key key) => key switch
    {
        Key.Return => "Enter",
        Key.Back => "Backspace",
        Key.Escape => "Esc",
        Key.Capital => "CapsLock",
        Key.Space => "Space",
        _ => key.ToString()
    };

    public void Dispose() => Stop();
}
