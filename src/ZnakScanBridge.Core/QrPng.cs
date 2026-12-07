using QRCoder;

namespace ZnakScanBridge.Core;

/// <summary>
/// QR code as PNG bytes. Used by the loopback admin API so a caller can render the
/// same pairing QR the window shows, without <c>System.Drawing</c>.
/// </summary>
public static class QrPng
{
    public static byte[] Create(string text, int pixelsPerModule = 8)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule, drawQuietZones: true);
    }
}
