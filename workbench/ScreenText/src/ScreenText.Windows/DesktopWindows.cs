using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenText.Windows;

/// <summary>Okno najwyzszego poziomu; lista w kolejnosci Z (pierwsze na wierzchu). Ramka = DWM (bez niewidocznego cienia).</summary>
public sealed record WindowInfo(nint Hwnd, string Title, string Process, int Left, int Top, int Width, int Height, bool Minimized)
{
    public override string ToString() => $"0x{Hwnd:X} {Process,-16} {Left},{Top} {Width}x{Height}{(Minimized ? " (min)" : "")}  {Title}";
}

public static partial class DesktopWindows
{
    public static List<WindowInfo> List()
    {
        var result = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsCloaked(hwnd)) return true;
            var title = Title(hwnd);
            if (title.Length == 0) return true;
            var r = Bounds(hwnd);
            var minimized = IsIconic(hwnd);
            if (!minimized && (r.Right - r.Left <= 1 || r.Bottom - r.Top <= 1)) return true;
            result.Add(new WindowInfo(hwnd, title, ProcessName(hwnd), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, minimized));
            return true;
        }, 0);
        return result;
    }

    public static nint Foreground() => GetForegroundWindow();

    public static (string Title, string Process) GetTitleAndProcess(nint hwnd) => (Title(hwnd), ProcessName(hwnd));

    /// <summary>Minimalizuje bez aktywowania (przywracanie stanu po tescie).</summary>
    public static void Minimize(nint hwnd) => ShowWindow(hwnd, 7 /* SW_SHOWMINNOACTIVE */);

    public static bool IsMinimized(nint hwnd) => IsIconic(hwnd);

    /// <summary>Na pierwszy plan. Krotkie Alt zdejmuje blokade "kradziezy fokusu" dla procesu w tle.</summary>
    public static bool Activate(nint hwnd) => Activate(hwnd, sendAlt: true);

    public static bool Activate(nint hwnd, bool sendAlt)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
        if (GetForegroundWindow() == hwnd) return true;
        if (sendAlt)
        {
            keybd_event(0x12, 0, 0, 0);
            keybd_event(0x12, 0, 2, 0);
        }
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        for (var i = 0; i < 12 && GetForegroundWindow() != hwnd; i++) Thread.Sleep(25);
        if (GetForegroundWindow() == hwnd) return true;

        // Drugie podejscie: podpinamy sie pod watek wejscia okna na pierwszym planie.
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var ownThread = GetCurrentThreadId();
        var attached = foregroundThread != ownThread && AttachThreadInput(ownThread, foregroundThread, true);
        try
        {
            ShowWindow(hwnd, 5 /* SW_SHOW */);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(ownThread, foregroundThread, false);
        }
        for (var i = 0; i < 12 && GetForegroundWindow() != hwnd; i++) Thread.Sleep(25);
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>Okno najwyzszego poziomu pod punktem ekranu (do sprawdzania, czy kontrolka nie jest zaslonieta).</summary>
    public static nint RootAt(int x, int y)
    {
        var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
        return hwnd == 0 ? 0 : GetAncestor(hwnd, 2 /* GA_ROOT */);
    }

    public static RECT Bounds(nint hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0) return r;
        GetWindowRect(hwnd, out r);
        return r;
    }

    private static bool IsCloaked(nint hwnd)
        => DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static string Title(nint hwnd)
    {
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return "";
        var buffer = new char[length + 1];
        var read = GetWindowTextW(hwnd, buffer, buffer.Length);
        return new string(buffer, 0, read);
    }

    private static string ProcessName(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch { return "?"; }
    }

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    private delegate bool EnumProc(nint hwnd, nint param);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint param);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint hwnd);
    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool BringWindowToTop(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint hwnd, int cmd);
    [LibraryImport("user32.dll")] private static partial void keybd_event(byte vk, byte scan, uint flags, nint extra);
    [LibraryImport("user32.dll")] private static partial nint WindowFromPoint(POINT p);
    [LibraryImport("user32.dll")] private static partial nint GetAncestor(nint hwnd, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint hwnd, out RECT r);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AttachThreadInput(uint attach, uint to, [MarshalAs(UnmanagedType.Bool)] bool on);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [LibraryImport("user32.dll")] private static partial int GetWindowTextLengthW(nint hwnd);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int GetWindowTextW(nint hwnd, [Out] char[] text, int max);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
}
