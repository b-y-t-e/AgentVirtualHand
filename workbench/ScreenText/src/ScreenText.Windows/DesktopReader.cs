using System.Diagnostics;

namespace ScreenText.Windows;

/// <summary>Wszystko, co odczytano z jednej klatki, plus czasy etapow.</summary>
public sealed record ReadResult(
    BgraFrame Frame,
    ScreenSnapshot Snapshot,
    IReadOnlyList<TextLine> OcrLines,
    int OcrWords,
    int RegionCandidates,
    int RegionWords,
    long OcrMs,
    long UiaMs,
    long RegionMs,
    string UiaReport);

/// <summary>
/// Pelny odczyt ekranu: OCR calej klatki i UI Automation rownolegle, potem drugi OCR (mozaika wycinkow)
/// tylko dla kontrolek, w ktorych ramce pierwszy OCR nic nie znalazl, a jest tam jakikolwiek kontrast.
/// Nazwy z UIA nie sa wstawiane na slepo - na siatke trafia tylko to, co ktorys OCR naprawde przeczytal.
/// </summary>
public sealed class DesktopReader
{
    private readonly UiaSource _uia = new();

    public string? Language { get; init; }

    /// <summary>Ostatni raport UIA (okna, kontrolki, zasloniete, czas).</summary>
    public string UiaReport => _uia.LastReport;
    public double Upscale { get; init; } = 3.0;

    /// <summary>
    /// Drugi OCR calego ekranu w innej skali (0 = wylaczony). Silnik zalezy od rozmiaru liter: przy 3x czyta
    /// np. ciagi z podkresleniami, ktore przy 2x znikaja, a przy 2x czasem lapie to, co gubi przy 3x.
    /// Oba biegna rownolegle; wynik 3x jest baza, z 2x dochodza tylko slowa w miejscach, gdzie 3x nic nie ma.
    /// </summary>
    public double SecondUpscale { get; init; } = 2.0;
    public bool UseUia { get; init; } = true;
    public bool UseRegionOcr { get; init; } = true;

    /// <summary>Odchylenie jasnosci w ramce, ponizej ktorego uznajemy ja za pusta (nic tam nie narysowano).</summary>
    public double InkDeviation { get; init; } = 5;

    /// <summary>Zrzut glownego monitora i odczyt.</summary>
    public Task<ReadResult> ReadScreenAsync() => ReadAsync(ScreenGrabber.CapturePrimary(), live: true);

    /// <summary>
    /// Zrzut i odczyt prostokata pulpitu (wspolrzedne fizyczne, np. okno albo drugi monitor).
    /// Wynik we wspolrzednych obszaru: (0,0) = (left, top).
    /// </summary>
    public Task<ReadResult> ReadAreaAsync(int left, int top, int width, int height)
        => ReadAsync(ScreenGrabber.Capture(left, top, width, height), live: true, left, top);

    /// <param name="live">Klatka to aktualny ekran - tylko wtedy UIA ma sens.</param>
    /// <param name="left">Lewa krawedz klatki na pulpicie (dla UIA, gdy live).</param>
    /// <param name="top">Gorna krawedz klatki na pulpicie (dla UIA, gdy live).</param>
    public async Task<ReadResult> ReadAsync(BgraFrame frame, bool live, int left = 0, int top = 0)
    {
        var gray = frame.ToGray();
        var uiaClock = Stopwatch.StartNew();
        var elementsTask = UseUia && live
            ? Task.Run(() => { var list = _uia.Collect(left, top, frame.Width, frame.Height); uiaClock.Stop(); return list; })
            : Task.FromResult(new List<ScreenElement>());

        var ocrTask = ReadOcrAsync(frame);
        // Both must finish before the caller can start another read. Report an OCR failure first.
        await Task.WhenAll(ocrTask, elementsTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var (lines, ocrMs) = await ocrTask;
        var elements = await elementsTask;
        var uiaMs = UseUia && live ? uiaClock.ElapsedMilliseconds : 0;

        var all = new List<TextLine>(lines);
        int candidates = 0, regionWords = 0;
        long regionMs = 0;
        if (UseRegionOcr && elements.Count > 0)
        {
            var clock = Stopwatch.StartNew();
            bool Fits(ScreenElement e) => e.Height is >= 8 and <= 90 && e.Width is >= 8 and <= 1200;
            var unread = Fusion.Unread(lines, elements)
                .Where(e => Fits(e) && Deviation(gray, e) >= InkDeviation)
                .ToList();
            // Czesciowo przeczytane: OCR zlapal poczatek ("Claude Code •"), a slabszy reszte ("Else Team") zgubil.
            var partial = elements
                .Where(e => Fits(e) && !unread.Contains(e))
                .Select(e => (Element: e, Read: Similarity.Normalize(InBoxText(lines, e)), Key: Similarity.Normalize(Fusion.DisplayText(e))))
                .Where(p => p.Key.Length >= 4 && p.Read.Length > 0 && p.Read.Length < p.Key.Length * 0.75)
                .Select(p => p.Element)
                .DistinctBy(e => ((int)e.X, (int)e.Y, (int)e.Width, (int)e.Height))
                .ToList();
            var targets = unread.Concat(partial).ToList();
            candidates = targets.Count;
            var found = await RegionOcr.RecognizeAsync(frame, gray, targets.Select(e => (e.X, e.Y, e.Width, e.Height)).ToList(), Language);

            // Czesciowe: wynik wycinka zastepuje OCR calego ekranu w tej ramce, jesli jest blizszy nazwie z UIA.
            for (var i = unread.Count; i < targets.Count; i++)
            {
                var e = targets[i];
                var key = Similarity.Normalize(Fusion.DisplayText(e));
                var regionText = string.Join(' ', found[i].SelectMany(l => l.Words).Select(w => w.Text));
                if (Similarity.Ratio(Similarity.Normalize(regionText), key) <= Similarity.Ratio(Similarity.Normalize(InBoxText(all, e)), key) + 0.05)
                {
                    found[i] = [];
                    continue;
                }
                all = all.Select(l => new TextLine(l.Words.Where(w => !e.Contains(w.X + w.Width / 2, w.Y + w.Height / 2, 2)).ToList()))
                    .Where(l => l.Words.Count > 0).ToList();
            }

            // Ramki kontrolek bywaja zagniezdzone (ListItem > Text) - te same litery czytamy raz.
            var taken = new List<TextWord>();
            foreach (var line in found.SelectMany(f => f))
            {
                var words = line.Words.Where(w => !taken.Any(t => Overlap(t, w) > 0.4)).ToList();
                if (words.Count == 0) continue;
                taken.AddRange(words);
                all.Add(new TextLine(words));
                regionWords += words.Count;
            }
            regionMs = clock.ElapsedMilliseconds;
        }

        var snapshot = new ScreenSnapshot(frame.Width, frame.Height, all, gray, null, elements);
        return new ReadResult(frame, snapshot, lines, lines.Sum(l => l.Words.Count), candidates, regionWords, ocrMs, uiaMs, regionMs,
            UseUia && live ? _uia.LastReport : "uia: off");
    }

    private async Task<(List<TextLine> Lines, long ElapsedMs)> ReadOcrAsync(BgraFrame frame)
    {
        var clock = Stopwatch.StartNew();
        var primaryTask = WinOcr.RecognizeAsync(frame, Language, Upscale);
        var secondTask = SecondUpscale > 0 ? WinOcr.RecognizeAsync(frame, Language, SecondUpscale) : Task.FromResult(new List<TextLine>());
        var results = await Task.WhenAll(primaryTask, secondTask);
        var lines = MergeOcr(results[0], results[1]);
        return (lines, clock.ElapsedMilliseconds);
    }

    private static List<TextLine> MergeOcr(List<TextLine> primary, List<TextLine> second)
    {
        var words = primary.SelectMany(l => l.Words).ToList();
        var result = new List<TextLine>(primary);
        foreach (var line in second)
        {
            var extra = line.Words.Where(w => !words.Any(p => Overlap(p, w) > 0.3)).ToList();
            if (extra.Count > 0) result.Add(new TextLine(extra));
        }
        return result;
    }

    private static string InBoxText(IEnumerable<TextLine> lines, ScreenElement e)
        => string.Join(' ', lines.SelectMany(l => l.Words).Where(w => e.Contains(w.X + w.Width / 2, w.Y + w.Height / 2, 2)).Select(w => w.Text));

    private static double Deviation(GrayImage gray, ScreenElement e)
    {
        var x0 = Math.Clamp((int)e.X, 0, gray.Width - 1);
        var y0 = Math.Clamp((int)e.Y, 0, gray.Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(e.Right), x0 + 1, gray.Width);
        var y1 = Math.Clamp((int)Math.Ceiling(e.Bottom), y0 + 1, gray.Height);
        long sum = 0, sum2 = 0, n = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                int v = gray[x, y];
                sum += v; sum2 += v * v; n++;
            }
        var mean = (double)sum / n;
        return Math.Sqrt(Math.Max(0, (double)sum2 / n - mean * mean));
    }

    /// <summary>Czesc mniejszego prostokata pokryta przez drugi.</summary>
    private static double Overlap(TextWord a, TextWord b)
    {
        var w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
        var h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        if (w <= 0 || h <= 0) return 0;
        return w * h / Math.Max(1, Math.Min(a.Width * a.Height, b.Width * b.Height));
    }
}
