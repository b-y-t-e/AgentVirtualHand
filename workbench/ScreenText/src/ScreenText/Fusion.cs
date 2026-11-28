using System.Text;

namespace ScreenText;

/// <summary>
/// Laczy OCR z kontrolkami UIA. OCR zna polozenie liter co do piksela, ale myli 1/l/I, 0/O i rozbija slowa;
/// UIA zna dokladna nazwe, ale tylko ramke kontrolki. Dla kazdej kontrolki (od najmniejszej):
///  - slowa OCR w jej ramce podobne do nazwy -> zastepujemy nazwa (polozenie z OCR, pisownia z UIA);
///  - ramka bez zadnych slow OCR -> wstawiamy nazwe tylko gdy synthesize=true. UIA zglasza tez rzeczy
///    niewidoczne (przyciski pokazywane po najechaniu, elementy przewiniete poza widok, nieaktualne wartosci),
///    wiec lepiej najpierw doczytac te ramki drugim OCR (Unread -> OCR wycinkow) i nie zgadywac;
///  - slowa sa, ale niepodobne -> zostaje OCR (nazwa UIA bywa opisem, nie tym, co widac).
/// </summary>
public static class Fusion
{
    internal static List<TextLine> Apply(IReadOnlyList<TextLine> ocr, IReadOnlyList<ScreenElement> elements,
        double charWidth, double lineHeight, RenderStats stats, bool synthesize)
    {
        var lines = ocr.Select(l => l.Words.Select(w => new Slot(w)).ToList()).ToList();
        var synthetic = new List<TextLine>();

        foreach (var element in elements.OrderBy(e => e.Width * e.Height))
        {
            var text = DisplayText(element);
            if (text.Length == 0 || text.Length > 160) continue;
            var key = Similarity.Normalize(text);
            if (key.Length == 0) continue;

            var inBox = new List<(int Line, int Index)>();
            for (var l = 0; l < lines.Count; l++)
                for (var i = 0; i < lines[l].Count; i++)
                {
                    var w = lines[l][i].Word;
                    if (element.Contains(w.X + w.Width / 2, w.Y + w.Height / 2, 2)) inBox.Add((l, i));
                }

            // Dziecko (np. Text w ListItem) juz to pokazalo - rodzic z ta sama nazwa nic nie dodaje.
            if (inBox.Any(p => lines[p.Line][p.Index].Fixed is { } f && Similarity.Ratio(Similarity.Normalize(f), key) >= 0.8))
                continue;

            if (inBox.Count == 0)
            {
                if (!synthesize) { stats.ElementsUnread++; continue; }
                synthetic.Add(Synthesize(element, text, charWidth, lineHeight));
                stats.ElementsAdded++;
                continue;
            }

            // Najlepszy ciagly fragment jednej linii OCR (z wolnych slow) podobny do nazwy.
            (int Line, int From, int To, double Score)? best = null;
            foreach (var group in inBox.Where(p => lines[p.Line][p.Index].Fixed is null).GroupBy(p => p.Line))
            {
                var indexes = group.Select(p => p.Index).Order().ToList();
                for (var a = 0; a < indexes.Count; a++)
                {
                    var joined = new StringBuilder();
                    for (var b = a; b < indexes.Count && b - a < 16; b++)
                    {
                        if (b > a && indexes[b] != indexes[b - 1] + 1) break; // musi byc ciagly
                        joined.Append(lines[group.Key][indexes[b]].Word.Text);
                        var score = Similarity.Ratio(Similarity.Normalize(joined.ToString()), key);
                        if (best is null || score > best.Value.Score) best = (group.Key, indexes[a], indexes[b], score);
                    }
                }
            }
            if (best is not { } match || match.Score < Similarity.Threshold(key)) { stats.ElementsKeptOcr++; continue; }

            var line = lines[match.Line];
            var span = line.Skip(match.From).Take(match.To - match.From + 1).Select(s => s.Word).ToList();
            // Inna liczba to nie pomylka OCR, tylko nieaktualna wartosc z UIA - zostaje to, co widac.
            var ocrText = string.Join(' ', span.Select(w => w.Text));
            if (!Similarity.NumbersAgree(ocrText, text)) { stats.ElementsKeptOcr++; continue; }
            var merged = new TextWord(text, span.Min(w => w.X), span.Min(w => w.Y),
                span.Max(w => w.Right) - span.Min(w => w.X), span.Max(w => w.Bottom) - span.Min(w => w.Y));
            var changed = !string.Equals(ocrText, text, StringComparison.Ordinal);
            line.RemoveRange(match.From, match.To - match.From + 1);
            line.Insert(match.From, new Slot(merged) { Fixed = text });
            if (changed) stats.OcrCorrected++; else stats.OcrConfirmed++;
        }

        return lines.Where(l => l.Count > 0).Select(l => new TextLine(l.Select(s => s.Word).ToList()))
            .Concat(synthetic).ToList();
    }

    /// <summary>
    /// Kontrolki z tekstem, w ktorych ramce OCR nie znalazl zadnego slowa - kandydaci do ponownego,
    /// dokladniejszego OCR samych wycinkow.
    /// </summary>
    public static List<ScreenElement> Unread(IReadOnlyList<TextLine> ocr, IReadOnlyList<ScreenElement> elements)
    {
        var centers = ocr.SelectMany(l => l.Words).Select(w => (X: w.X + w.Width / 2, Y: w.Y + w.Height / 2)).ToList();
        var seen = new HashSet<(int, int, int, int)>();
        return elements
            .Where(e => DisplayText(e).Length is > 0 and <= 160)
            .Where(e => !centers.Any(c => e.Contains(c.X, c.Y, 2)))
            .Where(e => seen.Add(((int)e.X, (int)e.Y, (int)e.Width, (int)e.Height)))
            .ToList();
    }

    /// <summary>Co widac w kontrolce: tresc pola dla Edit/ComboBox, nazwa dla reszty.</summary>
    public static string DisplayText(ScreenElement e) => e.Role switch
    {
        ElementRole.Edit => e.Value ?? "",
        ElementRole.ComboBox => e.Value ?? e.Name,
        _ => e.Name,
    };

    private static TextLine Synthesize(ScreenElement e, string text, double charWidth, double lineHeight)
    {
        var boxChars = Math.Max(3, (int)Math.Floor(e.Width / charWidth));
        if (text.Length > boxChars) text = text[..(boxChars - 1)] + "~"; // nie wychodzimy poza ramke kontrolki
        var width = text.Length * charWidth;
        var x = e.Role switch
        {
            ElementRole.Button or ElementRole.TabItem or ElementRole.HeaderItem when width < e.Width => e.CenterX - width / 2,
            ElementRole.CheckBox or ElementRole.RadioButton => e.X + Math.Min(2.5 * charWidth, Math.Max(0, e.Width - width)),
            _ => e.X + Math.Min(charWidth / 2, Math.Max(0, e.Width - width)),
        };
        var height = Math.Min(lineHeight, e.Height);
        return new TextLine([new TextWord(text, x, e.CenterY - height / 2, width, height)]);
    }

    private sealed class Slot(TextWord word)
    {
        public TextWord Word { get; } = word;
        /// <summary>Tekst potwierdzony przez UIA (slowo juz nalezy do kontrolki).</summary>
        public string? Fixed { get; init; }
    }
}

/// <summary>Porownanie odporne na typowe pomylki OCR: 1/l/I/|, 0/O, 5/S, rn/m, spacje i interpunkcja.</summary>
public static class Similarity
{
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.ToLowerInvariant())
        {
            if (!char.IsLetterOrDigit(ch)) continue;
            sb.Append(ch switch
            {
                '1' or 'i' or 'l' or 't' or 'í' or 'ı' or '|' or '!' => 'l',
                '0' or 'o' or 'ó' or 'ò' or 'ö' => 'o',
                '5' or 's' or 'ś' or 'š' => 's',
                '8' or 'b' => 'b',
                '2' or 'z' or 'ż' or 'ź' => 'z',
                'ę' or 'é' or 'è' => 'e',
                'ą' or 'á' or 'à' => 'a',
                'ć' or 'č' or 'c' => 'c',
                'ł' => 'l',
                'ń' or 'ñ' => 'n',
                'u' or 'v' => 'u',
                _ => ch,
            });
        }
        return sb.ToString().Replace("rn", "m").Replace("uu", "w");
    }

    /// <summary>Krotkie nazwy musza zgadzac sie dokladnie (po normalizacji), dluzsze toleruja ~25% bledow.</summary>
    public static double Threshold(string normalized) => normalized.Length <= 3 ? 1.0 : normalized.Length <= 6 ? 0.8 : 0.72;

    /// <summary>
    /// Pelne ciagi cyfr musza zgadzac sie w tym samym slowie i od tej samej pozycji.
    /// Litery mylone z cyframi moga uzupelniac taki ciag.
    /// </summary>
    public static bool NumbersAgree(string ocrText, string name)
    {
        if (!ocrText.Any(char.IsAsciiDigit) && !name.Any(char.IsAsciiDigit)) return true;

        var ocrNumbers = NumberRuns(ocrText).ToArray();
        var uiaNumbers = NumberRuns(name).ToArray();
        return RequiredRunsMatch(ocrNumbers, uiaNumbers) && RequiredRunsMatch(uiaNumbers, ocrNumbers);
    }

    private static bool RequiredRunsMatch(NumberRun[] source, NumberRun[] target)
        => source.Where(run => run.HasDigit).All(run => target.Any(candidate =>
            candidate.WordIndex == run.WordIndex && candidate.Offset == run.Offset && candidate.Digits == run.Digits));

    private readonly record struct NumberRun(int WordIndex, int Offset, string Digits, bool HasDigit);

    private static IEnumerable<NumberRun> NumberRuns(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var wordIndex = 0; wordIndex < words.Length; wordIndex++)
        {
            var word = words[wordIndex];
            var number = new StringBuilder();
            var hasDigit = false;
            for (var offset = 0; offset <= word.Length; offset++)
            {
                var ch = offset < word.Length ? word[offset] : ' ';
                var digit = DigitEquivalent(ch);
                if (char.IsAsciiDigit(digit))
                {
                    number.Append(digit);
                    hasDigit |= char.IsAsciiDigit(ch);
                    continue;
                }

                if (number.Length == 0) continue;
                yield return new NumberRun(wordIndex, offset - number.Length, number.ToString(), hasDigit);
                number.Clear();
                hasDigit = false;
            }
        }
    }

    private static char DigitEquivalent(char ch) => ch switch
    {
        'O' or 'o' => '0',
        'l' or 'I' or 'i' or '|' or '!' => '1',
        'S' or 's' => '5',
        'B' => '8',
        'Z' or 'z' => '2',
        _ => ch,
    };

    public static double Ratio(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return a.Length == b.Length ? 1 : 0;
        return 1.0 - (double)Levenshtein(a, b) / Math.Max(a.Length, b.Length);
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
