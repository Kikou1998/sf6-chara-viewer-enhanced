using System.Runtime.InteropServices;

namespace SF6Viewer.App.DesktopPet;

/// <summary>
/// Desktop-wide keyboard and mouse input for the pet, from Windows low-level hooks (WH_KEYBOARD_LL / WH_MOUSE_LL).
/// Polling GetAsyncKeyState once per frame missed input in some programs (Chrome, games reading raw input) and quick
/// clicks between frames; the hooks see every event as the system dispatches it. They run on their own thread with
/// its own message loop, so a busy render thread never delays the user's input (Windows drops slow hooks).
/// Input going to programs running as administrator is still not visible to a normal-rights process (UIPI).
/// </summary>
public sealed class GlobalInput : IDisposable
{
    private readonly bool[] _down = new bool[256];
    private int _leftClicks;
    private readonly Thread _thread;
    private uint _threadId;
    private nint _kbHook, _mouseHook;
    private HookProc? _kbProc, _mouseProc;   // kept alive: the hooks call back into them

    private GlobalInput()
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _kbProc = KeyboardProc; _mouseProc = MouseProc;
            nint module = GetModuleHandleW(null);
            _kbHook = SetWindowsHookExW(WH_KEYBOARD_LL, _kbProc, module, 0);
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, module, 0);
            ready.Set();
            while (GetMessageW(out var msg, 0, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
            if (_kbHook != 0) UnhookWindowsHookEx(_kbHook);
            if (_mouseHook != 0) UnhookWindowsHookEx(_mouseHook);
        }) { IsBackground = true, Name = "Pet global input" };
        _thread.Start();
        ready.Wait();
    }

    /// <summary>Starts the hooks; null when Windows refused them (the caller falls back to polling).</summary>
    public static GlobalInput? TryStart()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var gi = new GlobalInput();
        if (gi._kbHook != 0 && gi._mouseHook != 0) return gi;
        gi.Dispose();
        return null;
    }

    /// <summary>Whether a key (virtual-key code, e.g. 'W') is held.</summary>
    public bool IsDown(int vk) => vk is >= 0 and < 256 && Volatile.Read(ref _down[vk]);

    /// <summary>Counts left-button presses anywhere on the desktop; compare with the previous value to see new clicks.</summary>
    public int LeftClicks => Volatile.Read(ref _leftClicks);

    private nint KeyboardProc(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            int vk = Marshal.ReadInt32(lParam);   // KBDLLHOOKSTRUCT.vkCode
            int msg = (int)wParam;
            if (vk is >= 0 and < 256)
            {
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN) Volatile.Write(ref _down[vk], true);
                else if (msg is WM_KEYUP or WM_SYSKEYUP) Volatile.Write(ref _down[vk], false);
            }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private nint MouseProc(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            int msg = (int)wParam;
            if (msg == WM_LBUTTONDOWN) { Volatile.Write(ref _down[0x01], true); Interlocked.Increment(ref _leftClicks); }
            else if (msg == WM_LBUTTONUP) Volatile.Write(ref _down[0x01], false);
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessageW(_threadId, WM_QUIT, 0, 0);
        _thread.Join(1000);
    }

    private delegate nint HookProc(int code, nint wParam, nint lParam);
    private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    private const int WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
    private const uint WM_QUIT = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int idHook, HookProc proc, nint hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint threadId, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
