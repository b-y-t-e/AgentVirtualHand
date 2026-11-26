# ScreenText - the desktop as ASCII, with the screen's proportions

An alternative to a screenshot for a model without vision, or one saving tokens. The screen is turned into a
character grid: OCR text sits where it is on screen, and window/panel frames are drawn as `- | +`.
Graphics (icons, images) show as `:`. A grid cell is `W x 2W` px (a monospace glyph is about twice as
tall as it is wide). Shown in a fixed-width font, the grid has the screen's proportions. Every cell maps
back to a pixel, so you can click on what you see.

Workbench: it is not part of `AgentVirtualHand.slnx` and has no AVH dependencies.

```
src/ScreenText            core, net10.0, no dependencies: OCR words (+ optional gray pixels) -> AsciiScreen
src/ScreenText.Windows    GDI capture + Windows.Media.Ocr called directly through CsWinRT (no PowerShell)
demo/ScreenText.Demo      screentext-demo.exe: the screen or a file -> text; --selftest
```

```bash
dotnet build -c Release ScreenText.slnx
screentext-demo                       # primary screen to stdout
screentext-demo --image shot.png --cols 160 --bg shade --out screen.txt
screentext-demo --compact             # no frame or ruler, trailing spaces trimmed (fewer tokens)
screentext-demo --selftest
```

API:

```csharp
ScreenGrabber.EnableDpiAwareness();
var screen = await DesktopAscii.CaptureAsync(new AsciiOptions { Columns = 160 });
Console.Write(screen.ToText());
var (col, row) = screen.Find("Commit")!.Value;
var (x, y) = screen.ToScreen(col, row);   // pixel to click
```

The core accepts OCR from any engine (`TextLine`/`TextWord` with pixel boxes) and `ScreenMark`
(e.g. UI Automation refs `[17]`). That lets AVH-assist feed it UiTree + its own OCR.

## How it works

1. **Grid**: `Columns` given, or picked automatically so a cell is as wide as the median letter on screen
   (text then fits its own boxes). `Rows = round(H / (W/Columns * CellAspect))`.
2. **Background** (from pixels): per cell, the longest continuous brightness edge horizontally/vertically
   -> `-`/`|`. Lines shorter than 3 cells are dropped (underlines, letter strokes). Of 3+ parallel
   lines side by side only the outer ones stay (thick borders). Joints become `+`. High-variance cells
   become `:`. `Shade` also adds `. ,` for areas lighter/darker than the dominant background.
3. **Text**: background under the OCR boxes is cleared. Each word goes in its own column (table columns
   survive), with at least one space between words. A line that hits another line moves one row
   up/down; if there is no room it is cut with `~`.
4. **Markers** `[N]` go next to the control.

Measured on 1920x1200: capture ~35 ms, OCR ~0.35 s (2x upscale), render ~30 ms. Grid 213x67
(1.59 vs 1.60), ~15k characters (with the frame).

## Does something like this already exist? (search, 2026-11)

There is no ready-made library for **the desktop -> ASCII with layout preserved**, especially in .NET.
Closest:

| Project | What it does | Why not |
|---|---|---|
| [reworkd/tarsier](https://github.com/reworkd/tarsier) | screenshot of a **web page** -> OCR -> "whitespace-structured" text for an LLM, tags elements `[N]` | Python + Playwright, web pages only, cloud OCR (Google Vision / AWS Textract) |
| [sammcj/textweb](https://github.com/sammcj/textweb) | web page -> text grid by pixel positions, refs to elements | DOM, not the screen |
| [mvanhorn/liteparse](https://github.com/mvanhorn/liteparse) | documents/PDF, "grid projection" of the layout, optional Tesseract | documents, not a live screen |
| [OCR-with-format](https://pypi.org/project/OCR-with-format/0.2) | pytesseract wrapper that keeps spacing | Python, text only, no frames or proportions |
| [robertknight/ocrs](https://github.com/robertknight/ocrs) | OCR (Rust) with word positions | engine only - could be a source for the core |
| image-to-ascii / libcaca / img2text | brightness -> characters (ASCII art) | do not read text; unreadable for a model |

So: Tarsier's idea (OCR + whitespace layout), but for the desktop, in .NET, with the built-in Windows OCR
and with frames detected from pixels.

## Known limits / next steps

- Windows OCR mixes up `1`/`l`/`I` in some fonts (`AgentVirtua1Hand`) and adds spaces before dots
  (`AGENTS. md`). UI Automation names are exact - combining both (UIA first, OCR for the rest) is the
  natural next step in AVH.
- The `:` dots for icons are noise at small sizes; options: `GraphicDeviation`, `--bg none`.
- Possible integration with AVH-assist: `GET /api/screen/text` behind `DesktopAccess` (view), with
  `ShotFrame` set from `CellWidth/CellHeight` so `x/y` in `/api/ui/*` match the cells.
