using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>Okno najwyzszego poziomu tak, jak widzi je klient. Kolejnosc listy = kolejnosc Z (pierwsze na wierzchu).</summary>
internal sealed record WindowInfo(
    long Hwnd, string Title, string Process, uint Pid, int X, int Y, int Width, int Height,
    bool Minimized, bool Maximized, bool Foreground);

[SupportedOSPlatform("windows")]
internal static class DesktopWindows
{
    /// <summary>Widoczne okna z tytulem, od wierzchu. Bez okien zakrytych przez DWM i bez naszego wlasnego.</summary>
    public static List<WindowInfo> List()
    {
        var foreground = Native.GetForegroundWindow();
        var own = (uint)Environment.ProcessId;
        var result = new List<WindowInfo>();

        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd) || Native.IsCloaked(hwnd)) return true;
            var title = Native.WindowTitle(hwnd);
            if (title.Length == 0) return true;

            Native.GetWindowThreadProcessId(hwnd, out var pid);
            var r = Native.WindowBounds(hwnd);
            var minimized = Native.IsIconic(hwnd);
            if (!minimized && (r.Right - r.Left <= 1 || r.Bottom - r.Top <= 1)) return true;

            result.Add(new WindowInfo(
                hwnd.ToInt64(), title, Native.ProcessName(pid), pid,
                r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                minimized, Native.IsZoomed(hwnd), hwnd == foreground));
            return true;
        }, IntPtr.Zero);

        // Wlasne okno assist pokazujemy tylko gdy nic innego nie ma - agent nie powinien w nie klikac.
        return result.Where(w => w.Pid != own).ToList() is { Count: > 0 } others ? others : result;
    }

    /// <summary>
    /// Szuka okna: po uchwycie, po tytule (z * i ? jako maska, bez nich - fragment tytulu) i/lub po
    /// nazwie procesu. Bez kryteriow - okno na pierwszym planie.
    /// </summary>
    public static WindowInfo? Find(string? title, string? process, long? hwnd)
    {
        var all = List();
        if (hwnd is { } handle) return all.FirstOrDefault(w => w.Hwnd == handle);
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(process))
            return all.FirstOrDefault(w => w.Foreground) ?? all.FirstOrDefault(w => !w.Minimized);

        return all.FirstOrDefault(w =>
            (string.IsNullOrWhiteSpace(title) || TextMatch.Matches(w.Title, title))
            && (string.IsNullOrWhiteSpace(process) || TextMatch.Matches(w.Process, process)));
    }

    /// <summary>
    /// Przenosi okno na pierwszy plan. Windows nie pozwala procesowi w tle "kradnac" fokusu - krotkie
    /// nacisniecie Alt (jak robi to sam system) zdejmuje te blokade.
    /// </summary>
    public static bool Activate(IntPtr hwnd)
    {
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        if (Native.GetForegroundWindow() == hwnd) return true;

        InputSender.TapAlt();
        Native.BringWindowToTop(hwnd);
        Native.SetForegroundWindow(hwnd);
        for (var i = 0; i < 10 && Native.GetForegroundWindow() != hwnd; i++) Thread.Sleep(30);
        return Native.GetForegroundWindow() == hwnd;
    }
}

/// <summary>Porownanie tekstu dla selektorow: z * lub ? - maska calego tekstu, bez nich - fragment. Bez rozroznienia wielkosci liter.</summary>
internal static class TextMatch
{
    public static bool Matches(string? text, string pattern)
    {
        text ??= "";
        if (pattern.IndexOfAny(['*', '?']) < 0)
            return text.Contains(pattern, StringComparison.OrdinalIgnoreCase);

        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }
}
