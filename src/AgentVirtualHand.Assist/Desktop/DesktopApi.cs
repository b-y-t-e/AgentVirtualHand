using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentVirtualHand.Assist.Safety;
using AgentVirtualHand.Server;
using Interop.UIAutomationClient;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SkiaSharp;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>Jeden krok akcji na pulpicie (POST /api/ui/act, element listy w /api/ui/run).</summary>
internal sealed record UiStep
{
    public string? Action { get; init; }

    // Cel: ref | kontrolka (okno + name/type/automationId) | tekst z OCR | punkt | samo okno | nic (fokus).
    public int? Ref { get; init; }
    public string? Window { get; init; }
    public string? Process { get; init; }
    public long? Hwnd { get; init; }
    public string? Name { get; init; }
    public string? Type { get; init; }
    public string? AutomationId { get; init; }
    public int? Index { get; init; }
    public string? Text { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    /// <summary>"shot" (domyslnie, piksele ostatniego zrzutu tego klienta), "screen" albo "text" (kolumna, wiersz ostatniego /api/screen/text).</summary>
    public string? Space { get; init; }

    public string? Value { get; init; }
    /// <summary>Ile sekund czekac, az cel sie pojawi.</summary>
    public double? Wait { get; init; }

    internal bool HasElementSelector =>
        !string.IsNullOrWhiteSpace(Name) || !string.IsNullOrWhiteSpace(Type) || !string.IsNullOrWhiteSpace(AutomationId);

    internal bool HasWindowSelector =>
        !string.IsNullOrWhiteSpace(Window) || !string.IsNullOrWhiteSpace(Process) || Hwnd is not null;

    internal UiSelector Selector => new(Window, Process, Hwnd, Name, Type, AutomationId, Index);
}

internal sealed record UiRunRequest(List<UiStep?>? Steps);

/// <summary>
/// Endpointy podgladu i sterowania pulpitem (tylko avh-assist, tylko Windows). Wszystko za AuthFilter
/// serwera, a dodatkowo za zgoda z okna (<see cref="DesktopAccess"/>): podglad - 403 bez "Allow screen
/// view", akcje - 403 bez "Allow mouse &amp; keyboard control". Kazde wywolanie trafia do audytu i do
/// wskaznika w oknie, zeby osoba przy komputerze widziala, co sie dzieje.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DesktopApi
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private const int DefaultMaxSide = 1600;
    private const int MaxMarks = 150;
    private static readonly TimeSpan ActionLimit = TimeSpan.FromSeconds(ExecLimits.MaxSyncExecSeconds);
    private static readonly object ActivityReported = new();

    private readonly DesktopAccess _access;
    private readonly Action<string, string> _audit;
    private readonly TimeProvider _time;

    // Ostatni zrzut kazdego klienta: wspolrzedne x/y w akcjach odnosza sie do niego.
    private readonly ConcurrentDictionary<string, LastShot> _shots = new();

    // Jedna akcja naraz - dwaj klienci nie moga przeplatac klikniec i klawiszy.
    private readonly SemaphoreSlim _inputLock = new(1, 1);

    // UIA tworzymy leniwie na watku zadania (MTA), nie na watku okna - wywolania nie ida przez petle UI.
    private readonly Lazy<UiTree> _tree = new(() => new UiTree(), LazyThreadSafetyMode.ExecutionAndPublication);

    public DesktopApi(DesktopAccess access, Action<string, string> audit, TimeProvider? timeProvider = null)
    {
        _access = access;
        _audit = audit;
        _time = timeProvider ?? TimeProvider.System;
    }

    private sealed record LastShot(ShotFrame Frame, List<object> Marks);

    // Ostatni ekran tekstowy kazdego klienta: {"space":"text"} klika w komorke tej siatki.
    private readonly ConcurrentDictionary<string, LastText> _texts = new();

    private sealed record LastText(ScreenText.AsciiScreen Screen, int Left, int Top);

#if WINDOWS
    private const int MaxTextGridCells = 250_000;

    // Jeden odczyt naraz: czytnik trzyma stan UIA (okna pomijane jako wolne), a odczyt i tak zajmuje CPU.
    private readonly SemaphoreSlim _textLock = new(1, 1);
    private readonly Lazy<ScreenText.Windows.DesktopReader> _reader =
        new(() => new ScreenText.Windows.DesktopReader(), LazyThreadSafetyMode.ExecutionAndPublication);
#endif

    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/screen/status", (Delegate)((HttpContext ctx) => Guard(ctx, control: false, () => Task.FromResult(Results.Json(new
        {
            view = _access.CanView,
            control = _access.CanControl,
            hint = Hint(),
        }, Json)), requiresConsent: false)));

        api.MapGet("/screen/monitors", (Delegate)((HttpContext ctx) => Guard(ctx, control: false, () =>
        {
            var vs = Native.VirtualScreen();
            return Task.FromResult(Results.Json(new
            {
                monitors = Native.Monitors().Select(m => new
                {
                    index = m.Index, primary = m.Primary, device = m.Device, dpi = m.Dpi,
                    scalePercent = (int)Math.Round(m.Dpi * 100.0 / 96),
                    x = m.Bounds.Left, y = m.Bounds.Top, width = m.Bounds.Right - m.Bounds.Left, height = m.Bounds.Bottom - m.Bounds.Top,
                }),
                virtualScreen = new { x = vs.Left, y = vs.Top, width = vs.Right - vs.Left, height = vs.Bottom - vs.Top },
                inputDesktop = Native.InputDesktopName(),
                assistElevated = Environment.IsPrivilegedProcess,
            }, Json));
        })));

        api.MapGet("/screen/shot", (HttpContext ctx, string? monitor, string? window, string? process, string? hwnd,
                string? region, string? maxSide, string? format, string? quality, string? marks) =>
            Guard(ctx, control: false, () => Task.FromResult(Shot(ctx, monitor, window, process, ParseQuery<long>(hwnd, nameof(hwnd)), region,
                ParseQuery<int>(maxSide, nameof(maxSide)) ?? DefaultMaxSide, format, ParseQuery<int>(quality, nameof(quality)) ?? 75,
                ParseQuery<bool>(marks, nameof(marks)) ?? false))));

        api.MapGet("/screen/last", (Delegate)((HttpContext ctx) => Guard(ctx, control: false, () =>
            Task.FromResult(_shots.TryGetValue(Peer(ctx), out var last)
                ? Results.Json(new
                {
                    frame = new { x = last.Frame.Left, y = last.Frame.Top, screenWidth = last.Frame.ScreenWidth,
                        screenHeight = last.Frame.ScreenHeight, scale = last.Frame.ScaleX,
                        scaleX = last.Frame.ScaleX, scaleY = last.Frame.ScaleY,
                        width = last.Frame.Width, height = last.Frame.Height },
                    marks = last.Marks,
                }, Json)
                : Fail(404, "No screenshot taken yet in this session.")))));

        api.MapGet("/ui/windows", (Delegate)((HttpContext ctx) => Guard(ctx, control: false, () =>
            Task.FromResult(Results.Json(new { windows = DesktopWindows.List() }, Json)))));

        api.MapGet("/ui/snapshot", (HttpContext ctx, string? window, string? process, string? hwnd,
                string? depth, string? max, string? all, string? format) =>
            Guard(ctx, control: false, () => Task.FromResult(Snapshot(ctx, window, process, ParseQuery<long>(hwnd, nameof(hwnd)),
                ParseQuery<int>(depth, nameof(depth)) ?? 30, ParseQuery<int>(max, nameof(max)) ?? 300,
                ParseQuery<bool>(all, nameof(all)) ?? false, format))));

        api.MapGet("/ui/ocr", (HttpContext ctx, string? monitor, string? window, string? process, string? hwnd, string? region) =>
            Guard(ctx, control: false, async () =>
            {
                var (area, label) = Area(monitor, window, process, ParseQuery<long>(hwnd, nameof(hwnd)), region);
                Report(ctx, "ocr " + label, control: false);
                var lines = await OcrAsync(area, ctx.RequestAborted);
                return Results.Json(new { area = Rect(area), text = string.Join("\n", lines.Select(l => l.Text)), lines }, Json);
            }));

        api.MapGet("/screen/text", (HttpContext ctx, string? monitor, string? window, string? process, string? hwnd,
                string? region, string? cols, string? compact, string? controls) =>
            Guard(ctx, control: false, () => ScreenTextAsync(ctx, monitor, window, process, ParseQuery<long>(hwnd, nameof(hwnd)), region,
                ParseQuery<int>(cols, nameof(cols)), ParseQuery<bool>(compact, nameof(compact)) ?? false,
                ParseQuery<bool>(controls, nameof(controls)) ?? true)));

        api.MapPost("/ui/act", (Delegate)((HttpContext ctx) =>
            Guard(ctx, control: true, () => ProcessActionsAsync(ctx, sequence: false))));
        api.MapPost("/ui/run", (Delegate)((HttpContext ctx) =>
            Guard(ctx, control: true, () => ProcessActionsAsync(ctx, sequence: true))));
    }

    private async Task<IResult> ProcessActionsAsync(HttpContext ctx, bool sequence)
    {
        var revocation = _access.ControlRevocation;
        using var timeout = new CancellationTokenSource(ActionLimit, _time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ctx.RequestAborted);
        var started = _time.GetTimestamp();

        void Check()
        {
            ctx.RequestAborted.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested || _time.GetElapsedTime(started) >= ActionLimit) throw ActionTimedOut();
            if (!_access.CanControl || revocation != _access.ControlRevocation)
                throw new DesktopException(403, _access.CanControl ? "Control was revoked. Submit a new request." : Hint());
        }

        var token = cancellation.Token;
        try
        {
            IReadOnlyList<UiStep?> steps = sequence
                ? (await ReadAsync<UiRunRequest>(ctx, token)).Steps ?? []
                : [await ReadAsync<UiStep>(ctx, token)];
            if (steps.Count == 0) throw new DesktopException(400, "Field 'steps' must be a non-empty array.");

            await _inputLock.WaitAsync(token);
            try
            {
                if (!sequence) return Results.Json(await RunStepAsync(ctx, steps[0], Check, token), Json);

                Check();
                var results = new List<object>();
                for (var i = 0; i < steps.Count; i++)
                {
                    try { results.Add(await RunStepAsync(ctx, steps[i], Check, token)); }
                    catch (DesktopException ex)
                    {
                        return FailedRun(i, results, ex);
                    }
                    catch (COMException ex)
                    {
                        return FailedRun(i, results, AutomationFailed(ex));
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested)
                    {
                        return FailedRun(i, results, ActionTimedOut());
                    }
                }
                return Results.Json(new { ok = true, completed = steps.Count, results }, Json);
            }
            finally { _inputLock.Release(); }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested)
        {
            throw ActionTimedOut();
        }
    }

    /// <summary>Przerwany run: status bledu kroku (np. 403 po cofnieciu zgody) plus wyniki krokow, ktore zdazyly przejsc.</summary>
    private static IResult FailedRun(int index, List<object> results, DesktopException error)
        => Results.Json(new { ok = false, completed = index, failedStep = index, error = error.Message, results }, Json,
            statusCode: error.Status);

    private static DesktopException ActionTimedOut()
        => new(504, $"Time limit of {ExecLimits.MaxSyncExecSeconds} s reached. Split the steps.");

    // --- zrzut ---

    private IResult Shot(HttpContext ctx, string? monitor, string? window, string? process, long? hwnd, string? region,
        int maxSide, string? format, int quality, bool marks)
    {
        format = (format ?? "jpeg").ToLowerInvariant() is "png" ? "png" : "jpeg";
        var (area, label) = Area(monitor, window, process, hwnd, region);

        Report(ctx, $"screenshot {label}{(marks ? " with marks" : "")}", control: false);
        var image = ScreenCapture.Fit(ScreenCapture.Capture(area), Math.Clamp(maxSide, 200, 8000));
        using (image)
        {
            var frame = new ShotFrame(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top, image.Width, image.Height);

            var markList = new List<object>();
            if (marks)
            {
                var target = HasWindowSelector(window, process, hwnd)
                    ? DesktopWindows.Find(window, process, hwnd)
                    : DesktopWindows.List().FirstOrDefault(w => !w.Minimized && Intersects(area, w.X, w.Y, w.Width, w.Height));
                if (target is not null)
                {
                    var tree = Tree();
                    var nodes = tree.Snapshot(new IntPtr(target.Hwnd), 30, 600, all: false)
                        .Where(n => n.Width > 0 && n.Height > 0 && Intersects(area, n.X, n.Y, n.Width, n.Height))
                        .Where(n => n.Type is "Button" or "CheckBox" or "ComboBox" or "Edit" or "Hyperlink" or "ListItem"
                            or "MenuItem" or "RadioButton" or "Slider" or "Spinner" or "TabItem" or "TreeItem" or "DataItem"
                            or "SplitButton" or "HeaderItem" or "Document")
                        .Take(MaxMarks)
                        .ToList();
                    ScreenCapture.DrawMarks(image, frame, nodes.Select(n => new ShotMark(n.Ref,
                        new RECT { Left = n.X, Top = n.Y, Right = n.X + n.Width, Bottom = n.Y + n.Height })).ToList());
                    markList.AddRange(nodes.Select(n => (object)new { @ref = n.Ref, type = n.Type, name = n.Name, value = n.Value }));
                }
            }

            _shots[Peer(ctx)] = new LastShot(frame, markList);
            return Results.Bytes(ScreenCapture.Encode(image, format, quality), format == "png" ? "image/png" : "image/jpeg");
        }
    }

    /// <summary>
    /// Co uchwycic: region (x,y,w,h) &gt; okno &gt; monitor (indeks albo "all"). Domyslnie monitor, na ktorym
    /// jest okno z fokusem - to zwykle to, na co patrzy osoba przy komputerze.
    /// </summary>
    private static (RECT Area, string Label) Area(string? monitor, string? window, string? process, long? hwnd, string? region)
    {
        if (!string.IsNullOrWhiteSpace(region))
        {
            var p = region.Split(',', StringSplitOptions.TrimEntries);
            if (p.Length != 4 || !p.All(v => int.TryParse(v, out _)))
                throw new DesktopException(400, "Parameter 'region' must be x,y,width,height in screen pixels.");
            var v = p.Select(int.Parse).ToArray();
            var right = (long)v[0] + v[2];
            var bottom = (long)v[1] + v[3];
            if (v[2] <= 0 || v[3] <= 0 || right > int.MaxValue || bottom > int.MaxValue)
                throw new DesktopException(400, "Parameter 'region' must describe a positive area within screen pixel coordinates.");
            return (new RECT { Left = v[0], Top = v[1], Right = (int)right, Bottom = (int)bottom }, $"region {region}");
        }

        if (HasWindowSelector(window, process, hwnd))
            return WindowArea(RequireWindow(window, process, hwnd));

        var monitors = Native.Monitors();
        if (string.Equals(monitor, "all", StringComparison.OrdinalIgnoreCase)) return (Native.VirtualScreen(), "all monitors");
        if (int.TryParse(monitor, out var index))
        {
            if (index < 0 || index >= monitors.Count)
                throw new DesktopException(404, $"Monitor {index} does not exist (0-{monitors.Count - 1}).");
            return (monitors[index].Bounds, $"monitor {index}");
        }

        var focused = DesktopWindows.Find(null, null, null);
        var chosen = focused is null
            ? monitors[0]
            : monitors.FirstOrDefault(m => Contains(m.Bounds, focused.X + focused.Width / 2, focused.Y + focused.Height / 2)) ?? monitors[0];
        return (chosen.Bounds, $"monitor {chosen.Index}");
    }

    private static (RECT Area, string Label) WindowArea(WindowInfo target)
    {
        if (target.Minimized) throw new DesktopException(409, $"Window \"{target.Title}\" is minimized - restore it first (action \"restore\").");
        return (new RECT { Left = target.X, Top = target.Y, Right = target.X + target.Width, Bottom = target.Y + target.Height },
            $"window \"{target.Title}\"");
    }

    // --- ekran jako tekst ---

    /// <summary>
    /// Ekran jako siatka znakow z proporcjami ekranu (OCR + UI Automation, biblioteka ScreenText) i lista
    /// klikalnych kontrolek z dokladnymi pikselami. Zapamietana per klient - {"space":"text"} klika w komorke.
    /// </summary>
    private async Task<IResult> ScreenTextAsync(HttpContext ctx, string? monitor, string? window, string? process, long? hwnd,
        string? region, int? cols, bool compact, bool controls)
    {
#if WINDOWS
        var (area, label) = Area(monitor, window, process, hwnd, region);
        Report(ctx, "screen text " + label, control: false);
        int width = area.Right - area.Left, height = area.Bottom - area.Top;
        if (width <= 0 || height <= 0) throw new DesktopException(400, "The area to read is empty.");
        if ((long)width * height > 32L * 1024 * 1024)
            throw new DesktopException(400, "The area is too large. Select a smaller region, window or monitor.");

        var options = new ScreenText.AsciiOptions { Header = false, Columns = cols is { } c ? Math.Clamp(c, 40, 400) : null };
        if (options.Columns is int requestedColumns)
            ValidateTextGridSize(width, height, requestedColumns, options.CellAspect);

        ScreenText.Windows.ReadResult read;
        await _textLock.WaitAsync(ctx.RequestAborted);
        try { read = await Task.Run(() => _reader.Value.ReadAreaAsync(area.Left, area.Top, width, height), ctx.RequestAborted); }
        catch (InvalidOperationException ex) { throw new DesktopException(409, ex.Message); }
        finally { _textLock.Release(); }

        if (options.Columns is null)
        {
            var autoColumns = ScreenText.AsciiRenderer.AutoColumns(read.Snapshot, options);
            ValidateTextGridSize(read.Snapshot.Width, read.Snapshot.Height, autoColumns, options.CellAspect);
            options = options with { Columns = autoColumns };
        }

        var screen = ScreenText.AsciiRenderer.Render(read.Snapshot, options);
        _texts[Peer(ctx)] = new LastText(screen, area.Left, area.Top);

        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.Append(inv, $"# {label}: screen pixels x={area.Left} y={area.Top} {width}x{height}, grid {screen.Columns}x{screen.Rows}, ")
          .Append(inv, $"cell {screen.CellWidth:0.##}x{screen.CellHeight:0.##} px\n")
          .Append("# click a cell: {\"x\":<col>,\"y\":<row>,\"space\":\"text\",\"action\":\"click\"} (text cells snap to the exact word box)\n");
        sb.Append(compact ? screen.ToCompactText() : screen.ToText());
        if (controls)
        {
            var entries = ScreenText.ControlList.Build(screen, read.Snapshot)
                .Select(e => e with { ClickX = e.ClickX + area.Left, ClickY = e.ClickY + area.Top })
                .ToList();
            sb.Append('\n').Append(ScreenText.ControlList.Format(entries))
              .Append("# control click points are real screen pixels: {\"x\":<x>,\"y\":<y>,\"space\":\"screen\",\"action\":\"click\"}\n");
        }
        return Results.Text(sb.ToString(), "text/plain; charset=utf-8");
#else
        await Task.CompletedTask;
        throw new DesktopException(501, "Screen text is available only in the Windows build.");
#endif
    }

#if WINDOWS
    private static void ValidateTextGridSize(int width, int height, int columns, double cellAspect)
    {
        var rows = ScreenText.AsciiRenderer.CalculateRows(width, height, columns, cellAspect);
        if (columns * rows > MaxTextGridCells)
            throw new DesktopException(400, "The text grid is too large. Select a smaller area or request fewer columns with cols=.");
    }
#endif

    // --- snapshot / OCR ---

    private IResult Snapshot(HttpContext ctx, string? window, string? process, long? hwnd, int depth, int max, bool all, string? format)
    {
        var target = RequireWindow(window, process, hwnd);
        max = Math.Clamp(max, 10, 2000);
        Report(ctx, $"read controls of \"{target.Title}\"", control: false);
        var nodes = Tree().Snapshot(new IntPtr(target.Hwnd), Math.Clamp(depth, 1, 60), max, all);

        return string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? Results.Json(new { window = target, truncated = nodes.Count >= max, controls = nodes }, Json)
            : Results.Text(UiTree.Format(target, nodes, nodes.Count >= max), "text/plain; charset=utf-8");
    }

    private static async Task<List<OcrLine>> OcrAsync(RECT area, CancellationToken ct)
    {
        using var image = ScreenCapture.Capture(area);
        var frame = new ShotFrame(area.Left, area.Top, image.Width, image.Height, image.Width, image.Height);
        return await ScreenOcr.RecognizeAsync(image, frame, ct);
    }

    // --- akcje ---

    private static readonly HashSet<string> Actions = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "doubleClick", "rightClick", "hover", "invoke", "focus", "setValue", "typeText", "keys",
        "toggle", "expand", "collapse", "select", "scroll", "activate", "minimize", "maximize", "restore", "close", "sleep",
    };

    private sealed record StepInput(string? Value, ushort[][]? Chords, Action Check)
    {
        public void SendKeyboard()
        {
            Check();
            if (Chords is not null) InputSender.Keys(Chords, Check);
            else InputSender.TypeText(Value ?? "", Check);
        }
    }

    private async Task<object> RunStepAsync(HttpContext ctx, UiStep? step, Action check, CancellationToken ct)
    {
        if (step is null) throw new DesktopException(400, "Each step must be a JSON object.");
        if (step.Action is null) throw new DesktopException(400, "Field 'action' is required.");
        if (!Actions.TryGetValue(step.Action, out var action))
            throw new DesktopException(400, $"Unknown action '{step.Action}'. Use one of: {string.Join(", ", Actions)}.");
        if (step.Index is < 0) throw new DesktopException(400, "Field 'index' must be zero or greater.");
        if (action is "typeText" or "keys" && string.IsNullOrEmpty(step.Value))
            throw new DesktopException(400, $"Action '{action}' needs 'value'.");
        var input = new StepInput(step.Value, action == "keys" ? InputSender.ParseKeys(step.Value!) : null, check);

        // Raport dopiero po walidacji i zgodzie: okno i audyt pokazuja tylko krok, ktory naprawde rusza.
        check();
        Report(ctx, DescribeAction(step, action), control: true);

        if (action == "sleep")
        {
            var ms = int.TryParse(step.Value, out var v) ? Math.Clamp(v, 0, 10_000) : 500;
            await Task.Delay(TimeSpan.FromMilliseconds(ms), _time, ct);
            check();
            return new { ok = true, action, slept = ms };
        }

        check();
        EnsureInputDesktop();
        var before = DesktopWindows.List().Select(w => w.Hwnd).ToHashSet();
        object target = await ExecuteAsync(ctx, step, action, input, ct);

        // Chwila na reakcje aplikacji, potem raport: co ma fokus i jakie okna sie pojawily.
        await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct);
        var after = DesktopWindows.List();
        var foreground = after.FirstOrDefault(w => w.Foreground);
        var result = new
        {
            ok = true,
            action,
            target,
            foreground = foreground is null ? null : new { foreground.Title, foreground.Process, foreground.Hwnd },
            newWindows = after.Where(w => !before.Contains(w.Hwnd)).Select(w => new { w.Title, w.Process, w.Hwnd }).ToList(),
        };
        check();
        return result;
    }

    private async Task<object> ExecuteAsync(HttpContext ctx, UiStep step, string action, StepInput input, CancellationToken ct)
    {
        // 1) Kontrolka: po ref albo po selektorze.
        if (step.Ref is not null || step.HasElementSelector)
        {
            var (element, window, node) = step.Ref is { } reference ? FromRef(reference)
                : await WaitForTargetAsync(step, input.Check, 300, ct, token => Task.FromResult(FindControl(step,
                    () => { input.Check(); token.ThrowIfCancellationRequested(); })));
            EnsureNotElevated(window);
            input.Check();
            ActOnElement(element, window, action, input);
            return node;
        }

        // 2) Tekst widoczny na ekranie (OCR) - dla aplikacji bez UI Automation.
        if (!string.IsNullOrWhiteSpace(step.Text))
        {
            var (x, y, line) = await WaitForTargetAsync(step, input.Check, 500, ct, token => FindTextAsync(step, token));
            ActOnPoint(x, y, action, input);
            return new { text = line.Text, x, y };
        }

        // 3) Punkt: piksele ostatniego zrzutu tego klienta albo ekranu.
        if (step.X is { } px && step.Y is { } py)
        {
            var (x, y) = ToScreen(ctx, px, py, step.Space);
            ActOnPoint(x, y, action, input);
            return new { x, y, under = Tree().At(x, y) };
        }

        // 4) Samo okno.
        if (step.HasWindowSelector)
        {
            var window = await WaitForTargetAsync(step, input.Check, 300, ct,
                _ => Task.FromResult(RequireWindow(step.Window, step.Process, step.Hwnd)));
            var hwnd = new IntPtr(window.Hwnd);
            EnsureNotElevated(hwnd);
            input.Check();
            ActOnWindow(hwnd, action, input);
            return window;
        }

        // 5) Bez celu: klawiatura do tego, co ma fokus.
        if (action is "typeText" or "keys")
        {
            EnsureNotElevated(Native.GetForegroundWindow());
            input.SendKeyboard();
            return new { focused = Native.WindowTitle(Native.GetForegroundWindow()) };
        }

        throw new DesktopException(400,
            "No target. Give 'ref', a control selector (window + name/type/automationId), 'text', 'x'+'y', or a window.");
    }

    private static void ActOnElement(IUIAutomationElement element, IntPtr window, string action, StepInput input)
    {
        switch (action)
        {
            case "invoke":
                if (!UiTree.TryInvoke(element)) ClickElement(element, window, input, "left", 1);
                break;
            case "click": ClickElement(element, window, input, "left", 1); break;
            case "doubleClick": ClickElement(element, window, input, "left", 2); break;
            case "rightClick": ClickElement(element, window, input, "right", 1); break;
            case "hover":
            {
                RequireActivation(window, input.Check);
                var (x, y) = UiTree.ClickPoint(element);
                CheckPoint(x, y, input.Check);
                InputSender.MoveTo(x, y);
                break;
            }
            case "focus":
                RequireActivation(window, input.Check);
                element.SetFocus();
                break;
            case "setValue":
                if (!UiTree.TrySetValue(element, input.Value ?? ""))
                {
                    // Bez ValuePattern: klik, zaznacz wszystko, wpisz.
                    ClickElement(element, window, input, "left", 1);
                    RequireForeground(window);
                    InputSender.SelectAll(input.Check);
                    input.SendKeyboard();
                }
                break;
            case "typeText" or "keys":
                RequireActivation(window, input.Check);
                try { element.SetFocus(); } catch (COMException) { ClickElement(element, window, input, "left", 1); }
                RequireForeground(window);
                input.SendKeyboard();
                break;
            case "toggle": UiTree.Toggle(element); break;
            case "expand": UiTree.Expand(element, true); break;
            case "collapse": UiTree.Expand(element, false); break;
            case "select": UiTree.Select(element); break;
            case "scroll":
            {
                RequireActivation(window, input.Check);
                var (x, y) = UiTree.ClickPoint(element);
                CheckPoint(x, y, input.Check);
                InputSender.Scroll(x, y, Notches(input.Value), input.Check);
                break;
            }
            default: ActOnWindow(window, action, input); break;
        }
    }

    private static void ClickElement(IUIAutomationElement element, IntPtr window, StepInput input, string button, int count)
    {
        RequireActivation(window, input.Check);
        var (x, y) = UiTree.ClickPoint(element);
        CheckPoint(x, y, input.Check);
        InputSender.Click(x, y, input.Check, button, count);
    }

    private static void ActOnPoint(int x, int y, string action, StepInput input)
    {
        void CheckTarget() => CheckPoint(x, y, input.Check);

        switch (action)
        {
            case "click" or "invoke" or "focus": InputSender.Click(x, y, CheckTarget); break;
            case "doubleClick": InputSender.Click(x, y, CheckTarget, "left", 2); break;
            case "rightClick": InputSender.Click(x, y, CheckTarget, "right"); break;
            case "hover":
                CheckTarget();
                InputSender.MoveTo(x, y);
                break;
            case "scroll": InputSender.Scroll(x, y, Notches(input.Value), CheckTarget); break;
            case "typeText" or "keys" or "setValue":
                if (string.IsNullOrEmpty(input.Value))
                    throw new DesktopException(400, $"Action '{action}' needs 'value'.");
                InputSender.Click(x, y, CheckTarget);
                EnsureNotElevated(Native.GetForegroundWindow());
                if (action == "setValue") InputSender.SelectAll(input.Check);
                input.SendKeyboard();
                break;
            default: throw new DesktopException(400, $"Action '{action}' needs a control or a window, not a point.");
        }
    }

    private static void ActOnWindow(IntPtr hwnd, string action, StepInput input)
    {
        switch (action)
        {
            case "activate" or "focus":
                RequireActivation(hwnd, input.Check);
                break;
            case "minimize": Native.ShowWindow(hwnd, Native.SW_MINIMIZE); break;
            case "maximize": Native.ShowWindow(hwnd, Native.SW_MAXIMIZE); break;
            case "restore": Native.ShowWindow(hwnd, Native.SW_RESTORE); break;
            case "close": Native.PostMessage(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); break;
            case "typeText" or "keys":
                RequireActivation(hwnd, input.Check);
                input.SendKeyboard();
                break;
            case "click" or "doubleClick" or "rightClick" or "hover" or "scroll":
            {
                RequireActivation(hwnd, input.Check);
                var r = Native.WindowBounds(hwnd);
                ActOnPoint((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2, action, input);
                break;
            }
            default: throw new DesktopException(400, $"Action '{action}' needs a control, not a whole window.");
        }
    }

    private static void RequireActivation(IntPtr hwnd, Action check)
    {
        check();
        if (!DesktopWindows.Activate(hwnd))
            throw new DesktopException(409, "Windows refused to bring the window to the front.");
        check();
    }

    private static void RequireForeground(IntPtr hwnd)
    {
        if (Native.GetForegroundWindow() != hwnd)
            throw new DesktopException(409, "The target window lost focus before keyboard input.");
    }

    // --- wyszukiwanie celow ---

    private (IUIAutomationElement, IntPtr, UiNode) FromRef(int reference)
    {
        var tree = Tree();
        var (element, window) = tree.Resolve(reference);
        if (Native.IsWindow(window))
        {
            EnsureNotElevated(window);
            if (tree.Describe(element, window, 0, register: false) is { } node)
                return (element, window, node with { Ref = reference });
        }
        throw new DesktopException(410, $"Control {reference} no longer exists. Take a new snapshot.");
    }

    private (IUIAutomationElement, IntPtr, UiNode) FindControl(UiStep step, Action check)
    {
        var window = RequireWindow(step.Window, step.Process, step.Hwnd);
        var hwnd = new IntPtr(window.Hwnd);
        EnsureNotElevated(hwnd);
        var tree = Tree();
        var found = tree.Find(hwnd, step.Selector, check);
        var index = step.Index ?? 0;
        if (index >= found.Count)
            throw new DesktopException(404, found.Count == 0
                ? $"No control matches {SelectorText(step)} in window \"{window.Title}\". Try GET /api/ui/snapshot."
                : $"Only {found.Count} controls match {SelectorText(step)}; index {index} is out of range.");
        var (element, node) = found[index];
        return (element, hwnd, node with { Ref = tree.Register(element, hwnd) });
    }

    private static async Task<(int X, int Y, OcrLine Line)> FindTextAsync(UiStep step, CancellationToken ct)
    {
        RECT area;
        if (step.HasWindowSelector)
        {
            var window = RequireWindow(step.Window, step.Process, step.Hwnd);
            EnsureNotElevated(new IntPtr(window.Hwnd));
            (area, _) = WindowArea(window);
        }
        else
        {
            (area, _) = Area(null, null, null, null, null);
        }
        ct.ThrowIfCancellationRequested();
        var lines = await OcrAsync(area, ct);
        if (ScreenOcr.FindText(lines, step.Text!, step.Index ?? 0) is not { } hit)
            throw new DesktopException(404, $"Text \"{step.Text}\" is not visible on screen (OCR).");
        return ((hit.Bounds.Left + hit.Bounds.Right) / 2, (hit.Bounds.Top + hit.Bounds.Bottom) / 2, hit.Line);
    }

    private async Task<T> WaitForTargetAsync<T>(UiStep step, Action check, int pollMilliseconds,
        CancellationToken ct, Func<CancellationToken, Task<T>> probe)
    {
        check();
        var duration = TimeSpan.FromSeconds(Math.Clamp(step.Wait ?? 0, 0, ExecLimits.MaxSyncExecSeconds));
        var started = _time.GetTimestamp();
        DesktopException lastMiss;
        try
        {
            var target = await probe(ct);
            check();
            return target;
        }
        catch (DesktopException ex) when (ex.Status == 404)
        {
            lastMiss = ex;
        }

        var retryBudget = duration - _time.GetElapsedTime(started);
        if (retryBudget <= TimeSpan.Zero)
        {
            check();
            throw lastMiss;
        }

        using var timeout = new CancellationTokenSource(retryBudget, _time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        var token = cancellation.Token;
        try
        {
            while (true)
            {
                var remaining = duration - _time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(pollMilliseconds, remaining.TotalMilliseconds)), _time, token);
                check();
                token.ThrowIfCancellationRequested();
                if (_time.GetElapsedTime(started) >= duration) break;
                try
                {
                    var target = await probe(token);
                    check();
                    if (_time.GetElapsedTime(started) < duration && !token.IsCancellationRequested) return target;
                    break;
                }
                catch (DesktopException ex) when (ex.Status == 404)
                {
                    lastMiss = ex;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Translate expiry of the target wait to a missing target.
        }
        check();
        throw lastMiss;
    }

    private static WindowInfo RequireWindow(string? window, string? process, long? hwnd)
        => DesktopWindows.Find(window, process, hwnd)
           ?? throw new DesktopException(404, HasWindowSelector(window, process, hwnd)
               ? $"No window matches {Describe(window, process, hwnd)}. See GET /api/ui/windows."
               : "There is no window on screen.");

    private static bool HasWindowSelector(string? window, string? process, long? hwnd)
        => !string.IsNullOrWhiteSpace(window) || !string.IsNullOrWhiteSpace(process) || hwnd is not null;

    /// <summary>
    /// Okno procesu administratora nie przyjmie naszych klikniec ani klawiszy (UIPI), a Windows nie
    /// zglosi bledu - wiec mowimy o tym wprost, zamiast udawac sukces.
    /// </summary>
    private static void EnsureNotElevated(IntPtr hwnd)
    {
        EnsureInputDesktop();
        EnsureWindowPrivileges(hwnd);
    }

    private static void EnsureWindowPrivileges(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Environment.IsPrivilegedProcess) return;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (Native.IsElevated(pid) is not false)
            throw new DesktopException(409,
                "That window belongs to a program running as administrator; Windows blocks input to it from avh-assist. " +
                "Ask the person at the computer to restart avh-assist as administrator, or to do this step themselves.");
    }

    private static void EnsureInputDesktop()
    {
        if (!string.Equals(Native.InputDesktopName(), "Default", StringComparison.OrdinalIgnoreCase))
            throw new DesktopException(409, "The input desktop is unavailable (the screen may be locked or a UAC prompt may be open). Ask the person at the computer to handle it.");
    }

    private static void CheckPoint(int x, int y, Action check)
    {
        EnsureInputDesktop();
        var hwnd = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
        if (hwnd == IntPtr.Zero)
            throw new DesktopException(409, "No desktop window is available at that point.");
        EnsureWindowPrivileges(hwnd);
        check();
    }

    private (int X, int Y) ToScreen(HttpContext ctx, double x, double y, string? space)
    {
        if (string.Equals(space, "screen", StringComparison.OrdinalIgnoreCase)) return ((int)Math.Round(x), (int)Math.Round(y));
        if (string.Equals(space, "text", StringComparison.OrdinalIgnoreCase))
        {
            if (!_texts.TryGetValue(Peer(ctx), out var text))
                throw new DesktopException(409, "\"space\":\"text\" refers to your last /api/screen/text, but none was read yet.");
            int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
            if (column < 0 || row < 0 || column >= text.Screen.Columns || row >= text.Screen.Rows)
                throw new DesktopException(400, $"Cell {column},{row} is outside the grid ({text.Screen.Columns}x{text.Screen.Rows}).");
            var (cx, cy) = text.Screen.ClickPoint(column, row);
            return (text.Left + cx, text.Top + cy);
        }
        if (_shots.TryGetValue(Peer(ctx), out var last)) return last.Frame.ToScreen(x, y);
        throw new DesktopException(409, "x/y refer to your last screenshot, but none was taken yet. Take one, or set \"space\":\"screen\".");
    }

    // --- wspolne ---

    /// <summary>Sprawdza platforme i zgode, mapuje bledy na czytelne odpowiedzi JSON i zapisuje wynik w audycie.</summary>
    private async Task<IResult> Guard(HttpContext ctx, bool control, Func<Task<IResult>> body, bool requiresConsent = true)
    {
        var result = await RunGuardedAsync(ctx, control, body, requiresConsent);
        RecordOutcome(ctx, control, requiresConsent, result);
        return result;
    }

    private async Task<IResult> RunGuardedAsync(HttpContext ctx, bool control, Func<Task<IResult>> body, bool requiresConsent)
    {
        try
        {
            if (requiresConsent && !(control ? _access.CanControl : _access.CanView)) return Fail(403, Hint());
            return await body();
        }
        catch (DesktopException ex) { return Fail(ex.Status, ex.Message); }
        catch (COMException ex)
        {
            var error = AutomationFailed(ex);
            return Fail(error.Status, error.Message);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return Fail(499, "Request cancelled.");
        }
        catch (Exception ex)
        {
            return Fail(500, "Desktop action failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Odmowa albo blad trafia tylko do audytu (403 jako "deny") - nie do listy w oknie, bo nic sie nie stalo.
    /// Udane zadanie, ktorego handler sam nie opisal, dostaje wpis ogolny - o ile dotyczylo ekranu (wymagalo
    /// zgody). Zapytanie o sam stan zgody (/screen/status) niczego nie czyta, wiec nie jest operacja.
    /// </summary>
    private void RecordOutcome(HttpContext ctx, bool control, bool requiresConsent, IResult result)
    {
        var request = $"{ctx.Request.Method} {ctx.Request.Path}";
        if (result is IStatusCodeHttpResult { StatusCode: >= 400 and var status })
            _audit(status == StatusCodes.Status403Forbidden ? "deny" : OperationKind(control), $"{status} {request}");
        else if (requiresConsent && !ctx.Items.ContainsKey(ActivityReported))
            Report(ctx, request, control);
    }

    private static string OperationKind(bool control) => control ? "desktop" : "screen";

    private static DesktopException AutomationFailed(COMException ex)
        => new(409, "UI Automation call failed (the control or window probably changed): " + ex.Message);

    private string Hint() => !_access.CanView
        ? "Screen access is off. Ask the person at this computer to tick \"Allow screen view\" in the Support window."
        : !_access.CanControl
            ? ControlOffHint
            : "Screen view and control are allowed.";

    private static string ControlOffHint => AssistEdition.IsSafe
        ? "Mouse and keyboard control does not exist in this edition (avh-assist-safe). Use the snapshot or a screenshot and tell the person at this computer what to click."
        : "Control is off. Ask the person at this computer to tick \"Allow mouse & keyboard control\" in the Support window.";

    private void Report(HttpContext ctx, string text, bool control, bool showActivity = true)
    {
        ctx.Items[ActivityReported] = true;
        _audit(OperationKind(control), text.Length <= 160 ? text : text[..160] + "...");
        _access.Report(text, showActivity ? control : null);
    }

    private UiTree Tree() => _tree.Value;

    private static T? ParseQuery<T>(string? value, string parameter) where T : struct, IParsable<T>
    {
        if (value is null) return null;
        if (T.TryParse(value, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        throw new DesktopException(400, $"Invalid value for query parameter '{parameter}'.");
    }

    private static async Task<T> ReadAsync<T>(HttpContext ctx, CancellationToken ct)
    {
        try
        {
            // Niezaleznie od Content-Type: curl -d wysyla form-urlencoded, a tresc i tak jest JSON-em.
            return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, Json, ct)
                   ?? throw new DesktopException(400, "Empty body - expected a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new DesktopException(400, "Invalid JSON in body: " + ex.Message);
        }
    }

    private static string Peer(HttpContext ctx) => RemoteHttpServer.CallerOf(ctx)?.PeerKey ?? "";

    private static IResult Fail(int status, string message) => Results.Json(new { error = message }, Json, statusCode: status);

    private static object Rect(RECT r) => new { x = r.Left, y = r.Top, width = r.Right - r.Left, height = r.Bottom - r.Top };

    private static bool Contains(RECT r, int x, int y) => x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;

    private static bool Intersects(RECT r, int x, int y, int width, int height)
        => x < r.Right && x + width > r.Left && y < r.Bottom && y + height > r.Top;

    private static int Notches(string? value) => int.TryParse(value, out var n) ? Math.Clamp(n, -50, 50) : 3;

    /// <summary>Do logu: wpisywany tekst skrocony - moze byc haslem, wiec bez pelnej tresci.</summary>
    private static string ValueNote(string action, string? value) => action switch
    {
        "keys" or "typeText" or "setValue" => $" ({value?.Length ?? 0} chars)",
        _ => "",
    };

    private static string DescribeAction(UiStep step, string action)
    {
        if (action == "sleep") return action;
        var target = step switch
        {
            { Ref: { } reference } => $"control #{reference}",
            { HasElementSelector: true } => $"control {SelectorText(step)} in {Describe(step.Window, step.Process, step.Hwnd)}",
            { Text: { Length: > 0 } } => "OCR text",
            { X: { } x, Y: { } y } => $"point {x},{y}",
            { HasWindowSelector: true } => Describe(step.Window, step.Process, step.Hwnd),
            _ => "the focused window",
        };
        return $"{action} {target}{ValueNote(action, step.Value)}";
    }

    private static string Describe(string? window, string? process, long? hwnd)
        => string.Join(", ", new[]
        {
            window is { Length: > 0 } ? $"title \"{window}\"" : null,
            process is { Length: > 0 } ? $"process \"{process}\"" : null,
            hwnd is not null ? $"hwnd {hwnd}" : null,
        }.Where(s => s is not null)) is { Length: > 0 } text ? text : "the foreground window";

    private static string SelectorText(UiStep s)
        => string.Join(" ", new[]
        {
            s.Type is { Length: > 0 } ? s.Type : null,
            s.Name is { Length: > 0 } ? $"\"{s.Name}\"" : null,
            s.AutomationId is { Length: > 0 } ? $"#{s.AutomationId}" : null,
        }.Where(v => v is not null));
}
