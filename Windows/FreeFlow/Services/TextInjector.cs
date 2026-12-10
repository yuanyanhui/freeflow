using System;
using System.Runtime.InteropServices;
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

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
            }
            else
            {
                LogService.Write($"Warning: Target window handle invalid ({targetWindowHandle})");
            }

            // Release all modifiers that might be physically held
            var modifiers = new[]
            {
                VirtualKeyCode.LWIN, VirtualKeyCode.RWIN,
                VirtualKeyCode.SHIFT, VirtualKeyCode.LSHIFT, VirtualKeyCode.RSHIFT,
                VirtualKeyCode.CONTROL, VirtualKeyCode.LCONTROL, VirtualKeyCode.RCONTROL,
                VirtualKeyCode.MENU, VirtualKeyCode.LMENU, VirtualKeyCode.RMENU
            };
            foreach (var mod in modifiers) _inputSimulator.Keyboard.KeyUp(mod);
            await Task.Delay(100);

            // If focus was restored, Ctrl+V works universally (Word, browsers, etc.)
            // If not, fall back to WM_PASTE directed at the child control (Notepad++, etc.)
            if (focusRestored)
            {
                _inputSimulator.Keyboard.KeyDown(VirtualKeyCode.CONTROL);
                await Task.Delay(50);
                _inputSimulator.Keyboard.KeyPress(VirtualKeyCode.VK_V);
                await Task.Delay(50);
                _inputSimulator.Keyboard.KeyUp(VirtualKeyCode.CONTROL);
                LogService.Write("Pasted via Ctrl+V (focus restored)");
            }
            else
            {
                // Send WM_PASTE to the focused child control (e.g., Scintilla in Notepad++)
                IntPtr pasteTarget = (focusedChild != IntPtr.Zero && IsWindow(focusedChild))
                    ? focusedChild
                    : targetWindowHandle;

                if (pasteTarget != IntPtr.Zero && IsWindow(pasteTarget))
                {
                    LogService.Write($"Pasted via WM_PASTE to {pasteTarget} (focus not restored)");
                    // PostMessage (not SendMessage): a hung/slow target must not block us indefinitely.
                    if (!PostMessage(pasteTarget, WM_PASTE, IntPtr.Zero, IntPtr.Zero))
                    {
                        LogService.Write($"WM_PASTE PostMessage failed for {pasteTarget}");
                    }
                }
                else
                {
                    LogService.Write("Paste failed: no valid target for WM_PASTE");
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

