using System.Globalization;
using System.Net;
using System.Text;
using ScreenText;
using ScreenText.Windows;

/// <summary>
/// Test na zywym pulpicie: kolejno wyciaga na wierzch kilka okien, robi zrzut calego ekranu i zapisuje
/// obok siebie PNG, ASCII po fuzji (.txt, z legenda kontrolek), ASCII z samego OCR (.ocr.txt), raport
/// z miarami oraz index.html (zrzut i ASCII obok siebie). Na koniec przywraca okno z pierwszego planu.
/// </summary>
internal static class Tour
{
    public static async Task<int> RunAsync(int count, string? saveDir, AsciiOptions options, DesktopReader reader, string? only)
    {
        saveDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ScreenText-tests",
            DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(saveDir);

        var original = DesktopWindows.Foreground();
        if (IsRemoteSession(original)) original = 0;
        var restored = new List<nint>(); // byly zminimalizowane - po tescie wracaja do paska zadan
        var windows = DesktopWindows.List()
            .Where(w => w.Minimized || (w.Width >= 300 && w.Height >= 200))
            .Where(w => w.Title != "Program Manager")
            .Where(w => w.Title.Length > 0 && w.Process != "?")
            .Where(w => !w.Process.StartsWith("screentext", StringComparison.OrdinalIgnoreCase))
            .Where(w => !IsRemoteSession(w.Title, w.Process))
            .Where(w => only is null || w.Title.Contains(only, StringComparison.OrdinalIgnoreCase) || w.Process.Contains(only, StringComparison.OrdinalIgnoreCase))
            .Take(count)
            .ToList();

        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture, $"ScreenText tour {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {windows.Count} windows\n");
        report.Append("coverage = share of visible UIA names found on the grid near their box (all named controls / Text only)\n");
        report.Append("click    = of the names found, how many have their click point (ClickPoint: the exact word box) inside the control\n");
        report.Append("ocr = OCR of the whole screen only;  fused = + UI Automation + OCR of unread control boxes (final .txt)\n\n");
        var html = new StringBuilder(HtmlHead);
        var totals = new List<(Coverage.Result Ocr, Coverage.Result Fused)>();

        try
        {
            for (var i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (IsRemoteSession(w.Hwnd)) continue;
                var name = $"{i + 1:00}-{Safe(w.Process)}-{Safe(w.Title)}";
                Console.Error.WriteLine($"[{i + 1}/{windows.Count}] {w.Process}: {w.Title}");
                if (w.Minimized) restored.Add(w.Hwnd);
                // Alt trafilby do aktualnego okna, ktore moze nalezec do sesji zdalnej.
                var active = DesktopWindows.Activate(w.Hwnd, sendAlt: false);
                await Task.Delay(700); // animacja pojawienia sie okna, odmalowanie

                var read = await reader.ReadScreenAsync();
                var snap = read.Snapshot;
                var fused = AsciiRenderer.Render(snap, options);
                var ocrOnly = AsciiRenderer.Render(snap with { Lines = read.OcrLines, Elements = null }, options);
                var controls = ControlList.Build(fused, snap);

                var fusedAll = Coverage.Measure(fused, snap.Elements ?? []);
                var ocrAll = Coverage.Measure(ocrOnly, snap.Elements ?? []);
                var fusedText = Coverage.Measure(fused, snap.Elements ?? [], textOnly: true);
                var ocrText = Coverage.Measure(ocrOnly, snap.Elements ?? [], textOnly: true);
                totals.Add((ocrAll, fusedAll));

                var fusedTxt = fused.ToText() + "\n" + ControlList.Format(controls);
                await WinOcr.SavePngAsync(read.Frame, Path.Combine(saveDir, name + ".png"));
                await File.WriteAllTextAsync(Path.Combine(saveDir, name + ".txt"), fusedTxt, new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(saveDir, name + ".ocr.txt"), ocrOnly.ToText(), new UTF8Encoding(false));

                report.Append(CultureInfo.InvariantCulture, $"{name}\n");
                report.Append(CultureInfo.InvariantCulture, $"  window: {w.Process} \"{w.Title}\" {w.Width}x{w.Height}{(active ? "" : "  (NOT activated)")}\n");
                report.Append(CultureInfo.InvariantCulture, $"  time: ocr {read.OcrMs} ms, uia {read.UiaMs} ms (parallel), region ocr {read.RegionMs} ms ({read.RegionCandidates} boxes -> {read.RegionWords} words)\n");
                report.Append(CultureInfo.InvariantCulture, $"  {read.UiaReport}\n");
                report.Append(CultureInfo.InvariantCulture, $"  coverage all : ocr {ocrAll}  ->  fused {fusedAll}\n");
                report.Append(CultureInfo.InvariantCulture, $"  coverage text: ocr {ocrText}  ->  fused {fusedText}\n");
                report.Append(CultureInfo.InvariantCulture, $"  {fused.Stats}; controls listed {controls.Count}\n");
                foreach (var m in fusedText.Missed.Take(10))
                    report.Append(CultureInfo.InvariantCulture, $"    missed text: \"{m.Name}\" @{(int)m.X},{(int)m.Y} {(int)m.Width}x{(int)m.Height}\n");
                foreach (var m in fusedAll.ClickMisses.Take(6))
                    report.Append(CultureInfo.InvariantCulture, $"    click miss: {m.Role} \"{m.Name}\" @{(int)m.X},{(int)m.Y} {(int)m.Width}x{(int)m.Height}\n");
                report.Append('\n');

                html.Append(CultureInfo.InvariantCulture,
                    $"<h2>{Enc(name)}</h2><p>coverage {Enc(fusedAll.ToString())} (OCR only {Enc(ocrAll.ToString())}) · " +
                    $"<a href=\"{Uri.EscapeDataString(name)}.txt\">txt</a> · <a href=\"{Uri.EscapeDataString(name)}.ocr.txt\">ocr only</a></p>" +
                    $"<div class=row><img src=\"{Uri.EscapeDataString(name)}.png\"><pre>{Enc(fusedTxt)}</pre></div>\n");
                Console.Error.WriteLine($"   all {ocrAll} -> {fusedAll};  text {ocrText} -> {fusedText}");
            }
        }
        finally
        {
            foreach (var hwnd in restored) DesktopWindows.Minimize(hwnd);
            if (original != 0 && !IsRemoteSession(original)) DesktopWindows.Activate(original, sendAlt: false);
        }

        if (totals.Count > 0)
        {
            int Sum(Func<Coverage.Result, int> f, bool fusedSide) => totals.Sum(t => f(fusedSide ? t.Fused : t.Ocr));
            var summary = $"TOTAL coverage: ocr {Sum(r => r.Found, false)}/{Sum(r => r.Total, false)}, " +
                          $"fused {Sum(r => r.Found, true)}/{Sum(r => r.Total, true)}; click hits {Sum(r => r.ClickHits, true)}/{Sum(r => r.Found, true)}\n";
            report.Insert(0, summary);
            Console.Error.WriteLine(summary.TrimEnd());
        }
        await File.WriteAllTextAsync(Path.Combine(saveDir, "report.txt"), report.ToString(), new UTF8Encoding(false));
        html.Append("<h2>report</h2><pre>").Append(Enc(report.ToString())).Append("</pre></body></html>");
        await File.WriteAllTextAsync(Path.Combine(saveDir, "index.html"), html.ToString(), new UTF8Encoding(false));
        Console.WriteLine(saveDir);
        return 0;
    }

    private static readonly string[] RemoteSessionProcesses = ["mstsc", "msrdc"];
    private static readonly string[] RemoteSessionTitles = ["Remote Desktop", "Pulpit zdalny", "pulpitu zdalnego"];

    private static bool IsRemoteSession(nint hwnd)
    {
        if (hwnd == 0) return false;
        var (title, process) = DesktopWindows.GetTitleAndProcess(hwnd);
        return IsRemoteSession(title, process);
    }

    private static bool IsRemoteSession(string title, string process)
        => RemoteSessionProcesses.Contains(process, StringComparer.OrdinalIgnoreCase)
           || RemoteSessionTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));

    private const string HtmlHead = """
        <!doctype html><html><head><meta charset="utf-8"><title>ScreenText tour</title><style>
        body{background:#1b1d22;color:#ddd;font:14px system-ui;margin:16px}
        a{color:#7cc4ff} h2{font-size:16px;margin:28px 0 4px}
        .row{display:flex;gap:12px;align-items:flex-start}
        .row img{width:38%;border:1px solid #444}
        pre{font:11px/1.0 Consolas,monospace;background:#0f1115;padding:8px;overflow:auto;margin:0;flex:1;max-height:92vh}
        </style></head><body><h1>ScreenText - live desktop test</h1>
        <p>Left: screenshot. Right: what the agent gets (ASCII grid with the screen's proportions + list of clickable controls).</p>
        """;

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private static string Safe(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        var s = sb.ToString().Trim('_', '.');
        while (s.Contains("__")) s = s.Replace("__", "_");
        return s.Length > 40 ? s[..40] : s;
    }
}
