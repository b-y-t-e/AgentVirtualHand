namespace ScreenText;

/// <summary>
/// Warstwa tla z pikseli: linie i ramki okien/paneli ('-', '|', '+'), plamy grafiki (ikony, zdjecia)
/// i - w trybie Shade - cien obszarow jasniejszych/ciemniejszych niz dominujace tlo.
/// Tekst kladziony jest potem na wierzch, wiec to tylko szkielet ukladu.
/// </summary>
internal static class Background
{
    public static void Draw(Grid grid, ScreenSnapshot screen, GrayImage image, double cw, double ch, AsciiOptions options)
    {
        var sx = (double)image.Width / screen.Width;
        var sy = (double)image.Height / screen.Height;
        var rows = grid.Rows;
        var cols = grid.Columns;

        var horizontal = new bool[rows, cols];
        var vertical = new bool[rows, cols];
        var mean = new double[rows, cols];
        var deviation = new double[rows, cols];
        var threshold = options.EdgeThreshold;
        var px = image.Pixels;
        var w = image.Width;

        for (var r = 0; r < rows; r++)
        {
            var y0 = Math.Clamp((int)(r * ch * sy), 0, image.Height - 1);
            var y1 = Math.Clamp((int)((r + 1) * ch * sy), y0 + 1, image.Height);
            for (var c = 0; c < cols; c++)
            {
                var x0 = Math.Clamp((int)(c * cw * sx), 0, w - 1);
                var x1 = Math.Clamp((int)((c + 1) * cw * sx), x0 + 1, w);

                // Najdluzsza ciagla krawedz pozioma (roznica z pikselem ponizej) i pionowa (z pikselem obok).
                int bestH = 0, bestV = 0;
                for (var y = y0; y + 1 < y1; y++) // tylko krawedzie wewnatrz komorki: linia 1 px nie daje dwoch wierszy
                {
                    int run = 0, row = y * w, next = row + w;
                    for (var x = x0; x < x1; x++)
                    {
                        run = Math.Abs(px[row + x] - px[next + x]) >= threshold ? run + 1 : 0;
                        if (run > bestH) bestH = run;
                    }
                }
                for (var x = x0; x + 1 < x1; x++)
                {
                    var run = 0;
                    for (var y = y0; y < y1; y++)
                    {
                        var i = y * w + x;
                        run = Math.Abs(px[i] - px[i + 1]) >= threshold ? run + 1 : 0;
                        if (run > bestV) bestV = run;
                    }
                }
                horizontal[r, c] = bestH >= options.LineCoverage * (x1 - x0);
                vertical[r, c] = bestV >= options.LineCoverage * (y1 - y0);

                long sum = 0, sum2 = 0;
                var n = 0;
                for (var y = y0; y < y1; y++)
                    for (int x = x0, i = y * w + x0; x < x1; x++, i++)
                    {
                        sum += px[i];
                        sum2 += px[i] * px[i];
                        n++;
                    }
                var m = (double)sum / n;
                mean[r, c] = m;
                deviation[r, c] = Math.Sqrt(Math.Max(0, (double)sum2 / n - m * m));
            }
        }

        // Krotkie odcinki to zwykle podkreslenia, kreski liter albo ikon - linia pozioma musi miec
        // co najmniej MinHorizontalCells komorek, pionowa 2 wiersze.
        var hLine = KeepRuns(horizontal, rows, cols, alongRows: true, options.MinHorizontalCells);
        var vLine = KeepRuns(vertical, rows, cols, alongRows: false, 2);
        // Gruba ramka (2-3 px, cien, obramowanie fokusu) daje kilka rownoleglych linii obok siebie:
        // z 3+ sasiadujacych zostawiamy skrajne.
        ThinParallel(vLine, rows, cols, acrossColumns: true);
        ThinParallel(hLine, rows, cols, acrossColumns: false);

        bool H(int r, int c) => c >= 0 && c < cols && hLine[r, c];
        bool V(int r, int c) => r >= 0 && r < rows && vLine[r, c];
        var dominant = DominantLevel(mean);

        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                var h = hLine[r, c];
                var v = vLine[r, c];
                // Naroznik/rozgalezienie: linia pionowa, do ktorej dochodzi pozioma (albo odwrotnie). Krawedz
                // lezaca na granicy komorki nie pokrywa jej w calosci, wiec patrzymy na sasiadow.
                var joinsH = H(r, c - 1) || H(r, c + 1);
                var joinsV = V(r - 1, c) || V(r + 1, c);
                var corner = (v && joinsH) || (h && joinsV) || (!h && !v && joinsH && joinsV);

                char glyph;
                if (h && v || corner) glyph = '+';
                else if (h) glyph = '-';
                else if (v) glyph = '|';
                else if (deviation[r, c] >= options.GraphicDeviation) glyph = options.GraphicChar;
                else if (options.Background == BackgroundMode.Shade) glyph = Shade(Math.Abs(mean[r, c] - dominant));
                else continue;
                if (glyph != ' ') grid.Set(r, c, glyph, CellKind.Background);
            }
    }

    /// <summary>Zostawia tylko ciagi (w wierszu albo w kolumnie) o dlugosci co najmniej minLength.</summary>
    private static bool[,] KeepRuns(bool[,] source, int rows, int cols, bool alongRows, int minLength)
    {
        var result = new bool[rows, cols];
        var outer = alongRows ? rows : cols;
        var inner = alongRows ? cols : rows;
        for (var o = 0; o < outer; o++)
        {
            var start = 0;
            for (var i = 0; i <= inner; i++)
            {
                var on = i < inner && (alongRows ? source[o, i] : source[i, o]);
                if (on) continue;
                if (i - start >= minLength)
                    for (var k = start; k < i; k++)
                        if (alongRows) result[o, k] = true; else result[k, o] = true;
                start = i + 1;
            }
        }
        return result;
    }

    /// <summary>W ciagu 3+ rownoleglych linii (sasiednie kolumny dla '|', wiersze dla '-') czysci srodek.</summary>
    private static void ThinParallel(bool[,] lines, int rows, int cols, bool acrossColumns)
    {
        var outer = acrossColumns ? rows : cols;
        var inner = acrossColumns ? cols : rows;
        for (var o = 0; o < outer; o++)
        {
            var start = 0;
            for (var i = 0; i <= inner; i++)
            {
                var on = i < inner && (acrossColumns ? lines[o, i] : lines[i, o]);
                if (on) continue;
                if (i - start >= 3)
                    for (var k = start + 1; k < i - 1; k++)
                        if (acrossColumns) lines[o, k] = false; else lines[k, o] = false;
                start = i + 1;
            }
        }
    }

    private static char Shade(double difference) => difference switch
    {
        < 18 => ' ',
        < 60 => '.',
        _ => ',',
    };

    /// <summary>Najczestsza jasnosc komorek (kubelki po 8) = kolor tla, niezaleznie od motywu jasny/ciemny.</summary>
    private static double DominantLevel(double[,] mean)
    {
        var buckets = new int[32];
        foreach (var m in mean) buckets[Math.Clamp((int)m / 8, 0, 31)]++;
        var best = Array.IndexOf(buckets, buckets.Max());
        return best * 8 + 4;
    }
}
