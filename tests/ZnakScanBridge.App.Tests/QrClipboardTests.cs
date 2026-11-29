using System.Drawing;
using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class QrClipboardTests
{
    private const string Payload = "http://192.168.1.50:8737/pair?token=clipboard-test-token";

    [Fact]
    public void DataObject_ContainsPngAndBitmap()
    {
        using var image = QrImage.Create(Payload, 6);
        var data = QrClipboard.CreateData(image);

        Assert.NotNull(data);
        Assert.True(data!.GetDataPresent(QrClipboard.PngFormat));
        Assert.True(data.GetDataPresent(DataFormats.Bitmap));

        var stream = Assert.IsAssignableFrom<Stream>(data.GetData(QrClipboard.PngFormat));
        using var decoded = new Bitmap(stream);
        Assert.Equal(image.Width, decoded.Width);
        Assert.Equal(image.Height, decoded.Height);
    }

    [Fact]
    public void Copy_PublishesQrImageToClipboard()
    {
        Sta.Run(() =>
        {
            using var image = QrImage.Create(Payload, 6);
            Assert.True(QrClipboard.Copy(image), "Clipboard.SetDataObject returned false");

            Assert.True(Clipboard.ContainsImage(), "clipboard has no bitmap");
            using var pasted = Clipboard.GetImage();
            Assert.NotNull(pasted);
            Assert.Equal(image.Width, pasted!.Width);
            Assert.Equal(image.Height, pasted.Height);

            Assert.True(Clipboard.ContainsData(QrClipboard.PngFormat), "clipboard has no PNG");
            var stream = Assert.IsAssignableFrom<Stream>(Clipboard.GetData(QrClipboard.PngFormat));
            using var decoded = new Bitmap(stream);
            Assert.Equal(image.Width, decoded.Width);
            Assert.Equal(image.Height, decoded.Height);

            // Leave the clipboard in a clean state for the next test/manual run.
            Clipboard.Clear();
        });
    }
}
