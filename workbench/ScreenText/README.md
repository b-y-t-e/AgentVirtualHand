# ScreenText - the desktop as ASCII, with the screen's proportions

An alternative to a screenshot for an agent: the screen becomes a character grid with the screen's
proportions (cell `W x 2W` px, a monospace glyph is ~2x taller than wide). Text sits where it is on
screen, frames are drawn as `- | +`, graphics as `:`, controls as `[ OK ]`, `[x]`, `( )`, `[field   ]`.
Under the grid there is a list of clickable controls with an exact click point.

Workbench: not part of `AgentVirtualHand.slnx`, no AVH dependencies.

```
src/ScreenText            core, net10.0, no dependencies: words + controls + pixels -> AsciiScreen
src/ScreenText.Windows    GDI capture, Windows.Media.Ocr (CsWinRT), UI Automation, region OCR, window switching
demo/ScreenText.Demo      screentext-demo.exe: screen/window/file -> text, live test (--tour), --selftest
```

```bash
dotnet build -c Release ScreenText.slnx
screentext-demo                          # primary screen to stdout (+ list of controls)
screentext-demo --window Edge --refs     # bring the window to the front, #N on the grid + legend
screentext-demo --image shot.png --no-uia --bg shade
screentext-demo --tour 9                 # live test: switches windows, saves to Desktop\ScreenText-tests\<date>\
screentext-demo --misses                 # what the coverage metric did not find
screentext-demo --selftest               # 23 checks on synthetic data
```

```csharp
ScreenGrabber.EnableDpiAwareness();
var read = await new DesktopReader().ReadScreenAsync();
var screen = AsciiRenderer.Render(read.Snapshot);
Console.Write(screen.ToText() + ControlList.Format(ControlList.Build(screen, read.Snapshot)));
var (x, y) = screen.ClickPoint("Commit")!.Value;   // exact pixel from the word's box, not the cell centre
var (x2, y2) = screen.ClickPoint(52, 27);           // the cell the agent points at -> pixel
```

## Pipeline (DesktopReader)

1. **Capture** (GDI, ~40 ms) + **UI Automation** in parallel with OCR.
   - One `BuildUpdatedCache(Subtree)` call per window, with the hierarchy: every control is **clipped to its
     ancestors' boxes**. UIA reports list items scrolled out of view as "visible" (in mTiles: ~350 of them).
   - Windows entirely covered by others are skipped (sampling points with `WindowFromPoint`). Controls
     under another window are dropped.
   - A window that doesn't answer within 1.5 s (WhatsApp/WebView2) is skipped for a minute.
2. **Whole-screen OCR twice in parallel, at 3x and 2x**. The engine depends on glyph size: at 2x it skipped
   every token with underscores (`MS9_7M302_ALARMLIST`), at 3x it reads them. 3x is the base, 2x adds
   words only where 3x found nothing.
3. **OCR of controls' boxes (mosaic)**: controls with no OCR word in their box (or with only part of the
   name read) are cropped and enlarged to ~70 px. Contrast is stretched by 1-99% percentiles and dark
   themes are inverted. Everything goes into one image -> one engine call (~100 ms). This reads faint text
   ("Else Team", "2,1 GB" on a highlight).
4. **Fusion** (core): OCR words inside a control's box that resemble its name (normalisation tolerant to
   `1/l/I`, `0/O`, `rn/m`) -> UIA spelling at the OCR position (`AgentVirtua1Hand` -> `AgentVirtualHand`).
   **UIA names are not inserted blindly** (`SynthesizeUnread=false`): UIA also reports hover-only buttons,
   stale values and wrong positions. Only what one of the OCR passes actually read reaches the grid.
5. **Rendering**: lines of the same visual line are joined (OCR splits them), rows snap to the band of
   pixels, words in their own columns (tables survive), collisions -> row up/down or `~`.
   Frames from edges (lines < 3 cells are dropped, thick borders thinned). Controls decorated.

## Live desktop results (tour, 8 windows: Edge app, Explorer x2, mTiles/Electron, FortiClient, RustDesk, WhatsApp, Brave)

| metric | value |
|---|---|
| visible control names found on the grid (Text) | Edge 100%, FortiClient 100%, mTiles 93%, Brave 87%*, Explorer 78-98% |
| **clicks: grid text -> `ClickPoint` lands inside the control** | **302/305 = 99%** |
| time per full screen | OCR ~0.3-0.7 s ‖ UIA 0.03-0.9 s, region OCR ~0.1 s; render ~30 ms |
| output size | ~15-24k characters (1920x1200), `--compact` less |

\* the rest are Chromium errors: after scrolling, UIA reports stale positions (y=120 instead of 425);
the grid shows the text where it really is.

**Clicking**: a cell is ~9x18 px, so the cell centre is within +-5/+-9 px. That's why `ClickPoint` on text uses the
real word box (exact y, x interpolated to the letter), and for icon controls the legend gives the
centre of the UIA box. In production the agent should say "click cell col,row" or "click #N" and the server
converts it with the stored `AsciiScreen` (like `ShotFrame` in AVH today).

## Does something like this already exist? (search, 2026-11)

There is no ready-made library for **the desktop -> ASCII with layout preserved**, especially in .NET. Closest:
[reworkd/tarsier](https://github.com/reworkd/tarsier) (web page screenshot -> OCR -> text layout for an LLM;
Python, web only, cloud OCR), [sammcj/textweb](https://github.com/sammcj/textweb) (web DOM -> text grid),
[liteparse](https://github.com/mvanhorn/liteparse) (documents), [OCR-with-format](https://pypi.org/project/OCR-with-format/0.2)
(pytesseract with spacing), [ocrs](https://github.com/robertknight/ocrs) (OCR engine only). ASCII-art tools
(libcaca, image-to-ascii) don't read text.

## Known limits

- Windows OCR still sometimes mangles symbols (`SMARȚ`, the `84,99` price in superscript font). UIA fixes only
  what is a control with a name.
- Chromium (Brave/Chrome) exposes the UIA tree only once a client asks for it; the first capture can be poorer.
- Icons have no text - on the grid they are `:`, in the legend `(icon)` with the UIA name.
- Integration with AVH-assist: `GET /api/screen/text` behind `DesktopAccess` (view) + `click col,row|#ref`
  behind control consent - the server keeps the last `AsciiScreen` per peer, like `ShotFrame`.
