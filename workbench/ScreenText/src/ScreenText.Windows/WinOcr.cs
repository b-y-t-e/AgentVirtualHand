using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace ScreenText.Windows;

/// <summary>
/// Wbudowany OCR Windows 10+ (Windows.Media.Ocr), wolany wprost przez CsWinRT - bez PowerShella,
/// bez dodatkowych bibliotek. Ramki slow wracaja w pikselach podanej klatki.
/// </summary>
public static class WinOcr
{
    /// <summary>
    /// Male litery (ok. 7-9 px wysokosci przy 100% skali) silnik czesto gubi; powiekszenie 2x wyraznie
    /// pomaga, o ile miescimy sie w MaxImageDimension.
    /// </summary>
    public static async Task<List<TextLine>> RecognizeAsync(BgraFrame frame, string? language = null, double upscale = 2.0)
    {
        var engine = (language is null
            ? OcrEngine.TryCreateFromUserProfileLanguages()
            : OcrEngine.TryCreateFromLanguage(new Language(language)))
            ?? throw new InvalidOperationException("No OCR language is installed on this machine.");

        var limit = (double)OcrEngine.MaxImageDimension;
        var scale = Math.Min(upscale, limit / Math.Max(frame.Width, frame.Height));
        var input = Math.Abs(scale - 1) < 0.01 ? frame : Resize(frame, scale);
        scale = (double)input.Width / frame.Width;

        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(input.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            input.Width, input.Height, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap);

        var lines = new List<TextLine>();
        foreach (var line in result.Lines)
        {
            var words = line.Words
                .Select(w => new TextWord(w.Text, w.BoundingRect.X / scale, w.BoundingRect.Y / scale,
                    w.BoundingRect.Width / scale, w.BoundingRect.Height / scale))
                .ToList();
            if (words.Count > 0) lines.Add(new TextLine(words));
        }
        return lines;
    }

    /// <summary>PNG/JPEG/BMP z dysku -> BGRA32 (dekoder WIC przez WinRT).</summary>
    public static async Task<BgraFrame> LoadImageAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var stream = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return new BgraFrame(bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    /// <summary>Skalowanie dwuliniowe (wystarczy do OCR; bez zaleznosci od SkiaSharp/System.Drawing).</summary>
    internal static BgraFrame Resize(BgraFrame src, double scale)
    {
        var w = Math.Max(1, (int)Math.Round(src.Width * scale));
        var h = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new byte[w * h * 4];
        var fx = (double)src.Width / w;
        var fy = (double)src.Height / h;
        Parallel.For(0, h, y =>
        {
            var sy = Math.Clamp((y + 0.5) * fy - 0.5, 0, src.Height - 1);
            var y0 = (int)sy; var y1 = Math.Min(y0 + 1, src.Height - 1); var ty = sy - y0;
            for (var x = 0; x < w; x++)
            {
                var sx = Math.Clamp((x + 0.5) * fx - 0.5, 0, src.Width - 1);
                var x0 = (int)sx; var x1 = Math.Min(x0 + 1, src.Width - 1); var tx = sx - x0;
                for (var k = 0; k < 4; k++)
                {
                    double a = src.Pixels[(y0 * src.Width + x0) * 4 + k], b = src.Pixels[(y0 * src.Width + x1) * 4 + k];
                    double c = src.Pixels[(y1 * src.Width + x0) * 4 + k], d = src.Pixels[(y1 * src.Width + x1) * 4 + k];
                    dst[(y * w + x) * 4 + k] = (byte)Math.Round((a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty);
                }
            }
        });
        return new BgraFrame(w, h, dst);
    }
}

/// <summary>Jedno wywolanie: zrzut ekranu (albo plik) -> OCR -> siatka ASCII.</summary>
public static class DesktopAscii
{
    public static async Task<AsciiScreen> CaptureAsync(AsciiOptions? options = null, string? language = null)
        => await FromFrameAsync(ScreenGrabber.CapturePrimary(), options, language);

    public static async Task<AsciiScreen> FromImageFileAsync(string path, AsciiOptions? options = null, string? language = null)
        => await FromFrameAsync(await WinOcr.LoadImageAsync(path), options, language);

    public static async Task<AsciiScreen> FromFrameAsync(BgraFrame frame, AsciiOptions? options = null, string? language = null,
        IReadOnlyList<ScreenMark>? marks = null)
    {
        var lines = await WinOcr.RecognizeAsync(frame, language);
        return AsciiRenderer.Render(new ScreenSnapshot(frame.Width, frame.Height, lines, frame.ToGray(), marks), options);
    }
}
