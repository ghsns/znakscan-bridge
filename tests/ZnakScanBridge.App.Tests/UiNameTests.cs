using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// The desktop program is called «Модуль связи с телефоном» in the UI. The internal
/// name «ZnakScan Bridge» stays in the exe, config folder and API (name in /health).
/// </summary>
public sealed class UiNameTests
{
    private const string InternalName = "ZnakScan Bridge";
    private const string HumanName = "Модуль связи с телефоном";
    private const string Tagline = "ZnakScan · обмен заданиями и результатами с 1С/Excel";

    [Fact]
    public void OnePlaceForTheName()
    {
        Assert.Equal(HumanName, BridgeInfo.UiProductName);
        Assert.Equal(HumanName, AppInfo.Title);
        Assert.Equal(Tagline, BridgeInfo.UiTagline);
        Assert.Equal(Tagline, AppInfo.Tagline);

        // /health and /status keep the API name: clients may match on it.
        Assert.Equal(InternalName, BridgeInfo.ProductName);
    }

    [Fact]
    public void WindowTitle_AndHeader_UseHumanName()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            Assert.Equal(HumanName, form.Text);
            Assert.DoesNotContain(InternalName, form.Text);

            var labels = UiTree.Descendants(form).OfType<Label>().ToArray();
            Assert.Contains(labels, l => l.Text == HumanName);
            Assert.Contains(labels, l => l.Text == Tagline);
        });
    }

    [Fact]
    public void VisibleTexts_DoNotShowInternalName()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var texts = UiTree.Texts(env.Form!).Append(env.Form!.Text);

            // Deliberately still «ZnakScan Bridge»: the exe name, %APPDATA%\ZnakScanBridge,
            // the /health name field, the GitHub repo/releases and log file names.
            foreach (var text in texts)
                Assert.DoesNotContain(InternalName, text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TrayTooltip_FitsWindowsLimit_AndKeepsName()
    {
        var cases = new (bool running, bool lan, int port, string? address, int pending, string relay, string update)[]
        {
            (true, true, 8737, "192.168.1.100", 0, "", ""),
            (true, true, 8737, "10.10.10.10", 12, " · relay", " · обновление"),
            (true, false, 8737, null, 0, "", ""),
            (false, true, 8737, "192.168.1.100", 3, " · relay", ""),
        };

        foreach (var c in cases)
        {
            var text = TrayAppContext.BuildTrayText(
                c.running, c.lan, c.port, c.address, c.pending, c.relay, c.update);
            Assert.True(text.Length <= 63, $"tooltip is {text.Length} chars: {text}");
            Assert.Contains(HumanName, text);
            Assert.DoesNotContain(InternalName, text);
        }
    }
}
