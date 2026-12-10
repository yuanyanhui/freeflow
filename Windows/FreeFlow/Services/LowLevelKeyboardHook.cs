using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace FreeFlow.Services;

public class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private LowLevelKeyboardProc _proc;
    private IntPtr _hookId = IntPtr.Zero;

    public event Action<Key>? OnKeyDown;
    public event Action<Key>? OnKeyUp;

    /// <summary>
    /// Optional predicate (key, isDown) -> true to swallow the keystroke instead of
    /// passing it to the OS/foreground app. Queried before the down/up events fire,
    /// so it sees pre-event state. Lets App suppress the Win+J chord (no stray "j",
    /// no Start menu) and single push-to-talk keys (Caps Lock must not toggle).
    /// </summary>
    public Func<Key, bool, bool>? ShouldSuppress;

    public LowLevelKeyboardHook()
    {
        _proc = HookCallback;
        _hookId = SetHook(_proc);
    }

    private IntPtr SetHook(LowLevelKeyboardProc proc)
    {
        using (Process curProcess = Process.GetCurrentProcess())
        using (ProcessModule curModule = curProcess.MainModule!)
        {
            return SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
        }
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            // KBDLLHOOKSTRUCT.dwFlags lives at offset 8; LLKHF_INJECTED (0x01) marks
            // SendInput/keybd_event synthesized input. Never feed injected events into
            // hotkey state or suppression: our own paste keystrokes (and any other
            // simulated input) must not toggle recording state or feed back into the
            // hook logic. Forward them untouched. (Trade-off: hotkeys triggered by
            // other remapping tools via SendInput will not be seen.)
            uint flags = (uint)Marshal.ReadInt32(lParam, 8);
            if ((flags & 0x01) != 0)
            {
                return CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            try
            {
                int vkCode = Marshal.ReadInt32(lParam);
                Key key = KeyInterop.KeyFromVirtualKey(vkCode);
                bool isDown = wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN;
                bool isUp = wParam == (IntPtr)WM_KEYUP || wParam == (IntPtr)WM_SYSKEYUP;

                if (isDown || isUp)
                {
                    bool suppress = false;
                    try { suppress = ShouldSuppress?.Invoke(key, isDown) ?? false; }
                    catch { /* a faulty predicate must not break the hook */ }

                    if (isDown) OnKeyDown?.Invoke(key);
                    else OnKeyUp?.Invoke(key);

                    if (suppress) return (IntPtr)1;
                }
            }
            catch (Exception ex)
            {
                // Never let an exception escape a low-level hook callback.
                LogService.Write(ex, "Keyboard hook callback failed");
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
