using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FreeFlow.Views;

public partial class RecordingOverlay : Window
{
    private readonly List<Border> _bars = new();
    private static readonly double[] BarMultipliers = { 0.35, 0.55, 0.75, 0.9, 1.0, 0.9, 0.75, 0.55, 0.35 };

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public RecordingOverlay(IntPtr targetWindow = default)
    {
        InitializeComponent();

        // Build the 9-bar waveform (mirrors the Mac overlay's bar multipliers).
        for (int i = 0; i < BarMultipliers.Length; i++)
        {
            var bar = new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Brushes.White,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _bars.Add(bar);
            WaveformPanel.Children.Add(bar);
        }

        PositionOnActiveMonitor(targetWindow);
    }

    /// <summary>Center on the monitor containing the target window (not always the primary).</summary>
    private void PositionOnActiveMonitor(IntPtr targetWindow)
    {
        const uint MONITOR_DEFAULTTONEAREST = 2;

        try
        {
            IntPtr monitor = targetWindow != IntPtr.Zero
                ? MonitorFromWindow(targetWindow, MONITOR_DEFAULTTONEAREST)
                : IntPtr.Zero;

            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf(typeof(MONITORINFO)) };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                int workWidth = info.rcWork.Right - info.rcWork.Left;
                this.Left = info.rcWork.Left + (workWidth - this.Width) / 2.0;
                this.Top = info.rcWork.Top + 10;
                return;
            }
        }
        catch { }

        this.Left = (SystemParameters.PrimaryScreenWidth - this.Width) / 2;
        this.Top = 10;
    }

    public void SetLevel(float level)
    {
        for (int i = 0; i < _bars.Count; i++)
        {
            double amplitude = Math.Min(level * BarMultipliers[i], 1.0);
            _bars[i].Height = 4 + 16 * amplitude;
        }
    }

    public void SetStatus(string status)
    {
        StatusText.Text = status;
        WaveformPanel.Visibility = status == "Recording..." ? Visibility.Visible : Visibility.Collapsed;
    }
}
