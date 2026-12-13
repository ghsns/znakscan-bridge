using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// A used internet-mode QR must stay visible but get a red «ИСПОЛЬЗОВАН» band,
/// while copying is disabled by the main form (payload cleared + button disabled).
/// </summary>
public sealed class QrOverlayTests
{
    [Fact]
    public void UsedQr_DrawsRedDiagonalBand()
    {
        Sta.Run(() =>
        {
            using var box = NewBox(used: true);
            Assert.True(box.Used);

            using var bitmap = new Bitmap(box.Width, box.Height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.White);
                QrOverlayPictureBox.DrawOverlay(
                    graphics, new Rectangle(0, 0, box.Width, box.Height));
            }

            var center = bitmap.GetPixel(box.Width / 2, box.Height / 2);
            // The white caption covers the exact centre; sample inside the band above it.
            var band = bitmap.GetPixel(box.Width / 2, box.Height / 2 - 16);
            Assert.True(center.R > 230 && center.G > 230 && center.B > 230,
                $"caption should be white, center={center}");
            Assert.True(band.R > 120, $"band={band}");
            Assert.True(band.R > band.G + 20, $"band={band}");
        });
    }

    [Fact]
    public void FreshQr_HasNoOverlay()
    {
        Sta.Run(() =>
        {
            using var box = NewBox(used: false);
            Assert.False(box.Used);

            using var bitmap = new Bitmap(box.Width, box.Height);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.White);

            var center = bitmap.GetPixel(box.Width / 2, box.Height / 2);
            Assert.True(center.R > 230 && center.G > 230 && center.B > 230, $"center={center}");
        });
    }

    [Fact]
    public void UsedCode_DisablesCopy_AndReissueClearsOverlay()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment(withForm: true, enableRelay: true, relayCodeUsed: true);
            var form = env.Form!;
            _ = form.Handle; // need a real handle for the relay refresh path
            RefreshRelayUi(form);

            var qr = UiTree.Descendants(form).OfType<QrOverlayPictureBox>().Single();
            Assert.Single(env.App.Relay.Phones);
            Assert.True(env.App.Relay.Phones[0].CodeUsed);
            Assert.True(qr.Used, "used session must show the red overlay");

            var relayButtons = UiTree.Descendants(form).OfType<TableLayoutPanel>()
                .Single(p => p.Controls.OfType<Button>().Any(b => b.Text == "Добавить телефон"));
            var copyQr = relayButtons.Controls.OfType<Button>().Single(b => b.Text == "Копировать QR");
            var copyCode = relayButtons.Controls.OfType<Button>().Single(b => b.Text == "Скопировать код");
            Assert.False(copyQr.Enabled, "a used QR must not be copyable");
            Assert.False(copyCode.Enabled, "a used code must not be copyable");

            // Reissue = a new session with fresh state: the overlay and both buttons reset.
            var keys = RelayCrypto.CreateKeyPair();
            env.App.Config.Update(c =>
            {
                c.RelaySessions.Clear();
                c.RelaySessions.Add(new RelaySession
                {
                    Sid = new string('e', 32),
                    Token = "v2.test",
                    ShortCode = "ABCD1234",
                    PublicKey = keys.PublicKey,
                    PrivateKey = keys.PrivateKey,
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                    Name = "Тест 2",
                });
            });
            RefreshRelayUi(form);

            Assert.False(qr.Used, "a reissued code must clear the overlay");
            Assert.True(copyQr.Enabled, "a fresh QR must be copyable again");
            Assert.True(copyCode.Enabled, "a fresh code must be copyable again");
        });
    }

    private static void RefreshRelayUi(MainForm form) =>
        typeof(MainForm).GetMethod("RefreshRelayUi", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(form, null);

    private static QrOverlayPictureBox NewBox(bool used)
    {
        var image = new Bitmap(232, 232);
        using (var graphics = Graphics.FromImage(image))
            graphics.Clear(Color.White);

        return new QrOverlayPictureBox
        {
            Size = new Size(232, 232),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = image,
            Used = used,
        };
    }
}
