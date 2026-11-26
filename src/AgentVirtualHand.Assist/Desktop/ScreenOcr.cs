using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>Linia tekstu rozpoznana na ekranie; ramki slow we wspolrzednych ekranu.</summary>
internal sealed record OcrLine(string Text, int X, int Y, int Width, int Height, IReadOnlyList<OcrWord> Words);

internal sealed record OcrWord(string Text, int X, int Y, int Width, int Height);

/// <summary>
/// OCR wbudowany w Windows 10+ (Windows.Media.Ocr) - zero dodatkowych bibliotek. Silnik WinRT wolamy
/// przez Windows PowerShell 5.1, ktory umie ladowac typy WinRT; kosztuje to ~1-3 s na wywolanie, wiec
/// to sciezka zapasowa dla aplikacji bez UI Automation (gry, pulpity zdalne, czesc Electrona/Javy).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ScreenOcr
{
    // Silnik OCR odrzuca wieksze obrazy (OcrEngine.MaxImageDimension).
    private const int MaxSide = 2600;

    private const string Script = """
        param([string]$Path)
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
        function Await($op, [Type]$type) {
            $task = $asTask.MakeGenericMethod($type).Invoke($null, @($op))
            $null = $task.Wait(-1)
            $task.Result
        }
        $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType = WindowsRuntime]
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
        $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Path)) ([Windows.Storage.StorageFile])
        $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
        $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
        if ($null -eq $engine) { throw 'No OCR language is installed on this machine.' }
        $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
        $lines = @(foreach ($line in $result.Lines) {
            [pscustomobject]@{ t = $line.Text; w = @(foreach ($word in $line.Words) {
                $r = $word.BoundingRect
                [pscustomobject]@{ t = $word.Text; x = $r.X; y = $r.Y; w = $r.Width; h = $r.Height } }) } })
        $stream.Dispose()
        ConvertTo-Json -InputObject $lines -Depth 5 -Compress
        """;

    public static async Task<List<OcrLine>> RecognizeAsync(SKBitmap image, ShotFrame frame, CancellationToken ct)
    {
        // Duzy ekran zmniejszamy do limitu silnika; wspolrzedne i tak przeliczamy na ekran przez ramke.
        var dir = Directory.CreateTempSubdirectory("avh-");
        try
        {
            var png = Path.Combine(dir.FullName, "shot.png");
            var script = Path.Combine(dir.FullName, "ocr.ps1");
            var toEncode = image;
            if (Math.Max(image.Width, image.Height) > MaxSide) toEncode = ScreenCapture.Fit(image.Copy(), MaxSide);
            var ocrFrame = frame with { Width = toEncode.Width, Height = toEncode.Height };
            try { await File.WriteAllBytesAsync(png, ScreenCapture.Encode(toEncode, "png", 100), ct); }
            finally { if (!ReferenceEquals(toEncode, image)) toEncode.Dispose(); }
            await File.WriteAllTextAsync(script, Script, new UTF8Encoding(true), ct); // BOM: PS 5.1 czyta skrypt bez BOM jako ANSI

            var json = await RunAsync(script, png, ct);
            return Parse(json, ocrFrame);
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { /* sprzatanie best-effort */ }
        }
    }

    /// <summary>
    /// Najkrotszy ciag slow zawierajacy szukany tekst (bez rozrozniania wielkosci liter).
    /// Zwraca ramke na ekranie albo null.
    /// </summary>
    public static (OcrLine Line, RECT Bounds)? FindText(IReadOnlyList<OcrLine> lines, string needle, int index = 0)
    {
        var hits = new List<(OcrLine, RECT, int)>();
        foreach (var line in lines)
        {
            if (!line.Text.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
            (RECT Rect, int Span)? best = null;
            for (var i = 0; i < line.Words.Count; i++)
            {
                var joined = new StringBuilder();
                for (var j = i; j < line.Words.Count; j++)
                {
                    if (j > i) joined.Append(' ');
                    joined.Append(line.Words[j].Text);
                    if (!joined.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                    if (best is null || j - i < best.Value.Span) best = (Union(line.Words, i, j), j - i);
                    break;
                }
            }
            // Slowa w jezykach bez spacji (CJK) skleja sie inaczej - wtedy cala linia.
            hits.Add((line, best?.Rect ?? new RECT { Left = line.X, Top = line.Y, Right = line.X + line.Width, Bottom = line.Y + line.Height }, 0));
        }
        return index >= 0 && index < hits.Count ? (hits[index].Item1, hits[index].Item2) : null;
    }

    private static RECT Union(IReadOnlyList<OcrWord> words, int from, int to)
    {
        var span = words.Skip(from).Take(to - from + 1).ToList();
        return new RECT
        {
            Left = span.Min(w => w.X), Top = span.Min(w => w.Y),
            Right = span.Max(w => w.X + w.Width), Bottom = span.Max(w => w.Y + w.Height),
        };
    }

    private static async Task<string> RunAsync(string script, string png, CancellationToken ct)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, png })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new DesktopException(500, "Could not start PowerShell for OCR.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new DesktopException(500, "OCR failed: " + FirstLine(await stderr));
            return await stdout;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            ct.ThrowIfCancellationRequested();
            throw new DesktopException(504, "OCR took too long.");
        }
    }

    private static List<OcrLine> Parse(string json, ShotFrame frame)
    {
        json = json.Trim();
        if (json.Length == 0) return [];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];

        var lines = new List<OcrLine>();
        foreach (var item in items)
        {
            var words = new List<OcrWord>();
            if (item.TryGetProperty("w", out var w))
            {
                var list = w.ValueKind == JsonValueKind.Array ? w.EnumerateArray().ToList() : [w];
                foreach (var word in list)
                {
                    var leftEdge = word.GetProperty("x").GetDouble();
                    var topEdge = word.GetProperty("y").GetDouble();
                    var (x, y) = frame.ToScreen(leftEdge, topEdge);
                    var (x2, y2) = frame.ToScreen(leftEdge + word.GetProperty("w").GetDouble(),
                        topEdge + word.GetProperty("h").GetDouble());
                    words.Add(new OcrWord(word.GetProperty("t").GetString() ?? "", x, y, x2 - x, y2 - y));
                }
            }
            if (words.Count == 0) continue;
            var left = words.Min(v => v.X);
            var top = words.Min(v => v.Y);
            lines.Add(new OcrLine(item.GetProperty("t").GetString() ?? "", left, top,
                words.Max(v => v.X + v.Width) - left, words.Max(v => v.Y + v.Height) - top, words));
        }
        return lines;
    }

    private static string FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unknown error";
}
