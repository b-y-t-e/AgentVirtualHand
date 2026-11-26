using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Interop.UIAutomationClient;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>Jedna kontrolka w odpowiedzi: ref wystarcza do kolejnej akcji, reszta pomaga ja rozpoznac.</summary>
internal sealed record UiNode(
    int Ref, string Type, string Name, string? AutomationId, string? Value, bool Enabled, bool Focused,
    string? Toggled, int X, int Y, int Width, int Height, int Depth);

/// <summary>Kryteria wyszukania kontrolki. Okno: tytul/proces/uchwyt; w nim: nazwa, typ, AutomationId, n-ty wynik.</summary>
internal sealed record UiSelector(
    string? Window, string? Process, long? Hwnd, string? Name, string? Type, string? AutomationId, int? Index);

/// <summary>
/// Drzewo kontrolek przez UI Automation. Kazda zwrocona kontrolka dostaje krotki numer (ref) - klient
/// wskazuje nim cel kolejnej akcji bez wspolrzednych. Numery sa wspolne dla klientow i rosna;
/// pamietamy ostatnie kilka tysiecy, starsze trzeba odswiezyc nowym snapshotem.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class UiTree
{
    private const int MaxRefs = 5000;

    // Typy kontrolek UIA (UIA_*ControlTypeId) - po nazwie, jak w selektorze "type".
    private static readonly Dictionary<int, string> TypeNames = new()
    {
        [50000] = "Button", [50001] = "Calendar", [50002] = "CheckBox", [50003] = "ComboBox", [50004] = "Edit",
        [50005] = "Hyperlink", [50006] = "Image", [50007] = "ListItem", [50008] = "List", [50009] = "Menu",
        [50010] = "MenuBar", [50011] = "MenuItem", [50012] = "ProgressBar", [50013] = "RadioButton",
        [50014] = "ScrollBar", [50015] = "Slider", [50016] = "Spinner", [50017] = "StatusBar", [50018] = "Tab",
        [50019] = "TabItem", [50020] = "Text", [50021] = "ToolBar", [50022] = "ToolTip", [50023] = "Tree",
        [50024] = "TreeItem", [50025] = "Custom", [50026] = "Group", [50027] = "Thumb", [50028] = "DataGrid",
        [50029] = "DataItem", [50030] = "Document", [50031] = "SplitButton", [50032] = "Window", [50033] = "Pane",
        [50034] = "Header", [50035] = "HeaderItem", [50036] = "Table", [50037] = "TitleBar", [50038] = "Separator",
        [50039] = "SemanticZoom", [50040] = "AppBar",
    };

    private static readonly HashSet<string> Interactive =
    [
        "Button", "CheckBox", "ComboBox", "Edit", "Hyperlink", "ListItem", "MenuItem", "RadioButton", "Slider",
        "Spinner", "TabItem", "TreeItem", "DataItem", "SplitButton", "HeaderItem", "Document",
    ];

    // Kontenery bez nazwy niczego nie wnosza do snapshotu - pokazujemy tylko ich dzieci.
    private static readonly HashSet<string> Structural = ["Pane", "Group", "Custom", "Separator", "TitleBar", "ScrollBar", "Thumb"];

    private const int InvokePattern = 10000, ValuePattern = 10002, RangeValuePattern = 10003, ExpandCollapsePattern = 10005,
        SelectionItemPattern = 10010, TogglePattern = 10015, LegacyIAccessiblePattern = 10018;
    private const int ControlTypeProperty = 30003;

    private readonly IUIAutomation _uia = new CUIAutomation8();
    private readonly ConcurrentDictionary<int, (IUIAutomationElement Element, IntPtr Window)> _refs = new();
    private readonly ConcurrentQueue<int> _order = new();
    private int _next;

    public static int? TypeId(string name)
        => TypeNames.FirstOrDefault(kv => kv.Value.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value: not null } kv
            ? kv.Key : null;

    /// <summary>
    /// Snapshot okna jako lista kontrolek z wcieciem (Depth). Domyslnie tylko widoczne i "znaczace":
    /// interaktywne albo z nazwa/wartoscia; 'all' pokazuje wszystko.
    /// </summary>
    public List<UiNode> Snapshot(IntPtr window, int maxDepth, int maxNodes, bool all)
    {
        var root = _uia.ElementFromHandle(window);
        var walker = _uia.ControlViewWalker;
        var nodes = new List<UiNode>();
        Walk(root, 0, 0);
        return nodes;

        void Walk(IUIAutomationElement element, int depth, int shownDepth)
        {
            if (nodes.Count >= maxNodes || depth > maxDepth) return;
            if (!all && depth > 0 && Offscreen(element)) return; // np. zwinieta galaz - pomijamy cala

            var node = Describe(element, window, shownDepth, register: false);
            var show = node is not null && (all || IsMeaningful(node));
            if (show) nodes.Add(node! with { Ref = Register(element, window) });

            IUIAutomationElement? child;
            try { child = walker.GetFirstChildElement(element); }
            catch (COMException) { return; }
            while (child is not null && nodes.Count < maxNodes)
            {
                Walk(child, depth + 1, show ? shownDepth + 1 : shownDepth);
                try { child = walker.GetNextSiblingElement(child); }
                catch (COMException) { break; }
            }
        }
    }

    /// <summary>Kontrolki pasujace do selektora, z widocznymi i wlaczonymi na poczatku.</summary>
    public List<(IUIAutomationElement Element, UiNode Node)> Find(IntPtr window, UiSelector selector, Action check)
    {
        var root = _uia.ElementFromHandle(window);
        IUIAutomationCondition condition = _uia.CreateTrueCondition();
        if (!string.IsNullOrWhiteSpace(selector.Type))
        {
            var typeId = TypeId(selector.Type) ?? throw new DesktopException(400,
                $"Unknown control type '{selector.Type}'. Known: {string.Join(", ", TypeNames.Values)}.");
            condition = _uia.CreatePropertyCondition(ControlTypeProperty, typeId);
        }

        var found = root.FindAll(TreeScope.TreeScope_Subtree, condition);
        var matches = new List<(IUIAutomationElement Element, UiNode Node, bool Offscreen)>();
        var count = found.Length;
        for (var i = 0; i < count; i++)
        {
            check();
            var element = found.GetElement(i);
            var node = Describe(element, window, 0, register: false);
            if (node is null) continue;
            if (!string.IsNullOrWhiteSpace(selector.Name) && !TextMatch.Matches(node.Name, selector.Name)) continue;
            if (!string.IsNullOrWhiteSpace(selector.AutomationId)
                && !string.Equals(node.AutomationId, selector.AutomationId, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add((element, node, Offscreen(element)));
        }

        // Widoczne i wlaczone najpierw - zwykle o nie chodzi, gdy nazwa sie powtarza.
        return matches
            .OrderBy(m => m.Offscreen)
            .ThenByDescending(m => m.Node.Enabled)
            .Select(m => (m.Element, m.Node))
            .ToList();
    }

    public (IUIAutomationElement Element, IntPtr Window) Resolve(int reference)
        => _refs.TryGetValue(reference, out var entry)
            ? entry
            : throw new DesktopException(404, $"Ref {reference} is unknown or too old. Take a new snapshot or shot with marks.");

    public int Register(IUIAutomationElement element, IntPtr window)
    {
        var id = Interlocked.Increment(ref _next);
        _refs[id] = (element, window);
        _order.Enqueue(id);
        while (_order.Count > MaxRefs && _order.TryDequeue(out var old)) _refs.TryRemove(old, out _);
        return id;
    }

    /// <summary>Kontrolka pod danym punktem ekranu - do opisu tego, co kliknieto wspolrzednymi.</summary>
    public UiNode? At(int x, int y)
    {
        try
        {
            var element = _uia.ElementFromPoint(new tagPOINT { x = x, y = y });
            return element is null ? null : Describe(element, IntPtr.Zero, 0, register: false);
        }
        catch (COMException) { return null; }
    }

    // --- akcje ---

    public static RECT Bounds(IUIAutomationElement element)
    {
        var r = element.CurrentBoundingRectangle;
        return new RECT { Left = r.left, Top = r.top, Right = r.right, Bottom = r.bottom };
    }

    /// <summary>Punkt do klikniecia: ten, ktory poda sama kontrolka, a jak nie - srodek ramki.</summary>
    public static (int X, int Y) ClickPoint(IUIAutomationElement element)
    {
        try
        {
            var point = new tagPOINT();
            if (element.GetClickablePoint(out point) != 0) return (point.x, point.y);
        }
        catch (COMException) { }
        var r = Bounds(element);
        if (r.Right <= r.Left || r.Bottom <= r.Top)
            throw new DesktopException(409, "The control has no area on screen (hidden or scrolled away).");
        return ((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
    }

    public static bool TryInvoke(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern invoke) { invoke.Invoke(); return true; }
        if (element.GetCurrentPattern(TogglePattern) is IUIAutomationTogglePattern toggle) { toggle.Toggle(); return true; }
        if (element.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern item) { item.Select(); return true; }
        if (element.GetCurrentPattern(ExpandCollapsePattern) is IUIAutomationExpandCollapsePattern expand)
        {
            if (expand.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed) expand.Expand();
            else expand.Collapse();
            return true;
        }
        if (element.GetCurrentPattern(LegacyIAccessiblePattern) is IUIAutomationLegacyIAccessiblePattern legacy)
        {
            legacy.DoDefaultAction();
            return true;
        }
        return false;
    }

    public static bool TrySetValue(IUIAutomationElement element, string value)
    {
        if (element.GetCurrentPattern(ValuePattern) is not IUIAutomationValuePattern pattern)
            return false;
        if (pattern.CurrentIsReadOnly != 0)
            throw new DesktopException(409, "This control is read-only.");
        pattern.SetValue(value);
        return true;
    }

    public static void Toggle(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(TogglePattern) is not IUIAutomationTogglePattern toggle)
            throw new DesktopException(409, "This control cannot be toggled.");
        toggle.Toggle();
    }

    public static void Expand(IUIAutomationElement element, bool expand)
    {
        if (element.GetCurrentPattern(ExpandCollapsePattern) is not IUIAutomationExpandCollapsePattern pattern)
            throw new DesktopException(409, "This control cannot be expanded or collapsed.");
        if (expand) pattern.Expand(); else pattern.Collapse();
    }

    public static void Select(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(SelectionItemPattern) is not IUIAutomationSelectionItemPattern pattern)
            throw new DesktopException(409, "This control cannot be selected.");
        pattern.Select();
    }

    // --- opis ---

    public UiNode? Describe(IUIAutomationElement element, IntPtr window, int depth, bool register)
    {
        try
        {
            var type = TypeNames.GetValueOrDefault(element.CurrentControlType, "Unknown");
            var name = Clip(element.CurrentName, 120);
            var automationId = NullIfEmpty(element.CurrentAutomationId);
            var r = element.CurrentBoundingRectangle;

            string? value = null;
            if (element.GetCurrentPattern(ValuePattern) is IUIAutomationValuePattern vp)
                value = element.CurrentIsPassword != 0 ? "***" : NullIfEmpty(Clip(vp.CurrentValue, 200));
            else if (type == "Slider" && element.CurrentIsPassword == 0
                && element.GetCurrentPattern(RangeValuePattern) is IUIAutomationRangeValuePattern rangeValue)
                value = rangeValue.CurrentValue.ToString(CultureInfo.InvariantCulture);

            string? toggled = null;
            if (element.GetCurrentPattern(TogglePattern) is IUIAutomationTogglePattern tp)
                toggled = tp.CurrentToggleState switch
                {
                    ToggleState.ToggleState_On => "on",
                    ToggleState.ToggleState_Off => "off",
                    _ => "mixed",
                };

            var reference = register ? Register(element, window) : 0;
            return new UiNode(reference, type, name, automationId, value, element.CurrentIsEnabled != 0,
                element.CurrentHasKeyboardFocus != 0, toggled, r.left, r.top, r.right - r.left, r.bottom - r.top, depth);
        }
        catch (COMException) { return null; } // kontrolka zniknela w trakcie odczytu
    }

    private static bool IsMeaningful(UiNode node)
    {
        if (node.Width <= 0 || node.Height <= 0) return false;
        if (Interactive.Contains(node.Type)) return true;
        if (Structural.Contains(node.Type)) return node.Name.Length > 0 && node.Type is "Group";
        return node.Name.Length > 0 || node.Value is not null;
    }

    private static bool Offscreen(IUIAutomationElement element)
    {
        try { return element.CurrentIsOffscreen != 0; }
        catch (COMException) { return true; }
    }

    private static string Clip(string? text, int max)
    {
        text = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= max ? text : text[..max] + "...";
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>Zwiezly tekst snapshotu: jedna linia na kontrolke, wciecie = zagniezdzenie.</summary>
    public static string Format(WindowInfo window, IReadOnlyList<UiNode> nodes, bool truncated)
    {
        var text = new StringBuilder();
        text.Append($"window \"{window.Title}\" ({window.Process}, hwnd {window.Hwnd}) @{window.X},{window.Y} {window.Width}x{window.Height}\n");
        foreach (var n in nodes)
        {
            text.Append(' ', 2 * n.Depth + 2);
            text.Append($"[{n.Ref}] {n.Type}");
            if (n.Name.Length > 0) text.Append($" \"{n.Name}\"");
            if (n.AutomationId is not null) text.Append($" #{n.AutomationId}");
            if (n.Value is not null) text.Append($" value=\"{n.Value}\"");
            if (n.Toggled is not null) text.Append($" {n.Toggled}");
            if (!n.Enabled) text.Append(" disabled");
            if (n.Focused) text.Append(" focused");
            text.Append($" @{n.X},{n.Y} {n.Width}x{n.Height}\n");
        }
        if (truncated) text.Append("... (limit reached - narrow it with window=, raise max=, or act by selector)\n");
        return text.ToString();
    }
}
