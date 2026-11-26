using ScreenText;

/// <summary>Sprawdzenia rdzenia na danych syntetycznych (bez ekranu i OCR).</summary>
internal static class SelfTest
{
    private static int _failed;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) _failed++;
    }

    private static TextLine Line(params (string Text, double X, double Y)[] words)
        => new(words.Select(w => new TextWord(w.Text, w.X, w.Y, w.Text.Length * 8, 14)).ToList());

    public static int Run()
    {
        // 1. Proporcje: 1920x1080, 160 kolumn -> komorka 12x24 -> 45 wierszy; 160/45*... = 16:9 przy aspekcie 2.
        var empty = new ScreenSnapshot(1920, 1080, []);
        var s = AsciiRenderer.Render(empty, new AsciiOptions { Columns = 160 });
        Check(s.Columns == 160 && s.Rows == 45, $"grid 160x45 for 1920x1080 (got {s.Columns}x{s.Rows})");
        var displayed = s.Columns / (s.Rows * 2.0);
        Check(Math.Abs(displayed - 1920.0 / 1080) < 0.05, $"displayed aspect {displayed:0.000} ~ 1.778");
        var tall = AsciiRenderer.Render(new ScreenSnapshot(1080, 1920, []), new AsciiOptions { Columns = 90 });
        Check(tall.Rows == 80, $"portrait 1080x1920 at 90 cols -> 80 rows (got {tall.Rows})");

        // 2. Auto kolumny: litera 8 px -> 1920/8 = 240.
        var auto = AsciiRenderer.Render(new ScreenSnapshot(1920, 1080, [Line(("File", 0, 0)), Line(("Settings", 100, 40))]));
        Check(auto.Columns == 240, $"auto columns from 8 px glyphs = 240 (got {auto.Columns})");

        // 3. Polozenie: slowo w (600, 500) -> kolumna 50, wiersz 20 przy komorce 12x24 (srodek y=507).
        var placed = AsciiRenderer.Render(new ScreenSnapshot(1920, 1080, [Line(("OK", 600, 500)), Line(("Cancel", 1800, 1060))]),
            new AsciiOptions { Columns = 160 });
        Check(placed.Find("OK") == (50, 21), $"'OK' at col 50,row 21 (got {placed.Find("OK")})");
        Check(placed.Find("Cancel") is { Row: 44 } c && c.Column + 6 <= 160, $"'Cancel' near the right edge stays inside the grid ({placed.Find("Cancel")})");
        Check(placed.ToScreen(50, 21) == (606, 516), $"cell (50,21) -> pixel (606,516) (got {placed.ToScreen(50, 21)})");

        // 4. Kolumny tabeli: duza przerwa miedzy slowami zostaje przerwa.
        var table = AsciiRenderer.Render(new ScreenSnapshot(1200, 600, [Line(("Name", 0, 100), ("Size", 600, 100))]),
            new AsciiOptions { Columns = 100 });
        Check(table.Find("Size") is { Column: 50 }, $"table column kept at col 50 (got {table.Find("Size")})");

        // 5. Kolizja: dwie linie w tym samym wierszu nakladajace sie -> druga przesunieta o wiersz.
        var clash = AsciiRenderer.Render(new ScreenSnapshot(800, 480, [Line(("Hello world", 0, 100)), Line(("Again", 40, 102))]),
            new AsciiOptions { Columns = 40 });
        Check(clash.Find("Hello") is not null && clash.Find("Again") is not null && clash.Stats.LinesMoved == 1,
            $"overlapping lines both visible ({clash.Stats})");

        // 6. Slowa w linii nie zlepiaja sie, nawet gdy zaokraglenie daje te sama kolumne.
        var tight = AsciiRenderer.Render(new ScreenSnapshot(400, 200, [Line(("ab", 0, 10), ("cd", 18, 10))]),
            new AsciiOptions { Columns = 20 });
        Check(tight.Find("ab cd") is not null, "words keep at least one space");

        // 7. Tlo: ramka narysowana w pikselach -> '-' i '|' oraz '+' w rogach.
        var px = new byte[400 * 200];
        Array.Fill(px, (byte)240);
        for (var x = 40; x <= 360; x++) { px[40 * 400 + x] = 40; px[160 * 400 + x] = 40; }
        for (var y = 40; y <= 160; y++) { px[y * 400 + 40] = 40; px[y * 400 + 360] = 40; }
        var boxed = AsciiRenderer.Render(new ScreenSnapshot(400, 200, [Line(("Inside", 120, 90))], new GrayImage(400, 200, px)),
            new AsciiOptions { Columns = 40 });
        var lines = boxed.Lines;
        Check(lines[2].Contains("-----"), $"top edge drawn: '{lines[2]}'");
        Check(lines.Count(l => l.Length > 4 && l[4] == '|') >= 3, "left edge drawn as '|'");
        Check(lines[2].IndexOf('+') is >= 3 and <= 5, $"corner '+' in row 2 at col 4: '{lines[2]}'");
        Check(lines[2][36] == '+' && lines[8][4] == '+' && lines[8][36] == '+', $"all four corners are '+': '{lines[2]}' / '{lines[8]}'");
        Check(boxed.Find("Inside") is not null, "text inside the box");

        // 8. Znaczniki: [7] obok kontrolki.
        var marked = AsciiRenderer.Render(new ScreenSnapshot(800, 400, [Line(("Save", 400, 200))], null,
            [new ScreenMark("7", 380, 195, 60, 20)]), new AsciiOptions { Columns = 80 });
        Check(marked.Find("[7]") is not null && marked.Find("Save") is not null, $"mark [7] placed ({marked.Stats})");

        Console.WriteLine(_failed == 0 ? "ALL OK" : $"{_failed} FAILED");
        Console.WriteLine();
        Console.Write(boxed.ToText());
        return _failed == 0 ? 0 : 1;
    }
}
