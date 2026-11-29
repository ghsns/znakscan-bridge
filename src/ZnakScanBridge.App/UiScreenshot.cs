using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ZnakScanBridge.App;

/// <summary>Screenshot hook for docs/UI tests (ZNAKSCAN_UI_TRAY_MENU).</summary>
internal static class UiScreenshot
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

    public static void SaveControl(Control control, string path)
    {
        var width = Math.Max(1, control.Width);
        var height = Math.Max(1, control.Height);
        using var bitmap = new Bitmap(width, height);
        control.DrawToBitmap(bitmap, new Rectangle(0, 0, width, height));
        SaveBitmap(bitmap, path);
    }

    public static void SaveWindow(IntPtr hWnd, string path)
    {
        if (!GetWindowRect(hWnd, out var rect))
            throw new InvalidOperationException("GetWindowRect failed.");

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Empty window rectangle.");

        using var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();
        try
        {
            if (!PrintWindow(hWnd, hdc, 2))
                throw new InvalidOperationException("PrintWindow failed.");
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        SaveBitmap(bitmap, path);
    }

    private static void SaveBitmap(Bitmap bitmap, string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        bitmap.Save(path, ImageFormat.Png);
    }
}
