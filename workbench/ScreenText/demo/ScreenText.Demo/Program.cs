using System.Diagnostics;
using System.Text;
using ScreenText;
using ScreenText.Windows;

Console.OutputEncoding = Encoding.UTF8;
ScreenGrabber.EnableDpiAwareness();

string? image = null, output = null, language = null;
int? columns = null;
var aspect = 2.0;
var background = BackgroundMode.Outline;
var ruler = true;
var compact = false;
var upscale = 2.0;

for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--selftest": return SelfTest.Run();
        case "--image": image = Next(); break;
        case "--out": output = Next(); break;
        case "--lang": language = Next(); break;
        case "--cols": columns = int.Parse(Next()); break;
        case "--aspect": aspect = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
        case "--bg": background = Enum.Parse<BackgroundMode>(Next(), ignoreCase: true); break;
        case "--no-ruler": ruler = false; break;
        case "--compact": compact = true; break;
        case "--upscale": upscale = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
        default:
            Console.Error.WriteLine("""
                usage: screentext-demo [--image file.png] [--cols N] [--aspect 2.0] [--bg none|outline|shade]
                                  [--lang pl] [--upscale 2] [--no-ruler] [--compact] [--out file.txt] | --selftest
                Without --image captures the primary screen.
                """);
            return 2;
    }
}

var options = new AsciiOptions { Columns = columns, CellAspect = aspect, Background = background, Ruler = ruler, Header = ruler };
var clock = Stopwatch.StartNew();
var frame = image is null ? ScreenGrabber.CapturePrimary() : await WinOcr.LoadImageAsync(image);
var captured = clock.ElapsedMilliseconds;
var lines = await WinOcr.RecognizeAsync(frame, language, upscale);
var recognized = clock.ElapsedMilliseconds;
var screen = AsciiRenderer.Render(new ScreenSnapshot(frame.Width, frame.Height, lines, frame.ToGray()), options);
var rendered = clock.ElapsedMilliseconds;

var text = compact ? screen.ToCompactText() : screen.ToText();
if (output is null) Console.Write(text);
else File.WriteAllText(output, text, new UTF8Encoding(false));
Console.Error.WriteLine($"capture {captured} ms, ocr {recognized - captured} ms, render {rendered - recognized} ms; " +
                        $"{text.Length} chars; {screen.Stats}");
return 0;
