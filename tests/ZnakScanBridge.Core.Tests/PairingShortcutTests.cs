using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>Ярлык Windows на страницу сопряжения службы.</summary>
public sealed class PairingShortcutTests
{
    [Fact]
    public void Body_IsInternetShortcutWithUrl()
    {
        var body = PairingShortcut.Body("http://127.0.0.1:8737/pairing?t=abc");

        Assert.Equal("[InternetShortcut]\r\nURL=http://127.0.0.1:8737/pairing?t=abc\r\n", body);
    }

    [Fact]
    public void FileNames_AreUrlShortcuts()
    {
        Assert.EndsWith(".url", PairingShortcut.FileName, StringComparison.Ordinal);
        Assert.EndsWith(".url", PairingShortcut.DesktopFileName, StringComparison.Ordinal);
        Assert.NotEqual(PairingShortcut.FileName, PairingShortcut.DesktopFileName);
    }
}
