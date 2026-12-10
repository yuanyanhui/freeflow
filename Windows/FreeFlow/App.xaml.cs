using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using FreeFlow.Services;
using FreeFlow.Views;
using Hardcodet.Wpf.TaskbarNotification;
using System.Drawing;

namespace FreeFlow;

public partial class App : Application
{
    private LowLevelKeyboardHook? _keyboardHook;
    private AudioRecorderService? _audioRecorder;
    private ScreenCaptureService? _screenCapture;
    private TextInjector? _textInjector;
    private CredentialService? _credentialService;
    private SettingsService? _settingsService;
    private TaskbarIcon? _notifyIcon;
    private RecordingOverlay? _overlay;
    private SettingsWindow? _settingsWindow;
    private Mutex? _instanceMutex;

    private bool _isRecording = false;
    private bool _isTranscribing = false;
    private bool _isWinPressed = false;
    private bool _isJPressed = false;
    private bool _chordActive = false;
    private Task<(string Title, string? Screenshot)>? _contextTask;
    private IntPtr _targetWindowHandle = IntPtr.Zero;
    private uint _targetProcessId = 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Single instance: a second launch would install a second global hook and double-paste.
        _instanceMutex = new Mutex(true, "FreeFlow.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        InitializeServices();
        InitializeTray();
        InitializeHotkey();

        LogService.Write("FreeFlow started");

        // First run (no API key yet): open Settings instead of failing silently on first dictation.
        if (string.IsNullOrWhiteSpace(_credentialService?.GetApiKey()))
        {
            Dispatcher.BeginInvoke(() => OpenSettings());
        }
    }

    private void InitializeServices()
    {
        _audioRecorder = new AudioRecorderService();
        _audioRecorder.OnLevelChanged += level =>
        {
            var overlay = _overlay;
            if (overlay != null)
            {
                Dispatcher.BeginInvoke(() => { try { overlay.SetLevel(level); } catch { } });
            }
        };
        _screenCapture = new ScreenCaptureService();
        _textInjector = new TextInjector();
        _credentialService = new CredentialService();
        _settingsService = new SettingsService();
        _settingsService.Saved += () => { try { Dispatcher.BeginInvoke(() => RefreshTrayToolTip()); } catch { } };
    }

    // ---- Hotkey configuration ----

    private string HotkeyMode => _settingsService?.CurrentSettings.Hotkey ?? "winj";

    private bool IsSingleKeyMode => HotkeyMode != "winj";

    private Key? SingleKey => HotkeyMode switch
    {
        "rightalt" => Key.RightAlt,
        "capslock" => Key.CapsLock,
        "f9" => Key.F9,
        _ => null
    };

    private string HotkeyDisplayName => HotkeyMode switch
    {
        "rightalt" => "Right Alt",
        "capslock" => "Caps Lock",
        "f9" => "F9",
        _ => "Win + J"
    };

    private void RefreshTrayToolTip()
    {
        if (_notifyIcon != null)
        {
            _notifyIcon.ToolTipText = $"FreeFlow - Hold {HotkeyDisplayName} to record";
        }
    }

    private void InitializeTray()
    {
        _notifyIcon = new TaskbarIcon();

        var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/icon.ico"))?.Stream;
        if (iconStream != null)
        {
            _notifyIcon.Icon = new Icon(iconStream);
        }
        else
        {
            _notifyIcon.Icon = SystemIcons.Application;
        }

        RefreshTrayToolTip();

        var contextMenu = new System.Windows.Controls.ContextMenu();

        var settingsItem = new System.Windows.Controls.MenuItem { Header = "Settings" };
        settingsItem.Click += (s, e) => OpenSettings();

        var logsItem = new System.Windows.Controls.MenuItem { Header = "View Logs" };
        logsItem.Click += (s, e) =>
        {
            try
            {
                var dir = Path.GetDirectoryName(LogService.LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (!File.Exists(LogService.LogPath)) File.WriteAllText(LogService.LogPath, "");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{LogService.LogPath}\"")
                {
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                LogService.Write(ex, "Failed to open logs");
            }
        };

        var exitItem = new System.Windows.Controls.MenuItem { Header = "Exit" };
        exitItem.Click += (s, e) => Shutdown();

        contextMenu.Items.Add(settingsItem);
        contextMenu.Items.Add(logsItem);
        contextMenu.Items.Add(new System.Windows.Controls.Separator());
        contextMenu.Items.Add(exitItem);

        _notifyIcon.ContextMenu = contextMenu;
    }

    /// <summary>Singleton Settings window sharing App's service instances (edits apply immediately).</summary>
    private void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        if (_credentialService == null || _settingsService == null) return;

        _settingsWindow = new SettingsWindow(_credentialService, _settingsService);
        _settingsWindow.Closed += (s, e) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void InitializeHotkey()
    {
        _keyboardHook = new LowLevelKeyboardHook();
        _keyboardHook.ShouldSuppress = ShouldSuppressKey;
        _keyboardHook.OnKeyDown += OnKeyDown;
        _keyboardHook.OnKeyUp += OnKeyUp;
    }

    /// <summary>
    /// Swallow the dictation chord/single key so it never reaches the foreground app:
    /// no stray "j" typed, no Start-menu on Win release, no Caps-Lock toggle.
    /// Evaluated before the down/up handlers update state.
    /// </summary>
    private bool ShouldSuppressKey(Key key, bool isDown)
    {
        if (IsSingleKeyMode)
        {
            return key == SingleKey;
        }

        bool isWin = key == Key.LWin || key == Key.RWin;
        if (isDown)
        {
            if (key == Key.J && _isWinPressed) return true;
            if (isWin && _isJPressed) return true;
            return false;
        }
        else
        {
            if (key == Key.J) return _chordActive || _isWinPressed || _isRecording;
            if (isWin) return _chordActive || _isJPressed || _isRecording;
            return false;
        }
    }

    private void CaptureTargetWindow()
    {
        _targetWindowHandle = GetForegroundWindow();
        _targetProcessId = 0;
        if (_targetWindowHandle != IntPtr.Zero)
        {
            GetWindowThreadProcessId(_targetWindowHandle, out uint pid);
            _targetProcessId = pid;
        }
    }

    private void OnKeyDown(Key key)
    {
        if (IsSingleKeyMode)
        {
            if (key == SingleKey && !_isRecording && !_isTranscribing)
            {
                StartRecordingFlow();
            }
            return;
        }

        if (key == Key.LWin || key == Key.RWin)
        {
            _isWinPressed = true;
            if (!_isRecording && !_isTranscribing) CaptureTargetWindow();
        }
        if (key == Key.J) _isJPressed = true;

        if (_isWinPressed && _isJPressed)
        {
            _chordActive = true;
            if (!_isRecording && !_isTranscribing)
            {
                StartRecordingFlow();
            }
        }
    }

    private void OnKeyUp(Key key)
    {
        if (IsSingleKeyMode)
        {
            if (key == SingleKey && _isRecording)
            {
                StopRecordingFlow();
            }
            return;
        }

        if (key == Key.LWin || key == Key.RWin) _isWinPressed = false;
        if (key == Key.J) _isJPressed = false;

        if ((!_isWinPressed || !_isJPressed) && _isRecording)
        {
            StopRecordingFlow();
        }

        if (!_isWinPressed && !_isJPressed)
        {
            _chordActive = false;
        }
    }

    private void StartRecordingFlow()
    {
        if (_isRecording || _isTranscribing) return;

        try
        {
            _settingsService?.Reload();
            CaptureTargetWindow();

            bool willPostProcess = _settingsService?.CurrentSettings.IsPostProcessingEnabled ?? true;
            int micIndex = _settingsService?.CurrentSettings.SelectedMicrophoneIndex ?? 0;

            _isRecording = true;

            // Audio FIRST so the first syllable isn't lost to screenshot latency.
            _audioRecorder?.StartRecording(micIndex);

            // Context capture runs concurrently while the user speaks; it uses the
            // HWND captured at chord time so context and paste target stay consistent.
            if (willPostProcess)
            {
                var handle = _targetWindowHandle;
                var capture = _screenCapture;
                _contextTask = Task.Run(() =>
                {
                    try
                    {
                        (string Title, string? Screenshot) result =
                            (capture?.GetWindowTitle(handle) ?? "", capture?.CaptureWindowAsBase64(handle));
                        return result;
                    }
                    catch (Exception ex)
                    {
                        LogService.Write(ex, "Context capture failed");
                        (string Title, string? Screenshot) empty = ("", null);
                        return empty;
                    }
                });
            }
            else
            {
                _contextTask = null;
            }

            Dispatcher.Invoke(() =>
            {
                _overlay = new RecordingOverlay(_targetWindowHandle);
                _overlay.Show();
            });
            RefreshTrayToolTip();
        }
        catch (Exception ex)
        {
            _isRecording = false;
            _contextTask = null;
            LogService.Write(ex, "Failed to start recording");
            CloseOverlayOnUi();
        }
    }

    private void CloseOverlay()
    {
        try
        {
            _overlay?.Close();
        }
        catch { }
        finally
        {
            _overlay = null;
        }
    }

    private void CloseOverlayOnUi()
    {
        try { Dispatcher.Invoke(CloseOverlay); } catch { _overlay = null; }
    }

    private async void StopRecordingFlow()
    {
        if (!_isRecording) return;
        _isRecording = false;
        _isTranscribing = true;

        string? audioPath = null;
        try
        {
            Dispatcher.Invoke(() => _overlay?.SetStatus("Transcribing..."));

            audioPath = _audioRecorder?.StopRecording();

            if (string.IsNullOrEmpty(audioPath) || !File.Exists(audioPath) || new FileInfo(audioPath).Length < 2000)
            {
                LogService.Write("Recording too short or missing audio file; skipping transcription");
                return;
            }

            string? apiKey = _credentialService?.GetApiKey();
            if (string.IsNullOrEmpty(apiKey))
            {
                LogService.Write("Dictation attempted with no Groq API key configured");
                CloseOverlayOnUi();
                OpenSettings();
                return;
            }

            // Context collected while speaking (if post-processing is enabled).
            string contextSummary = "";
            string? screenshotBase64 = null;
            if (_contextTask != null)
            {
                try { (contextSummary, screenshotBase64) = await _contextTask; }
                catch (Exception ex) { LogService.Write(ex, "Context capture task failed"); }
                _contextTask = null;
            }

            var groqClient = new GroqClient(apiKey);

            // 1. Transcribe (throws GroqException on auth/rate-limit/network errors)
            string rawTranscript = await groqClient.TranscribeAsync(audioPath);
            LogService.Write($"Raw transcript: {rawTranscript}");

            if (string.IsNullOrWhiteSpace(rawTranscript))
            {
                LogService.Write("Whisper returned no speech");
                return;
            }

            // 2. Post-process, falling back to the raw transcript on failure (parity with Mac)
            string finalTranscript = rawTranscript;
            if (_settingsService?.CurrentSettings.IsPostProcessingEnabled == true)
            {
                Dispatcher.Invoke(() => _overlay?.SetStatus("Processing..."));
                try
                {
                    finalTranscript = await groqClient.PostProcessAsync(
                        rawTranscript,
                        contextSummary,
                        screenshotBase64,
                        _settingsService?.CurrentSettings.CustomVocabulary ?? "");
                }
                catch (GroqException ex)
                {
                    LogService.Write(ex, "Post-processing failed, using raw transcript");
                    finalTranscript = rawTranscript;
                }
            }
            LogService.Write($"Final transcript: {finalTranscript}");

            // Close overlay BEFORE pasting to ensure focus returns to target app
            CloseOverlayOnUi();
            await Task.Delay(150);

            // 3. Paste
            if (!string.IsNullOrEmpty(finalTranscript) && _textInjector != null)
            {
                await _textInjector.PasteTextAsync(finalTranscript, _targetWindowHandle, _targetProcessId);
            }
        }
        catch (GroqException ex)
        {
            LogService.Write(ex, "Transcription failed");
            try { Dispatcher.Invoke(() => _overlay?.SetStatus("Error")); } catch { }
            try { await Task.Delay(900); } catch { }
        }
        catch (Exception ex)
        {
            LogService.Write(ex, "Recording pipeline failed");
            try { Dispatcher.Invoke(() => _overlay?.SetStatus("Error")); } catch { }
            try { await Task.Delay(900); } catch { }
        }
        finally
        {
            _isTranscribing = false;
            _contextTask = null;
            CloseOverlayOnUi();
            _targetWindowHandle = IntPtr.Zero;
            _targetProcessId = 0;
            if (!string.IsNullOrEmpty(audioPath) && File.Exists(audioPath))
            {
                try { File.Delete(audioPath); } catch { }
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _keyboardHook?.Dispose();
        _audioRecorder?.Dispose();
        _notifyIcon?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
