namespace ScreenText;

/// <summary>
/// Zamienia ekran (slowa OCR + opcjonalnie piksele) na siatke znakow o proporcjach ekranu:
/// komorka ma CellWidth x CellHeight pikseli, a CellHeight = CellWidth * CellAspect (znak monospace
/// jest ~2x wyzszy niz szerszy), wiec wyswietlona czcionka stala siatka wyglada jak pulpit.
/// Warstwy, od spodu: tlo (linie/ramki, grafika, cien) -> tekst -> znaczniki.
/// </summary>
public static class AsciiRenderer
{
    public static AsciiScreen Render(ScreenSnapshot screen, AsciiOptions? options = null)
    {
        options ??= new AsciiOptions();
        if (screen.Width <= 0 || screen.Height <= 0) throw new ArgumentException("Screen size must be positive.", nameof(screen));
        if (options.CellAspect <= 0) throw new ArgumentException("CellAspect must be positive.", nameof(options));

        var columns = Math.Clamp(options.Columns ?? AutoColumns(screen, options), 8, 2000);
        var cellWidth = (double)screen.Width / columns;
        var cellHeight = cellWidth * options.CellAspect;
        var rows = Math.Max(1, (int)Math.Round(screen.Height / cellHeight));
        cellHeight = (double)screen.Height / rows; // dokladne pokrycie ekranu; odchylka proporcji < pol wiersza

        var grid = new Grid(columns, rows);
        var stats = new RenderStats();

        if (options.Background != BackgroundMode.None && screen.Image is { } image)
            Background.Draw(grid, screen, image, cellWidth, cellHeight, options);

        PlaceText(grid, screen.Lines, cellWidth, cellHeight, stats);
        if (screen.Marks is { Count: > 0 } marks) PlaceMarks(grid, marks, cellWidth, cellHeight, stats);

        return new AsciiScreen(screen.Width, screen.Height, columns, rows, cellWidth, cellHeight, grid.Chars, stats, options);
    }

    /// <summary>Komorka = mediana szerokosci litery na ekranie, zeby tekst miescil sie w swoich ramkach.</summary>
    internal static int AutoColumns(ScreenSnapshot screen, AsciiOptions? options = null)
    {
        options ??= new AsciiOptions();
        var widths = screen.Lines.SelectMany(l => l.Words)
            .Where(w => w.Text.Length > 0 && w.Width > 0)
            .Select(w => w.Width / w.Text.Length)
            .Order()
            .ToList();
        var charWidth = widths.Count > 0 ? widths[widths.Count / 2] : 8.0;
        var columns = (int)Math.Round(screen.Width / Math.Max(1.0, charWidth));
        return Math.Clamp(columns, options.MinColumns, options.MaxColumns);
    }

    private static void PlaceText(Grid grid, IReadOnlyList<TextLine> lines, double cw, double ch, RenderStats stats)
    {
        var ordered = lines.Where(l => l.Words.Count > 0).OrderBy(l => l.CenterY).ThenBy(l => l.X).ToList();

        // Najpierw czyscimy tlo pod wszystkimi ramkami tekstu: krawedzie liter nie zostawiaja smieci.
        foreach (var line in ordered)
        {
            var (r0, r1) = (CellIndex(line.Y, ch, grid.Rows), CellIndex(line.Bottom - 0.01, ch, grid.Rows));
            var (c0, c1) = (CellIndex(line.X, cw, grid.Columns), CellIndex(line.Right - 0.01, cw, grid.Columns));
            for (var r = r0; r <= r1; r++)
                for (var c = c0; c <= c1; c++)
                    if (grid.Kinds[r, c] == CellKind.Background) grid.Set(r, c, ' ', CellKind.Empty);
        }

        foreach (var line in ordered)
        {
            // Kazde slowo w swojej kolumnie (zachowuje kolumny tabel), ale co najmniej spacja odstepu.
            var starts = new int[line.Words.Count];
            var cursor = int.MinValue;
            for (var i = 0; i < line.Words.Count; i++)
            {
                var col = (int)Math.Round(line.Words[i].X / cw);
                if (cursor != int.MinValue) col = Math.Max(col, cursor + 1);
                starts[i] = col;
                cursor = col + line.Words[i].Text.Length;
            }
            var first = starts[0];
            var end = cursor;

            // Za szeroka linia przy prawej krawedzi - przesuwamy w lewo (o ile jest miejsce).
            if (end > grid.Columns)
            {
                var shift = Math.Min(end - grid.Columns, Math.Max(0, first));
                for (var i = 0; i < starts.Length; i++) starts[i] -= shift;
                first -= shift;
                end -= shift;
            }
            first = Math.Max(0, first);

            var home = CellIndex(line.CenterY, ch, grid.Rows);
            var row = -1;
            foreach (var candidate in new[] { home, home + 1, home - 1 })
            {
                if (candidate < 0 || candidate >= grid.Rows || !grid.SpanIsFree(candidate, first, end)) continue;
                row = candidate;
                break;
            }
            if (row != home && row >= 0) stats.LinesMoved++;

            var truncated = false;
            if (row < 0)
            {
                row = home; // nie ma wolnego wiersza: piszemy do pierwszej kolizji i ucinamy znakiem '~'
                truncated = true;
                stats.LinesTruncated++;
            }

            for (var i = 0; i < line.Words.Count && !(truncated && grid.Stop); i++)
            {
                var text = line.Words[i].Text;
                for (var k = 0; k < text.Length; k++)
                {
                    var c = starts[i] + k;
                    if (c < 0) continue;
                    if (c >= grid.Columns) { stats.CharsClipped += text.Length - k; break; }
                    if (truncated && (grid.Kinds[row, c] == CellKind.Text || (c + 1 < grid.Columns && grid.Kinds[row, c + 1] == CellKind.Text)))
                    {
                        if (grid.Kinds[row, c] != CellKind.Text) grid.Set(row, c, '~', CellKind.Text);
                        grid.Stop = true;
                        break;
                    }
                    grid.Set(row, c, ToCellChar(text[k]), CellKind.Text);
                }
                // Odstep miedzy slowami nie moze zostac linia tla.
                var gapEnd = i + 1 < starts.Length ? starts[i + 1] : -1;
                for (var c = starts[i] + text.Length; c < gapEnd && c < grid.Columns; c++)
                    if (c >= 0 && grid.Kinds[row, c] == CellKind.Background) grid.Set(row, c, ' ', CellKind.Empty);
            }
            grid.Stop = false;
            stats.LinesPlaced++;
        }
    }

    private static void PlaceMarks(Grid grid, IReadOnlyList<ScreenMark> marks, double cw, double ch, RenderStats stats)
    {
        foreach (var mark in marks)
        {
            var label = "[" + mark.Label + "]";
            var col = Math.Clamp(CellIndex(mark.X, cw, grid.Columns), 0, Math.Max(0, grid.Columns - label.Length));
            var top = CellIndex(mark.Y, ch, grid.Rows);
            var middle = CellIndex(mark.Y + mark.Height / 2, ch, grid.Rows);
            var placed = false;
            // Na srodku ramki (obok tekstu kontrolki), a gdy zajete - przed tekstem albo wiersz wyzej.
            foreach (var (r, c) in new[] { (middle, col), (middle, col - label.Length - 1), (top - 1, col), (top, col) })
            {
                if (r < 0 || r >= grid.Rows || c < 0 || c + label.Length > grid.Columns) continue;
                if (!grid.SpanIsFree(r, c, c + label.Length, CellKind.Mark)) continue;
                for (var k = 0; k < label.Length; k++) grid.Set(r, c + k, label[k], CellKind.Mark);
                placed = true;
                break;
            }
            if (placed) stats.MarksPlaced++; else stats.MarksDropped++;
        }
    }

    internal static int CellIndex(double pixel, double cellSize, int count)
        => Math.Clamp((int)Math.Floor(pixel / cellSize), 0, count - 1);

    /// <summary>Znaki sterujace i szerokie (CJK, emoji) psulyby wyrownanie - jedna komorka = jeden znak waski.</summary>
    private static char ToCellChar(char c)
    {
        if (char.IsControl(c) || char.IsSurrogate(c)) return '?';
        if (c >= 0x1100 && (c <= 0x115F || (c >= 0x2E80 && c <= 0xA4CF) || (c >= 0xAC00 && c <= 0xD7A3) ||
            (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE4F) || (c >= 0xFF00 && c <= 0xFF60) ||
            (c >= 0xFFE0 && c <= 0xFFE6))) return '?';
        return c;
    }
}

internal enum CellKind : byte { Empty, Background, Text, Mark }

internal sealed class Grid
{
    public int Columns { get; }
    public int Rows { get; }
    public char[,] Chars { get; }
    public CellKind[,] Kinds { get; }
    public bool Stop;

    public Grid(int columns, int rows)
    {
        Columns = columns;
        Rows = rows;
        Chars = new char[rows, columns];
        Kinds = new CellKind[rows, columns];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++) Chars[r, c] = ' ';
    }

    public void Set(int row, int col, char ch, CellKind kind)
    {
        Chars[row, col] = ch;
        Kinds[row, col] = kind;
    }

    /// <summary>Czy [from, to) jest wolne od tekstu, z jedna komorka odstepu po obu stronach (slowa sie nie zlepia).</summary>
    public bool SpanIsFree(int row, int from, int to, CellKind blocking = CellKind.Text)
    {
        for (var c = Math.Max(0, from - 1); c <= Math.Min(Columns - 1, to); c++)
            if (Kinds[row, c] >= CellKind.Text && (Kinds[row, c] == blocking || Kinds[row, c] == CellKind.Text)) return false;
        return true;
    }
}

public sealed class RenderStats
{
    public int LinesPlaced { get; internal set; }
    /// <summary>Linie przesuniete o wiersz w gore/dol, bo ich wiersz byl zajety.</summary>
    public int LinesMoved { get; internal set; }
    /// <summary>Linie uciete na kolizji z innym tekstem (koncza sie '~').</summary>
    public int LinesTruncated { get; internal set; }
    public int CharsClipped { get; internal set; }
    public int MarksPlaced { get; internal set; }
    public int MarksDropped { get; internal set; }

    public override string ToString()
        => $"lines {LinesPlaced} (moved {LinesMoved}, truncated {LinesTruncated}), clipped chars {CharsClipped}, marks {MarksPlaced} (dropped {MarksDropped})";
}
