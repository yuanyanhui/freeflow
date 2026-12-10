using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using WindowsInput;

namespace FreeFlow.Services;

public class TextInjector
{
    private readonly InputSimulator _inputSimulator;

    private const uint WM_PASTE = 0x0302;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    // Synchronous WM_PASTE with a timeout: paste completes before this returns (so the
    // clipboard restore below cannot race it), but a hung target cannot block us forever.
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    private const uint SMTO_BLOCK = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    public TextInjector()
    {
        _inputSimulator = new InputSimulator();
    }

    /// <summary>
    /// Attaches to the target window's thread, gets the focused child control,
    /// brings the window to foreground, and returns the focused child handle.
    /// </summary>
    private (bool focusRestored, IntPtr focusedChild) ForceForegroundAndGetFocus(IntPtr hWnd)
    {
        IntPtr currentForeground = GetForegroundWindow();
        uint currentThreadId = GetCurrentThreadId();
        uint targetThreadId = GetWindowThreadProcessId(hWnd, out _);
        uint foregroundThreadId = GetWindowThreadProcessId(currentForeground, out _);
        IntPtr focusedChild = IntPtr.Zero;

        // Track which thread attachments we made so we can clean up
        bool attachedCurrentToForeground = false;
        bool attachedCurrentToTarget = false;

        try
        {
            // Attach our thread to the target window's thread so GetFocus works.
            // Only record attachments that actually succeeded, so cleanup in
            // finally never detaches a queue we did not attach (or failed to).
            if (currentThreadId != targetThreadId)
            {
                attachedCurrentToTarget = AttachThreadInput(currentThreadId, targetThreadId, true);
            }

            // Also attach to the current foreground's thread if different
            if (currentThreadId != foregroundThreadId && foregroundThreadId != targetThreadId)
            {
                attachedCurrentToForeground = AttachThreadInput(currentThreadId, foregroundThreadId, true);
            }

            // Get the focused child control (e.g., Scintilla in Notepad++)
            focusedChild = GetFocus();
            LogService.Write($"GetFocus returned: {focusedChild}");

            // Now bring the target to foreground
            // Only restore if minimized (iconic). If maximized or normal, SW_SHOW might restore it down.
            if (IsIconic(hWnd))
            {
                ShowWindow(hWnd, SW_RESTORE);
            }
            // else: window is already visible/maximized, just activate it
            
            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attachedCurrentToTarget)
                AttachThreadInput(currentThreadId, targetThreadId, false);
            if (attachedCurrentToForeground)
                AttachThreadInput(currentThreadId, foregroundThreadId, false);
        }

        bool focusRestored = GetForegroundWindow() == hWnd;
        return (focusRestored, focusedChild);
    }

    /// <summary>Class + title of a window, for log lines (diagnosing paste targets).</summary>
    private static string DescribeWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return "NULL";
        var cls = new StringBuilder(256);
        GetClassName(hWnd, cls, cls.Capacity);
        var title = new StringBuilder(256);
        GetWindowText(hWnd, title, title.Capacity);
        return $"hwnd={hWnd} class='{cls}' title='{title}'";
    }

    /// <summary>
    /// Re-reads the focused child AFTER activation. The handle captured before
    /// SetForegroundWindow can be stale (focus moves during activation), so the
    /// paste target must be sampled once the target window is foreground.
    /// </summary>
    private static IntPtr GetFocusedChildAfterActivation(IntPtr topHwnd)
    {
        uint currentThreadId = GetCurrentThreadId();
        uint targetThreadId = GetWindowThreadProcessId(topHwnd, out _);
        bool attached = false;
        try
        {
            if (currentThreadId != targetThreadId)
            {
                attached = AttachThreadInput(currentThreadId, targetThreadId, true);
            }
            return GetFocus();
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThreadId, targetThreadId, false);
            }
        }
    }

    // Virtual-key sides (VK_LCONTROL etc.) paired with their simulator key codes.
    private static readonly (int Vk, VirtualKeyCode Key)[] ModifierSides =
    {
        (0xA2, VirtualKeyCode.LCONTROL), (0xA3, VirtualKeyCode.RCONTROL),
        (0xA0, VirtualKeyCode.LSHIFT), (0xA1, VirtualKeyCode.RSHIFT),
        (0xA4, VirtualKeyCode.LMENU), (0xA5, VirtualKeyCode.RMENU),
    };

    /// <summary>
    /// Releases only Ctrl/Shift/Alt sides that are PHYSICALLY held right now.
    ///
    /// Deliberately never touches the Win keys: the push-to-talk hook swallows the
    /// real Win key-UP (so the Start menu does not open), which leaves the shell
    /// with a dangling "Win still down" state. A synthetic Win-UP sent from here
    /// would complete that chord for the shell and open Start/Search, stealing
    /// the foreground window immediately before the paste. Sending lone key-ups
    /// for keys that are not held is likewise what caused the theft.
    /// </summary>
    private void ReleasePhysicallyHeldModifiers()
    {
        foreach (var (vk, key) in ModifierSides)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                _inputSimulator.Keyboard.KeyUp(key);
                LogService.Write($"Released physically-held modifier VK 0x{vk:X2}");
            }
        }
    }

    public async Task PasteTextAsync(string text, IntPtr targetWindowHandle, uint expectedProcessId = 0)
    {
        if (string.IsNullOrEmpty(text)) return;

        // HWNDs can be recycled after the target closes during the API round-trip.
        // Refuse to paste if the handle now belongs to a different process.
        if (expectedProcessId != 0 && targetWindowHandle != IntPtr.Zero && IsWindow(targetWindowHandle))
        {
            GetWindowThreadProcessId(targetWindowHandle, out uint currentPid);
            if (currentPid != expectedProcessId)
            {
                LogService.Write($"Paste aborted: target handle reused by pid {currentPid}, expected {expectedProcessId}");
                return;
            }
        }

        // Remember the user's previous clipboard text so dictation doesn't destroy it.
        // (Non-text clipboard content such as images/files cannot be restored this way;
        // in that case the transcript is left on the clipboard for the user to use.)
        bool hadPreviousText = false;
        string? previousText = null;
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                hadPreviousText = Clipboard.ContainsText();
                if (hadPreviousText) previousText = Clipboard.GetText();
            }
            catch { }
        });

        try
        {
            // Set text to clipboard
            bool setSuccess = false;
            for (int i = 0; i < 10; i++)
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        Clipboard.Clear();
                        Clipboard.SetText(text, TextDataFormat.UnicodeText);
                        setSuccess = true;
                    }
                    catch { }
                });
                if (setSuccess) break;
                await Task.Delay(100);
            }

            if (!setSuccess)
            {
                LogService.Write("Paste failed: Could not set clipboard text");
                return;
            }

            // Wait for clipboard to settle
            await Task.Delay(100);

            bool focusRestored = false;
            IntPtr focusedChild = IntPtr.Zero;

            if (targetWindowHandle != IntPtr.Zero && IsWindow(targetWindowHandle))
            {
                (focusRestored, focusedChild) = ForceForegroundAndGetFocus(targetWindowHandle);
                LogService.Write($"ForceForeground: restored={focusRestored}, child={focusedChild}, target={targetWindowHandle}, current={GetForegroundWindow()}");
                await Task.Delay(200);

                // Focus can move during activation; sample the focused child again
                // now that the target is foreground so WM_PASTE hits the real editor.
                IntPtr focusedAfter = GetFocusedChildAfterActivation(targetWindowHandle);
                if (focusedAfter != IntPtr.Zero)
                {
                    focusedChild = focusedAfter;
                }
                LogService.Write($"Focused child after activation: {DescribeWindow(focusedChild)}");
            }
            else
            {
                LogService.Write($"Warning: Target window handle invalid ({targetWindowHandle})");
            }

            // Release only modifiers actually held (never Win keys - see helper).
            ReleasePhysicallyHeldModifiers();
            await Task.Delay(100);

            // Paste. Primary: WM_PASTE to the focused child control (sampled after
            // activation above). Synthetic Ctrl+V keystrokes do not trigger paste in
            // Notepad/Notepad++ on this machine (verified locally: Ctrl+A works and
            // the clipboard holds the transcript, yet Ctrl+V inserts nothing, while
            // WM_PASTE to the focused Edit/Scintilla pastes reliably). WM_PASTE via
            // SendMessageTimeout is also synchronous, so the clipboard restore below
            // cannot race it, and the timeout keeps a hung target from blocking us.
            // Fallback (only when there is no distinct focused child, or WM_PASTE
            // itself failed): a Ctrl+V chord. Never both - that would double-paste.
            bool pasted = false;
            bool hasDistinctChild = focusedChild != IntPtr.Zero
                && focusedChild != targetWindowHandle
                && IsWindow(focusedChild);
            if (hasDistinctChild && expectedProcessId != 0)
            {
                GetWindowThreadProcessId(focusedChild, out uint childPid);
                if (childPid != expectedProcessId)
                {
                    hasDistinctChild = false;
                }
            }

            if (hasDistinctChild)
            {
                IntPtr timeoutResult = SendMessageTimeout(focusedChild, WM_PASTE, IntPtr.Zero, IntPtr.Zero,
                    SMTO_BLOCK | SMTO_ABORTIFHUNG, 3000, out _);
                int error = Marshal.GetLastWin32Error();
                if (timeoutResult != IntPtr.Zero)
                {
                    pasted = true;
                    LogService.Write($"Pasted via WM_PASTE to focused child {DescribeWindow(focusedChild)}");
                }
                else
                {
                    LogService.Write($"WM_PASTE to {DescribeWindow(focusedChild)} failed (err={error}); falling back");
                }
            }

            if (!pasted)
            {
                IntPtr fg = GetForegroundWindow();
                if (targetWindowHandle != IntPtr.Zero && fg == targetWindowHandle)
                {
                    _inputSimulator.Keyboard.ModifiedKeyStroke(VirtualKeyCode.CONTROL, VirtualKeyCode.VK_V);
                    pasted = true;
                    LogService.Write($"Pasted via Ctrl+V fallback (fg={DescribeWindow(fg)})");
                }
                else if (hasDistinctChild)
                {
                    // Foreground is elsewhere but we know the editor: best-effort
                    // background paste so the transcript is not lost entirely.
                    if (PostMessage(focusedChild, WM_PASTE, IntPtr.Zero, IntPtr.Zero))
                    {
                        pasted = true;
                        LogService.Write($"Pasted via WM_PASTE PostMessage to focused child {DescribeWindow(focusedChild)} (fg={DescribeWindow(fg)})");
                    }
                }
                else
                {
                    LogService.Write($"Paste failed: no valid target (fg={DescribeWindow(fg)}, target={targetWindowHandle}, child={focusedChild})");
                }
            }

            // Wait for paste to be processed
            await Task.Delay(500);

            // Restore the user's previous clipboard text, unless they copied
            // something else in the meantime (never clobber newer content).
            if (hadPreviousText && previousText != null)
            {
                for (int i = 0; i < 3; i++)
                {
                    bool restored = false;
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            if (Clipboard.ContainsText() && Clipboard.GetText() == text)
                            {
                                Clipboard.SetText(previousText, TextDataFormat.UnicodeText);
                                restored = true;
                            }
                        }
                        catch { }
                    });
                    if (restored) break;
                    await Task.Delay(100);
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Write($"Paste failed: {ex.Message}");
        }
    }
}

