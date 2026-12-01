using System.Globalization;
using System.Text;

namespace ScreenText;

/// <summary>Klikalna kontrolka w legendzie pod siatka: numer, rola, nazwa, komorka i dokladny punkt klikniecia.</summary>
public sealed record ControlEntry(int Number, ScreenElement Element, int Column, int Row, int ClickX, int ClickY, bool TextOnGrid);

/// <summary>
/// Legenda kontrolek dla sterowania: siatka pokazuje uklad, a tu sa dokladne punkty klikniecia z UIA
/// (srodek ramki, nie srodek komorki). Tylko kontrolki naprawde widoczne: ich tekst jest na siatce albo
/// w ramce cos narysowano (przycisk-ikona). Ukryte "po najechaniu" i przewiniete poza widok odpadaja.
/// </summary>
public static class ControlList
{
    public static List<ControlEntry> Build(AsciiScreen screen, ScreenSnapshot snapshot, double inkDeviation = 10)
    {
        var lines = screen.Lines;
        var result = new List<ControlEntry>();
        var seen = new HashSet<(int, int, int, int)>();
        foreach (var e in (snapshot.Elements ?? []).OrderBy(e => e.Y).ThenBy(e => e.X))
        {
            if (!e.Enabled || e.Role is ElementRole.Text or ElementRole.Other) continue;
            if (e.Width < 4 || e.Height < 4 || e.Height > screen.CellHeight * 4) continue;
            if (!seen.Add(((int)e.X, (int)e.Y, (int)e.Width, (int)e.Height))) continue;

            var (c0, r0) = screen.ToCell(e.X, e.Y);
            var (c1, r1) = screen.ToCell(e.Right - 0.01, e.Bottom - 0.01);
            var key = Similarity.Normalize(Fusion.DisplayText(e).Length > 0 ? Fusion.DisplayText(e) : e.Name);
            var onGrid = false;
            if (key.Length > 0)
                for (var r = r0; r <= r1 && !onGrid; r++)
                    onGrid = Coverage.Locate(lines[r], Math.Max(0, c0 - 1), Math.Min(screen.Columns, c1 + 2), key) is not null;
            if (!onGrid && (snapshot.Image is null || Deviation(snapshot, e) < inkDeviation)) continue;

            var (col, row) = screen.ToCell(e.CenterX, e.CenterY);
            result.Add(new ControlEntry(result.Count + 1, e, col, row, (int)Math.Round(e.CenterX), (int)Math.Round(e.CenterY), onGrid));
        }
        return result;
    }

    public static string Format(IReadOnlyList<ControlEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append("# controls: entry #N role \"name\" [state] @col,row -> click x,y (exact pixel)\n");
        foreach (var c in entries)
        {
            var e = c.Element;
            var name = (e.Name.Length > 0 ? e.Name : e.Value ?? "").Replace("\"", "'");
            if (name.Length > 60) name = name[..57] + "...";
            sb.Append(CultureInfo.InvariantCulture, $"entry #{c.Number} {e.Role} \"{name}\"");
            if (e.Role is ElementRole.Edit or ElementRole.ComboBox && !string.IsNullOrEmpty(e.Value) && e.Value != e.Name)
                sb.Append(CultureInfo.InvariantCulture, $" value=\"{Clip(e.Value)}\"");
            if (e.Checked is { } on) sb.Append(on ? " [checked]" : " [unchecked]");
            if (e.Selected) sb.Append(" [selected]");
            if (e.Focused) sb.Append(" [focused]");
            if (!c.TextOnGrid) sb.Append(" (icon)");
            sb.Append(CultureInfo.InvariantCulture, $" @{c.Column},{c.Row} -> {c.ClickX},{c.ClickY}\n");
        }
        return sb.ToString();
    }

    private static string Clip(string text) => (text.Length > 40 ? text[..37] + "..." : text).Replace("\"", "'");

    private static double Deviation(ScreenSnapshot s, ScreenElement e)
    {
        var img = s.Image!;
        double sx = (double)img.Width / s.Width, sy = (double)img.Height / s.Height;
        var x0 = Math.Clamp((int)(e.X * sx), 0, img.Width - 1);
        var y0 = Math.Clamp((int)(e.Y * sy), 0, img.Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(e.Right * sx), x0 + 1, img.Width);
        var y1 = Math.Clamp((int)Math.Ceiling(e.Bottom * sy), y0 + 1, img.Height);
        long sum = 0, sum2 = 0, n = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++) { int v = img[x, y]; sum += v; sum2 += v * v; n++; }
        var mean = (double)sum / n;
        return Math.Sqrt(Math.Max(0, (double)sum2 / n - mean * mean));
    }
}
