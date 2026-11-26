using System.Runtime.Versioning;
using SkiaSharp;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>
/// Jak obraz ma sie do ekranu: piksel (x, y) obrazu to punkt (Left + x / ScaleX, Top + y / ScaleY) na
/// pulpicie. Zapamietywane per klient, zeby mogl klikac we wspolrzedne z ostatniego zrzutu.
/// </summary>
internal sealed record ShotFrame(int Left, int Top, int ScreenWidth, int ScreenHeight, int Width, int Height)
{
    public double ScaleX => (double)Width / ScreenWidth;
    public double ScaleY => (double)Height / ScreenHeight;

    public (int X, int Y) ToScreen(double x, double y)
        => ((int)Math.Round(Left + x / ScaleX), (int)Math.Round(Top + y / ScaleY));

    public (float X, float Y, float W, float H) ToImage(RECT r)
        => ((float)(((double)r.Left - Left) * ScaleX), (float)(((double)r.Top - Top) * ScaleY),
            (float)(((double)r.Right - r.Left) * ScaleX), (float)(((double)r.Bottom - r.Top) * ScaleY));
}

/// <summary>Kontrolka zaznaczona na zrzucie: numer na obrazie = ref do /api/ui/act.</summary>
internal sealed record ShotMark(int Ref, RECT Bounds);

[SupportedOSPlatform("windows")]
internal static class ScreenCapture
{
    private const int MaxCaptureDimension = 16_384;
    private const int MaxCapturePixels = 32 * 1024 * 1024;

    /// <summary>Kopiuje prostokat pulpitu (wspolrzedne fizyczne) do bitmapy. CAPTUREBLT lapie tez okna warstwowe.</summary>
    public static SKBitmap Capture(RECT area)
    {
        var areaWidth = (long)area.Right - area.Left;
        var areaHeight = (long)area.Bottom - area.Top;
        if (areaWidth <= 0 || areaHeight <= 0) throw new DesktopException(400, "The area to capture is empty.");
        if (areaWidth > MaxCaptureDimension || areaHeight > MaxCaptureDimension || areaWidth * areaHeight > MaxCapturePixels)
            throw new DesktopException(400, "The capture area is too large. Select a smaller region, window or monitor.");
        var width = (int)areaWidth;
        var height = (int)areaHeight;

        var screen = Native.GetDC(IntPtr.Zero);
        var memory = Native.CreateCompatibleDC(screen);
        var bitmap = Native.CreateCompatibleBitmap(screen, width, height);
        SKBitmap? result = null;
        try
        {
            if (screen == IntPtr.Zero || memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new DesktopException(409, "Windows could not allocate the screen capture resources.");
            result = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            if (result.GetPixels() == IntPtr.Zero)
                throw new DesktopException(409, "Could not allocate the screen capture pixels.");
            var old = Native.SelectObject(memory, bitmap);
            var copied = Native.BitBlt(memory, 0, 0, width, height, screen, area.Left, area.Top, Native.SRCCOPY | Native.CAPTUREBLT);
            Native.SelectObject(memory, old); // GetDIBits wymaga bitmapy odpietej od DC
            if (!copied) throw new DesktopException(409, "The screen cannot be captured right now (locked screen or a UAC prompt?).");

            var header = new Native.BITMAPINFOHEADER
            {
                biSize = 40, biWidth = width, biHeight = -height, // ujemna wysokosc = wiersze od gory
                biPlanes = 1, biBitCount = 32, biCompression = 0,
            };
            if (Native.GetDIBits(memory, bitmap, 0, (uint)height, result.GetPixels(), ref header, 0) == 0)
                throw new DesktopException(500, "Reading the captured pixels failed.");
            return result;
        }
        catch
        {
            result?.Dispose();
            throw;
        }
        finally
        {
            Native.DeleteObject(bitmap);
            Native.DeleteDC(memory);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>Zmniejsza obraz tak, by dluzszy bok nie przekraczal 'maxSide' (nigdy nie powieksza).</summary>
    public static SKBitmap Fit(SKBitmap source, int maxSide)
    {
        var longest = Math.Max(source.Width, source.Height);
        if (maxSide <= 0 || longest <= maxSide) return source;

        var scale = (double)maxSide / longest;
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var resized = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(resized))
        using (var image = SKImage.FromBitmap(source))
            canvas.DrawImage(image, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        source.Dispose();
        return resized;
    }

    /// <summary>Ramki z numerami na kontrolkach - agent patrzy na obraz i mowi "kliknij 17".</summary>
    public static void DrawMarks(SKBitmap image, ShotFrame frame, IReadOnlyList<ShotMark> marks)
    {
        using var canvas = new SKCanvas(image);
        using var box = new SKPaint { Color = new SKColor(230, 30, 90), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        using var tag = new SKPaint { Color = new SKColor(230, 30, 90, 225), Style = SKPaintStyle.Fill };
        using var ink = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 11);

        foreach (var mark in marks)
        {
            var (x, y, w, h) = frame.ToImage(mark.Bounds);
            if (w < 2 || h < 2 || x + w < 0 || y + h < 0 || x > image.Width || y > image.Height) continue;
            canvas.DrawRect(x, y, w, h, box);

            var label = mark.Ref.ToString();
            var width = font.MeasureText(label) + 4;
            var top = y >= 13 ? y - 13 : y; // nad ramka, a przy gornej krawedzi - w srodku
            canvas.DrawRect(x, top, width, 13, tag);
            canvas.DrawText(label, x + 2, top + 10.5f, SKTextAlign.Left, font, ink);
        }
    }

    public static byte[] Encode(SKBitmap image, string format, int quality)
    {
        using var img = SKImage.FromBitmap(image);
        using var data = format == "png"
            ? img.Encode(SKEncodedImageFormat.Png, 100)
            : img.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 20, 95));
        return data.ToArray();
    }
}

/// <summary>Blad z gotowym kodem HTTP i komunikatem dla klienta.</summary>
internal sealed class DesktopException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
