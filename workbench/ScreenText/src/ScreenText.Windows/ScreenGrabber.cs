using System.Runtime.InteropServices;

namespace ScreenText.Windows;

/// <summary>Piksele BGRA32, wiersze od gory, stride = Width*4.</summary>
public sealed record BgraFrame(int Width, int Height, byte[] Pixels)
{
    public GrayImage ToGray() => GrayImage.FromBgra32(Pixels, Width, Height);
}

/// <summary>Zrzut pulpitu przez GDI (BitBlt + CAPTUREBLT, lapie tez okna warstwowe).</summary>
public static partial class ScreenGrabber
{
    /// <summary>Wlacza per-monitor DPI v2, zeby wspolrzedne byly fizycznymi pikselami. Wolac raz, na starcie.</summary>
    public static void EnableDpiAwareness() => SetProcessDpiAwarenessContext(-4);

    /// <summary>Monitor glowny.</summary>
    public static BgraFrame CapturePrimary()
        => Capture(0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));

    public static BgraFrame Capture(int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("Capture area is empty.");
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        try
        {
            if (screen == IntPtr.Zero || memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("GDI could not allocate capture resources.");
            var old = SelectObject(memory, bitmap);
            var copied = BitBlt(memory, 0, 0, width, height, screen, left, top, SRCCOPY | CAPTUREBLT);
            SelectObject(memory, old);
            if (!copied) throw new InvalidOperationException("The screen cannot be captured (locked screen or UAC prompt?).");

            var pixels = new byte[width * height * 4];
            var header = new BITMAPINFOHEADER { biSize = 40, biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
            if (GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref header, 0) == 0)
                throw new InvalidOperationException("Reading captured pixels failed.");
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new BgraFrame(width, height, pixels);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private const int SM_CXSCREEN = 0, SM_CYSCREEN = 1;
    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }

    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetProcessDpiAwarenessContext(nint value);
    [LibraryImport("user32.dll")] private static partial IntPtr GetDC(IntPtr hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateCompatibleDC(IntPtr dc);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [LibraryImport("gdi32.dll")] private static partial IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(IntPtr obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(IntPtr dc);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFOHEADER info, uint usage);
}
