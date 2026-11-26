namespace ScreenText;

/// <summary>
/// Miary jakosci bez recznego oceniania, z kontrolek UIA jako wzorca:
///  - pokrycie: jaka czesc nazw widocznych kontrolek da sie znalezc na siatce w okolicy ich ramki;
///  - trafienie kliknieciem: czy srodek komorek, w ktorych stoi znaleziona nazwa, przeliczony na piksel
///    (AsciiScreen.ToScreen), wypada w ramce kontrolki - czyli czy "kliknij w tekst na siatce" trafi.
/// </summary>
public static class Coverage
{
    public sealed record Result(int Found, int Total, int ClickHits, IReadOnlyList<ScreenElement> Missed, IReadOnlyList<ScreenElement> ClickMisses)
    {
        public double Percent => Total == 0 ? 100 : 100.0 * Found / Total;
        public double ClickPercent => Found == 0 ? 100 : 100.0 * ClickHits / Found;
        public override string ToString() => $"{Found}/{Total} ({Percent:0.0}%), click hits {ClickHits}/{Found} ({ClickPercent:0.0}%)";
    }

    /// <param name="textOnly">Tylko kontrolki Text (ich nazwa to z definicji widoczny tekst).</param>
    public static Result Measure(AsciiScreen screen, IReadOnlyList<ScreenElement> elements, bool textOnly = false)
    {
        var lines = screen.Lines;
        var seen = new HashSet<(string, int, int)>();
        var missed = new List<ScreenElement>();
        var clickMisses = new List<ScreenElement>();
        int found = 0, total = 0, clicks = 0;

        foreach (var e in elements)
        {
            if (e.Role == ElementRole.Edit) continue; // tresc pola bywa przewinieta - nie da sie uczciwie sprawdzic
            if (textOnly && e.Role != ElementRole.Text) continue;
            var name = Fusion.DisplayText(e);
            if (LooksLikeTypeName(name)) continue; // "mTiles.Models.GitFileChange" - nazwa z kodu, nigdy nie widac jej na ekranie
            var key = Similarity.Normalize(name);
            if (key.Length < 3 || key.Length > 60 || e.Height > screen.CellHeight * 3) continue;
            // Dlugi tekst w waskiej kontrolce aplikacja skraca ("workbench/ScreenText/src/Scree..") - sprawdzamy poczatek.
            var fits = (int)(e.Width / Math.Max(1, screen.CellWidth));
            if (key.Length > 12 && name.Length > fits) key = key[..12];
            var (c0, r0) = screen.ToCell(e.X, e.Y);
            var (c1, r1) = screen.ToCell(e.Right - 0.01, e.Bottom - 0.01);
            if (!seen.Add((key, c0, r0))) continue; // UIA czesto zwraca te sama nazwe dla rodzica i dziecka
            total++;

            (int Row, int From, int To)? hit = null;
            // Najpierw wiersze samej ramki, potem sasiednie (tekst przesuniety przez kolizje).
            var rows = Enumerable.Range(r0, r1 - r0 + 1).Append(r0 - 1).Append(r1 + 1).Where(r => r >= 0 && r < screen.Rows);
            foreach (var r in rows)
            {
                if (hit is not null) break;
                hit = Locate(lines[r], Math.Max(0, c0 - 4), Math.Min(screen.Columns, c1 + 5), key) is { } span ? (r, span.From, span.To) : null;
            }
            if (hit is not { } h) { missed.Add(e); continue; }
            found++;

            var (x, y) = screen.ClickPoint((h.From + h.To) / 2, h.Row);
            if (e.Contains(x, y)) clicks++; else clickMisses.Add(e);
        }
        return new Result(found, total, clicks, missed, clickMisses);
    }

    private static bool LooksLikeTypeName(string name)
        => name.Length > 0 && !name.Contains(' ') && name.Count(c => c == '.') >= 2
           && name.Split('.').All(p => p.Length > 0 && char.IsLetter(p[0]));

    /// <summary>Najkrotszy fragment [from, to) wiersza, ktory po normalizacji jest nazwa (dokladnie albo prawie).</summary>
    internal static (int From, int To)? Locate(string row, int from, int to, string key)
    {
        for (var p = from; p < to; p++)
        {
            if (!char.IsLetterOrDigit(row[p])) continue;
            var normalized = "";
            for (var q = p + 1; q <= to; q++)
            {
                normalized = Similarity.Normalize(row[p..q]);
                if (normalized.Length < key.Length) continue;
                if (normalized == key || (key.Length >= 5 && Similarity.Ratio(normalized, key) >= 0.8)) return (p, q);
                if (normalized.Length > key.Length + 2) break;
            }
        }
        return null;
    }
}
