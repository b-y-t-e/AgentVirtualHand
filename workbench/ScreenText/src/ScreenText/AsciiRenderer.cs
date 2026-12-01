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
        var rows = checked((int)CalculateRows(screen.Width, screen.Height, columns, options.CellAspect));
        var cellHeight = (double)screen.Height / rows; // dokladne pokrycie ekranu; odchylka proporcji < pol wiersza

        var grid = new Grid(columns, rows);
        var stats = new RenderStats();

        if (options.Background != BackgroundMode.None && screen.Image is { } image)
            Background.Draw(grid, screen, image, cellWidth, cellHeight, options);

        var lines = screen.Lines;
        var elements = options.UseElements ? screen.Elements ?? [] : [];
        if (elements.Count > 0)
        {
            var (charWidth, lineHeight) = TextMetrics(screen.Lines, cellWidth, cellHeight);
            lines = Fusion.Apply(screen.Lines, elements, charWidth, lineHeight, stats, options.SynthesizeUnread);
        }

        PlaceText(grid, lines, cellWidth, cellHeight, stats);
        if (options.DecorateControls && elements.Count > 0) Decorate(grid, elements, cellWidth, cellHeight, stats);
        if (screen.Marks is { Count: > 0 } marks) PlaceMarks(grid, marks, cellWidth, cellHeight, stats);

        return new AsciiScreen(screen.Width, screen.Height, columns, rows, cellWidth, cellHeight, grid.Chars, grid.Words, stats, options);
    }

    /// <summary>Mediana szerokosci litery i wysokosci slowa z OCR (do wstawiania tekstu z UIA w tej samej skali).</summary>
    internal static (double CharWidth, double LineHeight) TextMetrics(IReadOnlyList<TextLine> lines, double cellWidth, double cellHeight)
    {
        var words = lines.SelectMany(l => l.Words).Where(w => w.Text.Length > 0 && w.Width > 0).ToList();
        if (words.Count == 0) return (cellWidth, cellHeight * 0.7);
        var widths = words.Select(w => w.Width / w.Text.Length).Order().ToList();
        var heights = words.Select(w => w.Height).Order().ToList();
        return (widths[widths.Count / 2], heights[heights.Count / 2]);
    }

    /// <summary>
    /// Znaczniki kontrolek na ramce UIA: [ przycisk ], [x]/[ ] pole wyboru, (*)/( ) radio, [pole    ], [lista  v].
    /// Pisze tylko w komorki bez tekstu; wysokie kontrolki (edytory, dokumenty) i bardzo szerokie pomija.
    /// </summary>
    private static void Decorate(Grid grid, IReadOnlyList<ScreenElement> elements, double cw, double ch, RenderStats stats)
    {
        foreach (var e in elements)
        {
            if (e.Height > ch * 2.2 || e.Width < cw * 1.5) continue;
            var row = CellIndex(e.CenterY, ch, grid.Rows);
            var c0 = CellIndex(e.X, cw, grid.Columns);
            var c1 = CellIndex(e.Right - 0.01, cw, grid.Columns);
            switch (e.Role)
            {
                case ElementRole.Button when c1 - c0 <= 40:
                    // Przycisk-ikona bez tekstu: puste [] tylko zasmiecaja - zostaje plamka grafiki (i znacznik, jesli jest).
                    if (!HasText(grid, row, c0, c1)) break;
                    if (Bracket(grid, row, c0, c1)) stats.ControlsDecorated++;
                    break;
                case ElementRole.Edit or ElementRole.ComboBox when c1 - c0 >= 3:
                    for (var c = c0 + 1; c < c1; c++)
                        if (grid.Kinds[row, c] == CellKind.Background) grid.Set(row, c, ' ', CellKind.Empty);
                    if (e.Role == ElementRole.ComboBox && grid.Kinds[row, c1 - 1] != CellKind.Text) grid.Set(row, c1 - 1, 'v', CellKind.Text);
                    if (Bracket(grid, row, c0, c1)) stats.ControlsDecorated++;
                    break;
                case ElementRole.CheckBox or ElementRole.RadioButton when e.Checked is not null || e.Role == ElementRole.RadioButton:
                    var on = e.Checked == true || (e.Role == ElementRole.RadioButton && e.Selected);
                    var glyph = e.Role == ElementRole.CheckBox ? (on ? "[x]" : "[ ]") : (on ? "(*)" : "( )");
                    // Kwadracik jest na lewej krawedzi ramki; gdy tam juz tekst - tuz przed tekstem.
                    foreach (var start in new[] { c0, c0 - 4 })
                    {
                        if (start < 0 || start + 3 > grid.Columns || !grid.SpanIsFree(row, start, start + 3)) continue;
                        for (var k = 0; k < 3; k++) grid.Set(row, start + k, glyph[k], CellKind.Text);
                        stats.ControlsDecorated++;
                        break;
                    }
                    break;
            }
        }
    }

    private static bool HasText(Grid grid, int row, int c0, int c1)
    {
        for (var c = Math.Max(0, c0); c <= Math.Min(grid.Columns - 1, c1); c++)
            if (grid.Kinds[row, c] == CellKind.Text && char.IsLetterOrDigit(grid.Chars[row, c])) return true;
        return false;
    }

    /// <summary>'[' na lewej i ']' na prawej krawedzi ramki - albo o komorke dalej, gdy krawedz zajmuje tekst.</summary>
    private static bool Bracket(Grid grid, int row, int c0, int c1)
    {
        int Free(int col, int step)
        {
            for (var k = 0; k < 2; k++, col += step)
                if (col >= 0 && col < grid.Columns && grid.Kinds[row, col] is CellKind.Empty or CellKind.Background) return col;
            return -1;
        }
        var left = Free(c0, -1);
        var right = Free(c1, +1);
        if (left < 0 || right < 0 || right <= left) return false;
        grid.Set(row, left, '[', CellKind.Text);
        grid.Set(row, right, ']', CellKind.Text);
        return true;
    }

    internal static double CalculateRows(int width, int height, int columns, double cellAspect)
        => Math.Max(1, Math.Round(height / ((double)width / columns * cellAspect)));

    internal static int MaxAutoColumns(int width, AsciiOptions options)
        => Math.Clamp(width, options.MinColumns, options.MaxColumns);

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
        return Math.Clamp(columns, options.MinColumns, MaxAutoColumns(screen.Width, options));
    }

    private static void PlaceText(Grid grid, IReadOnlyList<TextLine> lines, double cw, double ch, RenderStats stats)
    {
        var ordered = MergePieces(lines.Where(l => l.Words.Count > 0).ToList(), cw)
            .OrderBy(l => l.CenterY).ThenBy(l => l.X).ToList();

        // Najpierw czyscimy tlo pod wszystkimi ramkami tekstu: krawedzie liter nie zostawiaja smieci.
        foreach (var line in ordered)
        {
            var (r0, r1) = (CellIndex(line.Y, ch, grid.Rows), CellIndex(line.Bottom - 0.01, ch, grid.Rows));
            var (c0, c1) = (CellIndex(line.X, cw, grid.Columns), CellIndex(line.Right - 0.01, cw, grid.Columns));
            for (var r = r0; r <= r1; r++)
                for (var c = c0; c <= c1; c++)
                    if (grid.Kinds[r, c] == CellKind.Background) grid.Set(r, c, ' ', CellKind.Empty);
        }

        var placed = new List<(double Top, double Bottom, int Row)>();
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
            // Ta sama linia wizualna (OCR rozbil ja na kawalki o troche innej wysokosci) -> ten sam wiersz.
            var band = placed
                .Select(p => (p.Row, Overlap: Math.Min(p.Bottom, line.Bottom) - Math.Max(p.Top, line.Y), Height: Math.Max(p.Bottom - p.Top, line.Bottom - line.Y)))
                .Where(p => p.Height > 0 && p.Overlap >= 0.55 * p.Height)
                .OrderByDescending(p => p.Overlap / p.Height)
                .FirstOrDefault();
            if (band.Height > 0) home = band.Row;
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
                grid.Words.Add(new PlacedWord(line.Words[i], row, starts[i], starts[i] + text.Length));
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
            placed.Add((line.Y, line.Bottom, row));
        }
    }

    /// <summary>
    /// OCR potrafi rozbic jedna linie wizualna na kilka (kawalki o innej wysokosci, przeplecione slowa).
    /// Kawalki w tym samym pasie (pionowe nakladanie >= polowy wyzszego) i blisko siebie w poziomie
    /// (odstep <= 2 litery albo nakladanie) skladamy w jedna linie posortowana po X.
    /// </summary>
    internal static List<TextLine> MergePieces(List<TextLine> lines, double charWidth)
    {
        var groups = lines.Select(l => l.Words.ToList()).ToList();
        bool merged;
        do
        {
            merged = false;
            for (var i = 0; i < groups.Count && !merged; i++)
                for (var j = i + 1; j < groups.Count && !merged; j++)
                {
                    var a = groups[i]; var b = groups[j];
                    double aTop = a.Min(w => w.Y), aBottom = a.Max(w => w.Bottom), bTop = b.Min(w => w.Y), bBottom = b.Max(w => w.Bottom);
                    var overlap = Math.Min(aBottom, bBottom) - Math.Max(aTop, bTop);
                    if (overlap < 0.5 * Math.Max(aBottom - aTop, bBottom - bTop)) continue;
                    var gap = Math.Max(a.Min(w => w.X), b.Min(w => w.X)) - Math.Min(a.Max(w => w.Right), b.Max(w => w.Right));
                    if (gap > 2 * charWidth) continue;
                    a.AddRange(b);
                    groups.RemoveAt(j);
                    merged = true;
                }
        } while (merged);
        return groups.Select(g => new TextLine(g.OrderBy(w => w.X).ToList())).ToList();
    }

    private static void PlaceMarks(Grid grid, IReadOnlyList<ScreenMark> marks, double cw, double ch, RenderStats stats)
    {
        foreach (var mark in marks)
        {
            var label = "#" + mark.Label;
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

/// <summary>Slowo na siatce: komorki [StartColumn, EndColumn) w wierszu Row i jego prawdziwa ramka w pikselach.</summary>
public sealed record PlacedWord(TextWord Source, int Row, int StartColumn, int EndColumn);

internal enum CellKind : byte { Empty, Background, Text, Mark }

internal sealed class Grid
{
    public int Columns { get; }
    public int Rows { get; }
    public char[,] Chars { get; }
    public CellKind[,] Kinds { get; }
    public bool Stop;
    public List<PlacedWord> Words { get; } = [];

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
    /// <summary>Slowa OCR poprawione pisownia z UIA / potwierdzone bez zmian.</summary>
    public int OcrCorrected { get; internal set; }
    public int OcrConfirmed { get; internal set; }
    /// <summary>Kontrolki, ktorych OCR nie odczytal - tekst wstawiony z UIA.</summary>
    public int ElementsAdded { get; internal set; }
    /// <summary>Kontrolki z tekstem OCR niepodobnym do nazwy - zostal OCR.</summary>
    public int ElementsKeptOcr { get; internal set; }
    /// <summary>Kontrolki bez zadnego slowa OCR w ramce i bez wstawiania (SynthesizeUnread=false).</summary>
    public int ElementsUnread { get; internal set; }
    public int ControlsDecorated { get; internal set; }
    public int MarksDropped { get; internal set; }

    public override string ToString()
        => $"lines {LinesPlaced} (moved {LinesMoved}, truncated {LinesTruncated}), clipped chars {CharsClipped}, marks {MarksPlaced} (dropped {MarksDropped}); " +
           $"uia: corrected {OcrCorrected}, confirmed {OcrConfirmed}, added {ElementsAdded}, unread {ElementsUnread}, kept ocr {ElementsKeptOcr}, decorated {ControlsDecorated}";
}
