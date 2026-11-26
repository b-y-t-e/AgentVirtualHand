namespace ScreenText.Windows;

/// <summary>
/// Drugi, dokladniejszy OCR wybranych prostokatow: kazdy wycinek powiekszony, z rozciagnietym kontrastem
/// i odwrocony do ciemnego tekstu na jasnym tle (ciemne motywy), ulozony w jedna mozaike -> jedno wywolanie
/// silnika dla wszystkich. Czyta slaby tekst, ktory OCR calego ekranu pomija, i potwierdza (albo nie), ze
/// kontrolka zgloszona przez UIA jest naprawde widoczna.
/// </summary>
public static class RegionOcr
{
    private const int Gap = 28;          // biale pasy miedzy wycinkami - silnik nie skleja ich w jedna linie
    private const int MosaicWidth = 4000;
    private const int Padding = 3;

    /// <summary>Docelowa wysokosc wycinka w mozaice (px).</summary>
    public static double TargetHeight { get; set; } = 72;

    /// <summary>Slowa odczytane w kazdym prostokacie (we wspolrzednych klatki), indeks = indeks prostokata.</summary>
    public static async Task<List<TextLine>[]> RecognizeAsync(BgraFrame frame, GrayImage gray,
        IReadOnlyList<(double X, double Y, double Width, double Height)> regions, string? language = null, int maxRegions = 300)
    {
        var result = new List<TextLine>[regions.Count];
        for (var i = 0; i < result.Length; i++) result[i] = [];
        if (regions.Count == 0) return result;

        // Rozmieszczenie polkowe: wycinki w rzedach, rzad tak wysoki jak najwyzszy wycinek.
        var placed = new List<Placement>();
        int x = Gap, y = Gap, shelf = 0;
        var limit = (int)global::Windows.Media.Ocr.OcrEngine.MaxImageDimension;
        foreach (var i in Enumerable.Range(0, regions.Count).OrderBy(i => regions[i].Height).Take(maxRegions))
        {
            var r = regions[i];
            var sx = Math.Clamp((int)Math.Floor(r.X) - Padding, 0, gray.Width - 1);
            var sy = Math.Clamp((int)Math.Floor(r.Y) - Padding, 0, gray.Height - 1);
            var sw = Math.Clamp((int)Math.Ceiling(r.Width) + 2 * Padding, 1, gray.Width - sx);
            var sh = Math.Clamp((int)Math.Ceiling(r.Height) + 2 * Padding, 1, gray.Height - sy);
            // Silnik czyta pewniej duze litery: ramka ~70 px wysokosci (tekst z podkresleniami przy 36 px w ogole przepadal).
            var scale = Math.Clamp(TargetHeight / Math.Max(8, Math.Min(sh, 40)), 1.5, 8.0);
            var dw = (int)Math.Round(sw * scale);
            var dh = (int)Math.Round(sh * scale);
            if (dw > MosaicWidth - 2 * Gap) { scale = (MosaicWidth - 2.0 * Gap) / sw; dw = (int)(sw * scale); dh = (int)(sh * scale); }
            if (x + dw + Gap > MosaicWidth) { x = Gap; y += shelf + Gap; shelf = 0; }
            if (y + dh + Gap > limit) break;
            placed.Add(new Placement(i, sx, sy, sw, sh, x, y, dw, dh, scale));
            x += dw + Gap;
            shelf = Math.Max(shelf, dh);
        }
        if (placed.Count == 0) return result;

        var height = y + shelf + Gap;
        var pixels = new byte[MosaicWidth * height * 4];
        Array.Fill(pixels, (byte)255);
        foreach (var p in placed) Blit(gray, p, pixels, MosaicWidth);

        var mosaic = new BgraFrame(MosaicWidth, height, pixels);
        if (Environment.GetEnvironmentVariable("SCREENTEXT_DEBUG_MOSAIC") is { Length: > 0 } debugPath)
            await WinOcr.SavePngAsync(mosaic, debugPath);
        var lines = await WinOcr.RecognizeAsync(mosaic, language, upscale: 1.0);

        foreach (var line in lines)
        {
            // Slowa przypisujemy osobno - silnik moze skleic w linie wycinki stojace obok siebie.
            foreach (var group in line.Words.GroupBy(w => placed.FirstOrDefault(p => p.Contains(w.X + w.Width / 2, w.Y + w.Height / 2))))
            {
                if (group.Key is not { } p) continue;
                var words = group.Select(w => new TextWord(w.Text,
                    p.SrcX + (w.X - p.DstX) / p.Scale, p.SrcY + (w.Y - p.DstY) / p.Scale,
                    w.Width / p.Scale, w.Height / p.Scale)).ToList();
                result[p.Index].Add(new TextLine(words));
            }
        }
        return result;
    }

    /// <summary>Wycinek -> mozaika: skalowanie dwuliniowe, rozciagniecie kontrastu, ciemny tekst na jasnym tle.</summary>
    private static void Blit(GrayImage src, Placement p, byte[] dst, int dstWidth)
    {
        // Tlo = mediana ramki wycinka; ciemne tlo -> odwracamy.
        var border = new List<byte>();
        for (var i = 0; i < p.SrcW; i++) { border.Add(src[p.SrcX + i, p.SrcY]); border.Add(src[p.SrcX + i, p.SrcY + p.SrcH - 1]); }
        for (var j = 0; j < p.SrcH; j++) { border.Add(src[p.SrcX, p.SrcY + j]); border.Add(src[p.SrcX + p.SrcW - 1, p.SrcY + j]); }
        border.Sort();
        var background = border[border.Count / 2];
        var invert = background < 128;

        // Rozciagniecie po percentylach 1%-99%: pojedyncza jasna krawedz (ramka zaznaczenia) nie zjada kontrastu.
        var histogram = new int[256];
        for (var j = 0; j < p.SrcH; j++)
            for (var i = 0; i < p.SrcW; i++) histogram[src[p.SrcX + i, p.SrcY + j]]++;
        var count = p.SrcW * p.SrcH;
        int lo = 0, hi = 255, acc = 0;
        for (var v = 0; v < 256; v++) { acc += histogram[v]; if (acc >= count * 0.01) { lo = v; break; } }
        acc = 0;
        for (var v = 255; v >= 0; v--) { acc += histogram[v]; if (acc >= count * 0.01) { hi = v; break; } }
        var range = Math.Max(8, hi - lo);

        for (var dy = 0; dy < p.DstH; dy++)
        {
            var fy = Math.Clamp((dy + 0.5) / p.Scale - 0.5, 0, p.SrcH - 1);
            var y0 = (int)fy; var y1 = Math.Min(y0 + 1, p.SrcH - 1); var ty = fy - y0;
            for (var dx = 0; dx < p.DstW; dx++)
            {
                var fx = Math.Clamp((dx + 0.5) / p.Scale - 0.5, 0, p.SrcW - 1);
                var x0 = (int)fx; var x1 = Math.Min(x0 + 1, p.SrcW - 1); var tx = fx - x0;
                double a = src[p.SrcX + x0, p.SrcY + y0], b = src[p.SrcX + x1, p.SrcY + y0];
                double c = src[p.SrcX + x0, p.SrcY + y1], d = src[p.SrcX + x1, p.SrcY + y1];
                var v = (a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty;
                var n = (v - lo) * 255.0 / range;
                if (invert) n = 255 - n;
                var g = (byte)Math.Clamp(Math.Round(n), 0, 255);
                var o = ((p.DstY + dy) * dstWidth + p.DstX + dx) * 4;
                dst[o] = dst[o + 1] = dst[o + 2] = g;
                dst[o + 3] = 255;
            }
        }
    }

    private sealed record Placement(int Index, int SrcX, int SrcY, int SrcW, int SrcH, int DstX, int DstY, int DstW, int DstH, double Scale)
    {
        public bool Contains(double x, double y) => x >= DstX && x < DstX + DstW && y >= DstY && y < DstY + DstH;
    }
}
