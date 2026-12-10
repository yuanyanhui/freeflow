using System;
using System.IO;
using NAudio.Wave;

namespace FreeFlow.Services;

public class AudioRecorderService : IDisposable
{
    private readonly object _sync = new();
    private WaveInEvent? _waveIn;
    private WaveFileWriter? _writer;
    private EventHandler<DataAvailableEventArgs>? _dataHandler;
    private string? _tempFilePath;

    public float CurrentLevel { get; private set; }
    public event Action<float>? OnLevelChanged;

    public void StartRecording(int deviceNumber = 0)
    {
        var previousFile = StopRecording();
        if (!string.IsNullOrEmpty(previousFile))
        {
            try { File.Delete(previousFile); } catch { }
        }

        int deviceCount = WaveIn.DeviceCount;
        if (deviceCount == 0)
        {
            throw new InvalidOperationException("No microphone input device is available. Check Windows Settings > Sound > Input.");
        }

        // Clamp stale indices (device unplugged since selection) instead of crashing.
        int device = deviceNumber >= 0 && deviceNumber < deviceCount ? deviceNumber : 0;

        _tempFilePath = Path.Combine(Path.GetTempPath(), $"freeflow_{Guid.NewGuid()}.wav");

        Exception? lastError = null;
        foreach (int sampleRate in new[] { 44100, 48000, 16000 })
        {
            WaveInEvent? candidate = null;
            WaveFileWriter? writer = null;
            EventHandler<DataAvailableEventArgs>? handler = null;
            try
            {
                candidate = new WaveInEvent
                {
                    DeviceNumber = device,
                    WaveFormat = new WaveFormat(sampleRate, 16, 1) // 16-bit mono
                };
                writer = new WaveFileWriter(_tempFilePath, candidate.WaveFormat);
                var capturedWriter = writer;
                handler = (s, e) => OnDataAvailable(capturedWriter, e);
                candidate.DataAvailable += handler;
                candidate.StartRecording();

                _waveIn = candidate;
                _writer = writer;
                _dataHandler = handler;
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                LogService.Write(ex, $"Mic start failed at {sampleRate}Hz, trying next format");
                if (candidate != null && handler != null) candidate.DataAvailable -= handler;
                candidate?.Dispose();
                writer?.Dispose();
                _waveIn = null;
                _writer = null;
                _dataHandler = null;
                try { File.Delete(_tempFilePath); } catch { }
            }
        }

        throw new InvalidOperationException(
            "Failed to start the selected microphone. Try a different input device in Settings.", lastError);
    }

    private void OnDataAvailable(WaveFileWriter writer, DataAvailableEventArgs e)
    {
        try
        {
            lock (_sync)
            {
                writer.Write(e.Buffer, 0, e.BytesRecorded);
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        // RMS/peak level for visual feedback, assuming 16-bit samples.
        float max = 0;
        for (int i = 0; i + 1 < e.BytesRecorded && i + 1 < e.Buffer.Length; i += 2)
        {
            short sample = (short)((e.Buffer[i + 1] << 8) | e.Buffer[i]);
            float sample32 = sample / 32768f;
            if (sample32 < 0) sample32 = -sample32;
            if (sample32 > max) max = sample32;
        }
        CurrentLevel = max;
        OnLevelChanged?.Invoke(max);
    }

    public string? StopRecording()
    {
        var waveIn = _waveIn;
        var writer = _writer;
        var handler = _dataHandler;
        _waveIn = null;
        _writer = null;
        _dataHandler = null;

        if (waveIn != null)
        {
            if (handler != null) waveIn.DataAvailable -= handler;
            try { waveIn.StopRecording(); } catch { }
            waveIn.Dispose();
        }

        if (writer != null)
        {
            lock (_sync)
            {
                writer.Dispose();
            }
        }

        CurrentLevel = 0;
        return _tempFilePath;
    }

    public void Dispose()
    {
        try { StopRecording(); } catch { }
    }

    public static WaveInCapabilities[] GetInputDevices()
    {
        int count = WaveIn.DeviceCount;
        var devices = new WaveInCapabilities[count];
        for (int i = 0; i < count; i++)
        {
            devices[i] = WaveIn.GetCapabilities(i);
        }
        return devices;
    }
}
