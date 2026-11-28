using System.Drawing;
using QRCoder;

namespace ZnakScanBridge.App;

internal static class QrImage
{
    public static Bitmap Create(string text, int pixelsPerModule = 8)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(pixelsPerModule, drawQuietZones: true);
        using var stream = new MemoryStream(png);
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }
}

internal static class AppIcon
{
    private static Icon? _cached;

    public static Icon Load()
    {
        if (_cached is not null)
            return _cached;

        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("ZnakScanBridge.app.ico");
            if (stream is not null)
            {
                using var icon = new Icon(stream);
                _cached = (Icon)icon.Clone();
                return _cached;
            }
        }
        catch { /* fall back */ }

        _cached = (Icon)SystemIcons.Application.Clone();
        return _cached;
    }
}
