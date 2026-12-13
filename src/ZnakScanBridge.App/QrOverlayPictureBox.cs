using System.Drawing;
using System.Drawing.Drawing2D;

namespace ZnakScanBridge.App;

/// <summary>
/// QR preview for the internet tab. When the session code has already been used,
/// the image is dimmed and a red diagonal «ИСПОЛЬЗОВАН» band is painted on top.
/// The image itself is kept so the operator still sees which QR it was, while
/// copying is disabled by the caller (the payload is cleared).
/// </summary>
internal sealed class QrOverlayPictureBox : PictureBox
{
    private bool _used;

    public bool Used
    {
        get => _used;
        set
        {
            if (_used == value)
                return;
            _used = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs pe)
    {
        base.OnPaint(pe);
        if (!Used || Image is null)
            return;

        DrawOverlay(pe.Graphics, ClientRectangle);
    }

    /// <summary>Paints the dim veil, red band and caption; separated for UI tests.</summary>
    internal static void DrawOverlay(Graphics graphics, Rectangle rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        var state = graphics.Save();
        try
        {
            // Dim the QR so the overlay text stays the main signal.
            using var veil = new SolidBrush(Color.FromArgb(170, 255, 255, 255));
            graphics.FillRectangle(veil, rect);

            graphics.TranslateTransform(rect.Width / 2f, rect.Height / 2f);
            graphics.RotateTransform(-30f);

            var bandHeight = Math.Max(22f, rect.Height * 0.13f);
            var band = new RectangleF(-rect.Width * 0.8f, -bandHeight / 2f, rect.Width * 1.6f, bandHeight);
            using var red = new SolidBrush(Color.FromArgb(225, 185, 28, 28));
            graphics.FillRectangle(red, band);

            var family = SystemFonts.MessageBoxFont?.FontFamily ?? SystemFonts.DefaultFont.FontFamily;
            var fontSize = Math.Clamp(rect.Height * 0.052f, 8f, 16f);
            using var font = new Font(family, fontSize, FontStyle.Bold, GraphicsUnit.Point);
            using var white = new SolidBrush(Color.White);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
            };
            graphics.DrawString("ИСПОЛЬЗОВАН", font, white, band, format);
        }
        finally
        {
            graphics.Restore(state);
        }
    }
}
