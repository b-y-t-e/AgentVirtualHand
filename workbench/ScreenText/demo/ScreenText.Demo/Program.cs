using System.Diagnostics;
using System.Globalization;
using System.Text;
using ScreenText;
using ScreenText.Windows;

Console.OutputEncoding = Encoding.UTF8;
ScreenGrabber.EnableDpiAwareness();

string? image = null, output = null, language = null, window = null, saveDir = null;
int? columns = null;
int? tour = null;
var aspect = 2.0;
var upscale = 3.0;
var upscale2 = 2.0;
var background = BackgroundMode.Outline;
var ruler = true;
var compact = false;
var useUia = true;
var refs = false;
var list = false;
var misses = false;

for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--selftest": return SelfTest.Run();
        case "--list": list = true; break;
        case "--tour":
            tour = 8;
            if (i + 1 < args.Length && int.TryParse(args[i + 1], out var n)) { tour = n; i++; }
            break;
        case "--window": window = Next(); break;
        case "--save-dir": saveDir = Next(); break;
        case "--image": image = Next(); break;
        case "--out": output = Next(); break;
        case "--lang": language = Next(); break;
        case "--cols": columns = int.Parse(Next()); break;
        case "--aspect": aspect = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--upscale": upscale = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--bg": background = Enum.Parse<BackgroundMode>(Next(), ignoreCase: true); break;
        case "--no-uia": useUia = false; break;
        case "--refs": refs = true; break;
        case "--no-ruler": ruler = false; break;
        case "--compact": compact = true; break;
        case "--upscale2": upscale2 = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--misses": misses = true; break;
        default:
            Console.Error.WriteLine("""
                usage: screentext-demo [--window title] [--image file.png] [--cols N] [--aspect 2.0]
                                       [--bg none|outline|shade] [--lang pl] [--upscale 3] [--upscale2 2|0] [--no-uia] [--refs]
                                       [--no-ruler] [--compact] [--out file.txt]
                       screentext-demo --list
                       screentext-demo --tour [N] [--save-dir dir]   activate N windows in turn, save png+txt+report
                       screentext-demo --selftest
                Without --image captures the primary screen (after activating --window, if given).
                """);
            return 2;
    }
}

var options = new AsciiOptions
{
    Columns = columns, CellAspect = aspect, Background = background, Ruler = ruler, Header = ruler, UseElements = useUia,
};

if (list)
{
    foreach (var w in DesktopWindows.List()) Console.WriteLine(w);
    return 0;
}

var reader = new DesktopReader { Language = language, Upscale = upscale, SecondUpscale = upscale2, UseUia = useUia, UseRegionOcr = useUia };
if (tour is { } count) return await Tour.RunAsync(count, saveDir, options, reader, window);

if (window is not null)
{
    var target = DesktopWindows.List().FirstOrDefault(w => w.Title.Contains(window, StringComparison.OrdinalIgnoreCase)
                                                           || w.Process.Equals(window, StringComparison.OrdinalIgnoreCase));
    if (target is null) { Console.Error.WriteLine($"No window matches '{window}'."); return 1; }
    if (!DesktopWindows.Activate(target.Hwnd)) Console.Error.WriteLine("warning: could not bring the window to the front");
    await Task.Delay(500);
}

var clock = Stopwatch.StartNew();
var read = image is null ? await reader.ReadScreenAsync() : await reader.ReadAsync(await WinOcr.LoadImageAsync(image), live: false);
var snapshot = read.Snapshot;
var controls = new List<ControlEntry>();
var screen = AsciiRenderer.Render(snapshot, options);
if (refs)
{
    controls = ControlList.Build(screen, snapshot);
    var marks = controls.Select(c => new ScreenMark(c.Number.ToString(CultureInfo.InvariantCulture), c.Element.X, c.Element.Y, c.Element.Width, c.Element.Height)).ToList();
    screen = AsciiRenderer.Render(snapshot with { Marks = marks }, options);
}
else if (snapshot.Elements is { Count: > 0 }) controls = ControlList.Build(screen, snapshot);

var text = compact ? screen.ToCompactText() : screen.ToText();
if (controls.Count > 0) text += "\n" + ControlList.Format(controls);
if (output is null) Console.Write(text);
else File.WriteAllText(output, text, new UTF8Encoding(false));
Console.Error.WriteLine($"total {clock.ElapsedMilliseconds} ms (ocr {read.OcrMs}, uia {read.UiaMs}, region ocr {read.RegionMs}: {read.RegionCandidates} boxes -> {read.RegionWords} words); {text.Length} chars");
Console.Error.WriteLine(screen.Stats);
if (snapshot.Elements is { Count: > 0 } els)
{
    var coverage = Coverage.Measure(screen, els);
    Console.Error.WriteLine($"{read.UiaReport}; coverage {coverage}");
    if (misses)
    {
        foreach (var m in coverage.Missed) Console.Error.WriteLine($"  missed: {m.Role} \"{m.Name}\" value=\"{m.Value}\" @{(int)m.X},{(int)m.Y} {(int)m.Width}x{(int)m.Height}");
        foreach (var m in coverage.ClickMisses) Console.Error.WriteLine($"  click miss: {m.Role} \"{m.Name}\" @{(int)m.X},{(int)m.Y} {(int)m.Width}x{(int)m.Height}");
    }
}
return 0;
