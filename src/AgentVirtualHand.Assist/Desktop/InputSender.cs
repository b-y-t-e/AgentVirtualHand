using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>
/// Mysz i klawiatura przez SendInput. Kazde nacisniecie idzie razem z puszczeniem w jednej paczce,
/// wiec przerwane zadanie nie zostawia wcisnietego klawisza.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class InputSender
{
    private const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RETURN = 0x0D;

    public static void Click(int x, int y, Action check, string button = "left", int count = 1)
    {
        check();
        MoveTo(x, y);
        var (down, up) = button switch
        {
            "right" => (Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP),
            "middle" => (Native.MOUSEEVENTF_MIDDLEDOWN, Native.MOUSEEVENTF_MIDDLEUP),
            _ => (Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP),
        };
        var inputs = new List<Native.INPUT>();
        for (var i = 0; i < count; i++) { inputs.Add(Mouse(down)); inputs.Add(Mouse(up)); }
        check();
        Send(inputs);
    }

    public static void MoveTo(int x, int y)
    {
        if (!Native.SetCursorPos(x, y))
            throw new DesktopException(409, "Windows blocked mouse movement (the screen may be locked).");
        Thread.Sleep(20); // czesc aplikacji reaguje na klik dopiero po zauwazeniu ruchu (hover)
    }

    /// <summary>Kolko myszy: dodatnie = w dol strony, ujemne = w gore (w "zabkach", 1 = jedna linia kolka).</summary>
    public static void Scroll(int x, int y, int notches, Action check)
    {
        check();
        MoveTo(x, y);
        var input = Mouse(Native.MOUSEEVENTF_WHEEL);
        input.u.mi.mouseData = unchecked((uint)(-notches * 120));
        check();
        Send([input]);
    }

    /// <summary>Wpisuje tekst znak po znaku jako Unicode - niezalezne od ukladu klawiatury.</summary>
    public static void TypeText(string text, Action check)
    {
        var inputs = new List<Native.INPUT>();
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { inputs.Add(Key(VK_RETURN, false)); inputs.Add(Key(VK_RETURN, true)); continue; }
            inputs.Add(Unicode(ch, false));
            inputs.Add(Unicode(ch, true));
        }
        // Paczkami - bardzo dlugi tekst w jednym SendInput gubi znaki w czesci aplikacji.
        for (var i = 0; i < inputs.Count; i += 200)
        {
            check();
            Send(inputs.Skip(i).Take(200).ToList());
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// Skroty oddzielone spacja, klawisze w skrocie przez '+': "ctrl+a delete", "alt+f4", "win+r", "enter".
    /// </summary>
    public static ushort[][] ParseKeys(string sequence)
        => sequence.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(chord => chord.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(ParseKey).ToArray())
            .ToArray();

    public static void SelectAll(Action check) => Keys([[VK_CONTROL, (ushort)'A']], check);

    public static void Keys(ushort[][] chords, Action check)
    {
        foreach (var keys in chords)
        {
            check();
            var inputs = new List<Native.INPUT>();
            foreach (var k in keys) inputs.Add(Key(k, false));
            for (var i = keys.Length - 1; i >= 0; i--) inputs.Add(Key(keys[i], true));
            Send(inputs);
            Thread.Sleep(30);
        }
    }

    /// <summary>Samo stukniecie Alt - pozwala potem przeniesc okno na pierwszy plan (patrz DesktopWindows.Activate).</summary>
    public static void TapAlt() => Send([Key(VK_MENU, false), Key(VK_MENU, true)]);

    private static ushort ParseKey(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        switch (key)
        {
            case "ctrl" or "control": return VK_CONTROL;
            case "shift": return VK_SHIFT;
            case "alt": return VK_MENU;
            case "win" or "windows" or "meta": return VK_LWIN;
            case "enter" or "return": return VK_RETURN;
            case "tab": return 0x09;
            case "esc" or "escape": return 0x1B;
            case "space": return 0x20;
            case "backspace": return 0x08;
            case "delete" or "del": return 0x2E;
            case "insert" or "ins": return 0x2D;
            case "home": return 0x24;
            case "end": return 0x23;
            case "pageup" or "pgup": return 0x21;
            case "pagedown" or "pgdn": return 0x22;
            case "left": return 0x25;
            case "up": return 0x26;
            case "right": return 0x27;
            case "down": return 0x28;
            case "printscreen": return 0x2C;
            case "apps" or "menu": return 0x5D;
        }
        if (key.Length >= 2 && key[0] == 'f' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24)
            return (ushort)(0x70 + f - 1);
        if (key.Length == 1)
        {
            var c = key[0];
            if (c is >= 'a' and <= 'z') return (ushort)char.ToUpperInvariant(c);
            if (c is >= '0' and <= '9') return c;
            var scan = Native.VkKeyScan(c);
            if (scan != -1) return (ushort)(scan & 0xFF);
        }
        throw new DesktopException(400, $"Unknown key '{name}'. Use e.g. ctrl+s, alt+f4, enter, tab, esc, f5, up, a-z, 0-9.");
    }

    private static Native.INPUT Mouse(uint flags) => new()
    {
        type = Native.INPUT_MOUSE,
        u = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flags } },
    };

    private static Native.INPUT Key(ushort vk, bool up)
    {
        // Strzalki, Home/End, Insert/Delete, PageUp/Down i Win to klawisze "rozszerzone".
        var extended = vk is >= 0x21 and <= 0x2E or VK_LWIN or 0x5D;
        return new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            u = new Native.InputUnion
            {
                ki = new Native.KEYBDINPUT
                {
                    wVk = vk,
                    dwFlags = (up ? Native.KEYEVENTF_KEYUP : 0) | (extended ? Native.KEYEVENTF_EXTENDEDKEY : 0),
                },
            },
        };
    }

    private static Native.INPUT Unicode(char ch, bool up) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.InputUnion
        {
            ki = new Native.KEYBDINPUT { wScan = ch, dwFlags = Native.KEYEVENTF_UNICODE | (up ? Native.KEYEVENTF_KEYUP : 0) },
        },
    };

    private static void Send(IReadOnlyList<Native.INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        var sent = Native.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Native.INPUT>());
        if (sent != inputs.Count)
            throw new DesktopException(409,
                "Windows blocked the input (the target may run as administrator, or the screen is locked).");
    }
}
