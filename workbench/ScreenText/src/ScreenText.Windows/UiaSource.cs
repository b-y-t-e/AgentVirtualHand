using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace ScreenText.Windows;

/// <summary>
/// Kontrolki z UI Automation dla obszaru ekranu: okna od wierzchu, jedno zapytanie FindAllBuildCache na okno
/// (wszystkie wlasciwosci w jednym przejsciu przez proces aplikacji), potem filtr zasloniecia:
/// srodek kontrolki musi lezec w jej wlasnym oknie (WindowFromPoint), inaczej to, co pod spodem, wyszloby na wierzch.
/// Wolac z watku MTA (watki puli sa MTA).
/// </summary>
public sealed class UiaSource
{
    private const int NameProperty = 30005, BoundsProperty = 30001, TypeProperty = 30003, EnabledProperty = 30010,
        OffscreenProperty = 30022, PasswordProperty = 30019, FocusProperty = 30008, ValueProperty = 30045,
        ToggleProperty = 30086, SelectedProperty = 30079;

    private readonly IUIAutomation _uia = new CUIAutomation8();

    public int MaxWindows { get; init; } = 12;
    public int MaxElementsPerWindow { get; init; } = 5000;
    public TimeSpan WindowBudget { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Ostatni przebieg: ile okien, kontrolek, ile odrzucono jako zasloniete, czas.</summary>
    public string LastReport { get; private set; } = "";

    /// <summary>Kontrolki w obszarze (wspolrzedne fizyczne ekranu); wynik we wspolrzednych obszaru (0,0 = left,top).</summary>
    public List<ScreenElement> Collect(int left, int top, int width, int height)
    {
        var clock = Stopwatch.StartNew();
        var cache = _uia.CreateCacheRequest();
        foreach (var id in new[] { NameProperty, BoundsProperty, TypeProperty, EnabledProperty, OffscreenProperty,
                     PasswordProperty, FocusProperty, ValueProperty, ToggleProperty, SelectedProperty })
            cache.AddProperty(id);
        var condition = _uia.CreateAndCondition(_uia.ControlViewCondition,
            _uia.CreatePropertyCondition(OffscreenProperty, false));
        // Cale poddrzewo w jednym wywolaniu, z hierarchia - potrzebna do przyciecia do przodkow.
        cache.TreeScope = TreeScope.TreeScope_Subtree;
        cache.TreeFilter = condition;

        var area = (L: left, T: top, R: left + width, B: top + height);
        var windows = DesktopWindows.List()
            .Where(w => !w.Minimized && w.Left < area.R && w.Left + w.Width > area.L && w.Top < area.B && w.Top + w.Height > area.T)
            .Take(MaxWindows)
            .ToList();

        // Okna calkiem zasloniete (np. przez zmaksymalizowane) pomijamy - zapytanie UIA kosztuje setki ms.
        var visible = windows.Where(w => IsVisible(w, area)).ToList();
        // Okno, ktore ostatnio nie zdazylo (np. WhatsApp/WebView2 wisi na UIA), pomijamy przez minute.
        var skipped = visible.Where(w => _slowUntil.TryGetValue(w.Hwnd, out var until) && until > DateTime.UtcNow).ToList();
        visible = visible.Except(skipped).ToList();
        var queries = visible.Select(w => (Window: w, Task: Task.Run(() => Query(w.Hwnd, condition, cache)))).ToList();
        var deadline = Stopwatch.StartNew();

        var result = new List<ScreenElement>();
        int total = 0, hidden = 0, timedOut = 0;
        var slow = new List<string>();
        _clipped = 0;
        foreach (var (window, query) in queries)
        {
            var remaining = WindowBudget - deadline.Elapsed;
            if (!query.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
            {
                timedOut++;
                slow.Add(window.Process);
                _slowUntil[window.Hwnd] = DateTime.UtcNow.AddMinutes(1);
                continue;
            }
            foreach (var e in query.Result)
            {
                total++;
                var cx = (int)(e.X + e.Width / 2);
                var cy = (int)(e.Y + e.Height / 2);
                if (cx < area.L || cx >= area.R || cy < area.T || cy >= area.B) continue;
                if (DesktopWindows.RootAt(cx, cy) != window.Hwnd) { hidden++; continue; }
                result.Add(e with { X = e.X - left, Y = e.Y - top });
            }
        }
        LastReport = $"uia: {visible.Count}/{windows.Count} windows visible, {total} elements, {hidden} occluded, {_clipped} clipped, {skipped.Count} skipped as slow, {timedOut} timed out{(slow.Count > 0 ? " (" + string.Join(", ", slow) + ")" : "")}, kept {result.Count}, {clock.ElapsedMilliseconds} ms";
        return result;
    }

    /// <summary>Czy choc jeden z siatki punktow okna (w obszarze) nalezy do tego okna.</summary>
    private static bool IsVisible(WindowInfo w, (int L, int T, int R, int B) area)
    {
        int x0 = Math.Max(w.Left, area.L), y0 = Math.Max(w.Top, area.T);
        int x1 = Math.Min(w.Left + w.Width, area.R), y1 = Math.Min(w.Top + w.Height, area.B);
        for (var j = 0; j < 10; j++)
            for (var i = 0; i < 16; i++)
            {
                var x = x0 + (int)((i + 0.5) * (x1 - x0) / 16);
                var y = y0 + (int)((j + 0.5) * (y1 - y0) / 10);
                if (DesktopWindows.RootAt(x, y) == w.Hwnd) return true;
            }
        return false;
    }

    /// <summary>
    /// Kontrolki okna z przycieciem do przodkow: element listy przewiniety poza widok ma ramke poza ramka
    /// listy (UIA i tak zglasza go jako widoczny) - odpada; czesciowo widoczny dostaje ramke przycieta.
    /// </summary>
    private List<ScreenElement> Query(nint hwnd, IUIAutomationCondition condition, IUIAutomationCacheRequest cache)
    {
        var list = new List<ScreenElement>();
        try
        {
            var root = _uia.ElementFromHandle(hwnd).BuildUpdatedCache(cache);
            var r = root.CachedBoundingRectangle;
            Walk(root, (r.left, r.top, r.right, r.bottom), 0);
            return list;
        }
        catch (Exception)
        {
            // Blad providera uniewaznia wszystkie kontrolki tego okna, takze juz odczytane.
            return [];
        }

        void Walk(IUIAutomationElement parent, (int L, int T, int R, int B) clip, int depth)
        {
            if (depth > 60 || list.Count >= MaxElementsPerWindow) return;
            IUIAutomationElementArray? children;
            try { children = parent.GetCachedChildren(); }
            catch (COMException) { return; } // galaz zniknela w trakcie - reszta okna zostaje
            if (children is null) return;
            for (var i = 0; i < children.Length && list.Count < MaxElementsPerWindow; i++)
            {
                try
                {
                    var element = children.GetElement(i);
                    var b = element.CachedBoundingRectangle;
                    var own = (L: b.left, T: b.top, R: b.right, B: b.bottom);
                    var hasArea = own.R - own.L >= 2 && own.B - own.T >= 2;
                    var visible = Intersect(own, clip);
                    Describe(element, own, visible);
                    // Kontener z pusta ramka (zdarza sie w Chromium) nie przycina dzieci.
                    Walk(element, hasArea ? visible : clip, depth + 1);
                }
                catch (COMException) { } // kontrolka zniknela w trakcie (zamkniete menu, podpowiedz)
            }
        }

        void Describe(IUIAutomationElement element, (int L, int T, int R, int B) own, (int L, int T, int R, int B) visible)
        {
            var role = Role(element.CachedControlType);
            if (role is null) return;
            int w = own.R - own.L, h = own.B - own.T;
            if (w < 2 || h < 2) return;
            // Widoczna musi byc wiekszosc wysokosci (tekst uciety w pol nie jest czytelny) i choc kawalek szerokosci.
            int vw = visible.R - visible.L, vh = visible.B - visible.T;
            if (vw < 4 || vh < h * 0.6) { Interlocked.Increment(ref _clipped); return; }

            var name = Clean(element.CachedName);
            string? value = null;
            if (element.CachedIsPassword == 0 && element.GetCachedPropertyValue(ValueProperty) is string v) value = Clean(v);
            bool? isChecked = element.GetCachedPropertyValue(ToggleProperty) is int toggle ? toggle == 1 : null;
            var selected = element.GetCachedPropertyValue(SelectedProperty) is bool s && s;
            if (name.Length == 0 && value is null && isChecked is null && role is not (ElementRole.Edit or ElementRole.ComboBox)) return;

            list.Add(new ScreenElement(role.Value, name, visible.L, visible.T, vw, vh)
            {
                Value = value,
                Checked = isChecked,
                Enabled = element.CachedIsEnabled != 0,
                Selected = selected,
                Focused = element.CachedHasKeyboardFocus != 0,
            });
        }
    }

    private int _clipped;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, DateTime> _slowUntil = new();

    private static (int L, int T, int R, int B) Intersect((int L, int T, int R, int B) a, (int L, int T, int R, int B) b)
    {
        var l = Math.Max(a.L, b.L); var t = Math.Max(a.T, b.T);
        var r = Math.Min(a.R, b.R); var bo = Math.Min(a.B, b.B);
        return r > l && bo > t ? (l, t, r, bo) : (l, t, l, t);
    }

    private static ElementRole? Role(int controlType) => controlType switch
    {
        50000 or 50031 => ElementRole.Button,       // Button, SplitButton
        50002 => ElementRole.CheckBox,
        50003 => ElementRole.ComboBox,
        50004 => ElementRole.Edit,
        50005 => ElementRole.Hyperlink,
        50007 => ElementRole.ListItem,
        50011 => ElementRole.MenuItem,
        50013 => ElementRole.RadioButton,
        50019 => ElementRole.TabItem,
        50020 => ElementRole.Text,
        50024 => ElementRole.TreeItem,
        50035 => ElementRole.HeaderItem,
        50029 => ElementRole.DataItem,
        _ => null, // kontenery (Pane, Group, Window, Document...) - ich tekst to tekst dzieci albo za dlugi
    };

    private static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text;
    }
}
