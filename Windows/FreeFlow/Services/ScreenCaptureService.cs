using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace FreeFlow.Services;

public class ScreenCaptureService
{
    // Parity with macOS AppContextService: cap the long edge and encoded size
    // so a 4K window doesn't produce a multi-megabyte request payload.
    private const int PrimaryMaxDimension = 1024;
    private const int MaxBase64Length = 500_000;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    public string GetActiveWindowTitle()
    {
        return GetWindowTitle(GetForegroundWindow());
    }

    public string GetWindowTitle(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return "";

        var title = new StringBuilder(512);
        GetWindowText(handle, title, title.Capacity);
        return title.ToString();
    }

    public byte[]? CaptureActiveWindow()
    {
        return CaptureWindow(GetForegroundWindow());
    }

    public string? CaptureActiveWindowAsBase64()
    {
        return CaptureWindowAsBase64(GetForegroundWindow());
    }

    public byte[]? CaptureWindow(IntPtr handle)
    {
        using var bitmap = CaptureWindowBitmap(handle);
        if (bitmap == null) return null;
        return EncodeJpeg(bitmap, PrimaryMaxDimension, quality: 60);
    }

    public string? CaptureWindowAsBase64(IntPtr handle)
    {
        using var bitmap = CaptureWindowBitmap(handle);
        if (bitmap == null) return null;

        // Step down resolution/quality (like macOS) until the payload fits the budget.
        var attempts = new[]
        {
            (PrimaryMaxDimension, 60),
            (PrimaryMaxDimension, 40),
            (768, 40),
            (512, 30),
        };

        byte[]? lastBytes = null;
        foreach (var (maxDimension, quality) in attempts)
        {
            lastBytes = EncodeJpeg(bitmap, maxDimension, quality);
            if (lastBytes == null) return null;

            var base64 = Convert.ToBase64String(lastBytes);
            if (base64.Length <= MaxBase64Length) return base64;
        }

        return lastBytes == null ? null : Convert.ToBase64String(lastBytes);
    }

    private static Bitmap? CaptureWindowBitmap(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return null;
        if (!GetWindowRect(handle, out var rect)) return null;

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;

        var bitmap = new Bitmap(width, height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(width, height));
        }
        return bitmap;
    }

    private static byte[]? EncodeJpeg(Bitmap source, int maxDimension, int quality)
    {
        Bitmap? toEncode = source;
        Bitmap? scaled = null;

        try
        {
            if (source.Width > maxDimension || source.Height > maxDimension)
            {
                double scale = Math.Min((double)maxDimension / source.Width, (double)maxDimension / source.Height);
                int newWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
                int newHeight = Math.Max(1, (int)Math.Round(source.Height * scale));

                scaled = new Bitmap(newWidth, newHeight);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(source, 0, 0, newWidth, newHeight);
                }
                toEncode = scaled;
            }

            var encoder = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
            if (encoder == null) return null;

            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);

            using var ms = new MemoryStream();
            toEncode.Save(ms, encoder, parameters);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            LogService.Write(ex, "Screenshot JPEG encode failed");
            return null;
        }
        finally
        {
            scaled?.Dispose();
        }
    }
}
