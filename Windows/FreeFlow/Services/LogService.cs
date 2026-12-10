using System;
using System.IO;

namespace FreeFlow.Services;

/// <summary>
/// Minimal append-only file logger (Release-visible replacement for Debug.WriteLine).
/// Writes to %APPDATA%\FreeFlow\freeflow.log; truncates once past ~1 MB.
/// All failures are swallowed — logging must never crash the tray app.
/// </summary>
public static class LogService
{
    private static readonly object _lock = new();
    private static readonly string _logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FreeFlow", "freeflow.log");

    public static string LogPath => _logPath;

    public static void Write(string message)
    {
        try
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 1_000_000)
                {
                    File.WriteAllText(_logPath, "");
                }

                File.AppendAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static void Write(Exception ex, string context)
    {
        Write($"{context}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}");
    }
}
