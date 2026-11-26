using System.Globalization;
using System.Text;

namespace ScreenText;

/// <summary>Wynik: siatka znakow + przeliczanie komorka &lt;-&gt; piksel ekranu (do klikania w to, co widac).</summary>
public sealed class AsciiScreen
{
    private readonly char[,] _cells;
    private readonly AsciiOptions _options;

    internal AsciiScreen(int screenWidth, int screenHeight, int columns, int rows, double cellWidth, double cellHeight,
        char[,] cells, IReadOnlyList<PlacedWord> words, RenderStats stats, AsciiOptions options)
    {
        ScreenWidth = screenWidth;
        ScreenHeight = screenHeight;
        Columns = columns;
        Rows = rows;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        _cells = cells;
        Stats = stats;
        _options = options;
        Words = words;
    }

    public int ScreenWidth { get; }
    public int ScreenHeight { get; }
    public int Columns { get; }
    public int Rows { get; }
    public double CellWidth { get; }
    public double CellHeight { get; }
    public RenderStats Stats { get; }

    public char this[int row, int column] => _cells[row, column];

    /// <summary>Wiersze siatki bez linijki i naglowka, pelnej szerokosci (spacje na koncu zostaja).</summary>
    public IReadOnlyList<string> Lines
    {
        get
        {
            var lines = new string[Rows];
            var buffer = new char[Columns];
            for (var r = 0; r < Rows; r++)
            {
                for (var c = 0; c < Columns; c++) buffer[c] = _cells[r, c];
                lines[r] = new string(buffer);
            }
            return lines;
        }
    }

    /// <summary>Srodek komorki w pikselach ekranu.</summary>
    /// <summary>Slowa na siatce z ich prawdziwymi ramkami (OCR/UIA) - do precyzyjnego klikania.</summary>
    public IReadOnlyList<PlacedWord> Words { get; }

    /// <summary>
    /// Punkt do klikniecia dla komorki. Na tekscie: z prawdziwej ramki slowa (y = srodek slowa, x = proporcjonalnie
    /// do pozycji litery w slowie) - dokladnosc co do piksela zamiast +-pol komorki. Poza tekstem: srodek komorki.
    /// </summary>
    public (int X, int Y) ClickPoint(int column, int row)
    {
        foreach (var w in Words)
        {
            if (w.Row != row || column < w.StartColumn || column >= w.EndColumn) continue;
            var length = Math.Max(1, w.EndColumn - w.StartColumn);
            var x = w.Source.X + (column - w.StartColumn + 0.5) / length * w.Source.Width;
            return ((int)Math.Round(x), (int)Math.Round(w.Source.Y + w.Source.Height / 2));
        }
        return ToScreen(column, row);
    }

    /// <summary>Punkt klikniecia dla tekstu widocznego na siatce (n-te wystapienie), z prawdziwych ramek slow.</summary>
    public (int X, int Y)? ClickPoint(string text, int occurrence = 0)
    {
        var lines = Lines;
        for (var r = 0; r < lines.Count; r++)
        {
            var from = 0;
            while ((from = lines[r].IndexOf(text, from, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                if (occurrence-- == 0) return ClickPoint(from + text.Length / 2, r);
                from++;
            }
        }
        return null;
    }

    public (int X, int Y) ToScreen(int column, int row)
        => ((int)Math.Round((column + 0.5) * CellWidth), (int)Math.Round((row + 0.5) * CellHeight));

    /// <summary>Komorka, w ktorej lezy piksel ekranu.</summary>
    public (int Column, int Row) ToCell(double x, double y)
        => (AsciiRenderer.CellIndex(x, CellWidth, Columns), AsciiRenderer.CellIndex(y, CellHeight, Rows));

    /// <summary>Pierwsze wystapienie tekstu na siatce (bez rozrozniania wielkosci liter) - wiersz, kolumna poczatku.</summary>
    public (int Column, int Row)? Find(string text)
    {
        var lines = Lines;
        for (var r = 0; r < lines.Count; r++)
        {
            var c = lines[r].IndexOf(text, StringComparison.OrdinalIgnoreCase);
            if (c >= 0) return (c, r);
        }
        return null;
    }

    public override string ToString() => ToText();

    /// <summary>
    /// Tekst dla czlowieka/modelu: naglowek ze wzorem przeliczenia, linijka kolumn (co 10) i numer
    /// wiersza z lewej, siatka w ramce '|' - prawa krawedz ramki to prawa krawedz ekranu.
    /// </summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        var gutter = _options.Ruler ? (Rows - 1).ToString(inv).Length + 1 : 0;

        if (_options.Header)
            sb.Append(inv, $"# screen {ScreenWidth}x{ScreenHeight} px, grid {Columns}x{Rows}, cell {CellWidth:0.##}x{CellHeight:0.##} px; ")
              .Append(inv, $"pixel of cell (col,row) = ((col+0.5)*{CellWidth:0.##}, (row+0.5)*{CellHeight:0.##}) (ClickPoint snaps text cells to the exact word box)\n");

        if (_options.Ruler)
        {
            var ruler = new char[Columns + 2];
            Array.Fill(ruler, ' ');
            for (var c = 0; c < Columns; c += 10)
            {
                var label = c.ToString(inv);
                for (var k = 0; k < label.Length && c + 1 + k < ruler.Length; k++) ruler[c + 1 + k] = label[k];
            }
            sb.Append(' ', gutter).Append(new string(ruler).TrimEnd()).Append('\n');
        }

        var border = "+" + new string('=', Columns) + "+";
        sb.Append(' ', gutter).Append(border).Append('\n');
        var lines = Lines;
        for (var r = 0; r < Rows; r++)
        {
            if (_options.Ruler) sb.Append(r.ToString(inv).PadLeft(gutter - 1)).Append(' ');
            sb.Append('|').Append(lines[r]).Append("|\n");
        }
        sb.Append(' ', gutter).Append(border).Append('\n');
        return sb.ToString();
    }

    /// <summary>Zwarta postac (bez ramki i linijki, z przycietymi spacjami) - mniej tokenow, proporcje traci tylko prawa krawedz.</summary>
    public string ToCompactText() => string.Join('\n', Lines.Select(l => l.TrimEnd())).TrimEnd('\n') + "\n";
}
