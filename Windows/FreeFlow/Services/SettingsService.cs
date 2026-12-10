using System;
using System.IO;
using Newtonsoft.Json;

namespace FreeFlow.Services;

public class Settings
{
    public string CustomVocabulary { get; set; } = "";
    public int SelectedMicrophoneIndex { get; set; } = 0;

    /// <summary>Defaults to true, matching the Mac app (context-aware cleanup is the flagship feature).</summary>
    public bool IsPostProcessingEnabled { get; set; } = true;

    /// <summary>"winj" (default chord), "rightalt", "capslock", or "f9".</summary>
    public string Hotkey { get; set; } = "winj";
}

/// <summary>
/// Single shared instance owned by App and passed into SettingsWindow, so edits
/// take effect immediately. Persists atomically and tolerates a corrupt file.
/// </summary>
public class SettingsService
{
    private readonly string _filePath;
    public Settings CurrentSettings { get; private set; }

    /// <summary>Raised after Save() so listeners (e.g. tray tooltip) can refresh.</summary>
    public event Action? Saved;

    public SettingsService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var folder = Path.Combine(appData, "FreeFlow");
        Directory.CreateDirectory(folder);
        _filePath = Path.Combine(folder, "settings.json");
        CurrentSettings = Load();
    }

    public Settings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                return JsonConvert.DeserializeObject<Settings>(json) ?? new Settings();
            }
        }
        catch (Exception ex)
        {
            // A hand-edited/corrupt file must not prevent startup.
            LogService.Write(ex, "Failed to load settings.json, using defaults");
        }
        return new Settings();
    }

    /// <summary>Re-reads from disk (e.g. manual edits) and replaces the in-memory copy.</summary>
    public Settings Reload()
    {
        CurrentSettings = Load();
        return CurrentSettings;
    }

    public void Save()
    {
        var json = JsonConvert.SerializeObject(CurrentSettings, Formatting.Indented);
        var tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _filePath, overwrite: true);
        Saved?.Invoke();
    }
}
