namespace ScreenText;

/// <summary>Slowo z OCR; ramka w pikselach ekranu (0,0 = lewy gorny rog zrzutu).</summary>
public sealed record TextWord(string Text, double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>Linia tekstu = slowa w jednym wierszu (tak, jak je zwraca silnik OCR).</summary>
public sealed record TextLine(IReadOnlyList<TextWord> Words)
{
    public double X => Words.Min(w => w.X);
    public double Y => Words.Min(w => w.Y);
    public double Right => Words.Max(w => w.Right);
    public double Bottom => Words.Max(w => w.Bottom);
    public double CenterY => (Y + Bottom) / 2;
    public string Text => string.Join(' ', Words.Select(w => w.Text));
}

/// <summary>Dodatkowy znacznik na siatce, np. ref kontrolki UI Automation: "[17]" w lewym gornym rogu ramki.</summary>
public sealed record ScreenMark(string Label, double X, double Y, double Width, double Height);

/// <summary>
/// Obraz w odcieniach szarosci (1 bajt na piksel). Moze miec inna rozdzielczosc niz ekran -
/// renderer przelicza skale. Sluzy tylko do wykrycia ramek/linii i "grafiki" (ikony, zdjecia).
/// </summary>
public sealed class GrayImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public GrayImage(int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (pixels.Length < (long)width * height) throw new ArgumentException("Pixel buffer is too small.", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public byte this[int x, int y] => Pixels[y * Width + x];

    /// <summary>BGRA32 (GDI, SoftwareBitmap Bgra8) -> luminancja Rec.601.</summary>
    public static GrayImage FromBgra32(ReadOnlySpan<byte> bgra, int width, int height, int stride = 0)
    {
        if (stride == 0) stride = width * 4;
        var gray = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * stride, width * 4);
            for (var x = 0; x < width; x++)
            {
                var p = x * 4;
                gray[y * width + x] = (byte)((row[p] * 29 + row[p + 1] * 150 + row[p + 2] * 77) >> 8);
            }
        }
        return new GrayImage(width, height, gray);
    }
}

/// <summary>Wszystko, co wiemy o ekranie: wymiary, tekst, opcjonalnie piksele i znaczniki.</summary>
public sealed record ScreenSnapshot(
    int Width,
    int Height,
    IReadOnlyList<TextLine> Lines,
    GrayImage? Image = null,
    IReadOnlyList<ScreenMark>? Marks = null);

public enum BackgroundMode
{
    /// <summary>Sam tekst na pustym tle.</summary>
    None,
    /// <summary>Tekst + ramki/linie (-, |, +) + plamy grafiki (:). Domyslnie.</summary>
    Outline,
    /// <summary>Jak Outline, plus cieniowanie obszarow rozniacych sie jasnoscia od tla.</summary>
    Shade,
}

public sealed record AsciiOptions
{
    /// <summary>Liczba kolumn. Null = dobierz tak, by komorka miala szerokosc typowej litery na ekranie.</summary>
    public int? Columns { get; init; }
    public int MinColumns { get; init; } = 60;
    public int MaxColumns { get; init; } = 320;

    /// <summary>
    /// Wysokosc komorki / szerokosc komorki. Znak w terminalu/monospace jest ~2x wyzszy niz szerszy,
    /// wiec przy 2.0 siatka wyswietlona czcionka stala ma proporcje ekranu.
    /// </summary>
    public double CellAspect { get; init; } = 2.0;

    public BackgroundMode Background { get; init; } = BackgroundMode.Outline;

    /// <summary>Minimalna roznica jasnosci sasiednich pikseli, ktora liczy sie jako krawedz.</summary>
    public int EdgeThreshold { get; init; } = 28;

    /// <summary>Jaka czesc komorki musi pokryc jedna ciagla krawedz, by narysowac linie.</summary>
    public double LineCoverage { get; init; } = 0.7;

    /// <summary>Najkrotsza linia pozioma (w komorkach); krotsze odcinki to zwykle podkreslenia i ikony.</summary>
    public int MinHorizontalCells { get; init; } = 3;

    /// <summary>Odchylenie jasnosci w komorce, powyzej ktorego (bez tekstu) uznajemy ja za grafike.</summary>
    public double GraphicDeviation { get; init; } = 38;

    public char GraphicChar { get; init; } = ':';

    /// <summary>Linijka z numerami kolumn u gory i numerami wierszy z lewej.</summary>
    public bool Ruler { get; init; } = true;

    /// <summary>Wiersz opisu: rozmiar ekranu, siatki i wzor przeliczenia komorki na piksel.</summary>
    public bool Header { get; init; } = true;
}
