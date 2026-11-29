using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ZnakScanBridge.App;

/// <summary>
/// Puts a QR code on the clipboard as a picture. Both PNG (Word, Chrome, modern
/// editors) and CF_BITMAP (Paint) are published so any target can paste it.
/// </summary>
internal static class QrClipboard
{
    public const string PngFormat = "PNG";

    public static DataObject? CreateData(Image? image)
    {
        if (image is null)
            return null;

        using var buffer = new MemoryStream();
        image.Save(buffer, ImageFormat.Png);
        var png = buffer.ToArray();

        var data = new DataObject();
        // MemoryStream is published as CF_PNG (TYMED_ISTREAM); the clipboard copies
        // it during SetDataObject(copy: true), so the stream may stay undisposed.
        data.SetData(PngFormat, false, new MemoryStream(png, writable: false));
        data.SetImage(image);
        return data;
    }

    public static bool Copy(Image? image)
    {
        var data = CreateData(image);
        if (data is null)
            return false;

        try
        {
            Clipboard.SetDataObject(data, copy: true, retryTimes: 8, retryDelay: 40);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
        catch (ThreadStateException)
        {
            return false;
        }
    }
}
