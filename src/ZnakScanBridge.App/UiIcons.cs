using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;

namespace ZnakScanBridge.App;

/// <summary>Small monochrome glyphs used by the compact settings buttons.</summary>
internal enum UiIcon
{
    FolderOpen,
    FolderEdit,
    Broom,
    Refresh,
    Warning,
    InstallService,
    UninstallService,
    Eye,
    EyeOff,
    Copy,
}

/// <summary>
/// GDI+-drawn 16×16/20×20 icons with a per-size cache. No image files and no emoji,
/// so the buttons look the same on every Windows install and at 100–150 % DPI.
/// </summary>
internal static class UiIcons
{
    private static readonly Color Ink = Color.FromArgb(51, 65, 85);
    private static readonly Color Fresh = Color.FromArgb(241, 245, 249);
    private static readonly Color Hover = Color.FromArgb(226, 232, 240);
    private static readonly Color Pressed = Color.FromArgb(203, 213, 225);
    private static readonly object Gate = new();
    private static readonly Dictionary<(UiIcon Icon, int Size), Bitmap> Cache = new();
    private static readonly ConditionalWeakTable<Button, Spec> Specs = new();

    private sealed class Spec
    {
        public required UiIcon Icon { get; init; }
    }

    /// <summary>Compact flat button with an icon and a short caption.</summary>
    public static Button TextButton(string text, UiIcon icon, int minimumHeight = 26)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, minimumHeight),
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            BackColor = Fresh,
            ForeColor = Ink,
            ImageAlign = ContentAlignment.MiddleLeft,
            TextImageRelation = TextImageRelation.ImageBeforeText,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(5, 1, 7, 1),
            Margin = new Padding(0, 0, 6, 2),
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = Hover;
        button.FlatAppearance.MouseDownBackColor = Pressed;
        Attach(button, icon);
        return button;
    }

    /// <summary>Square borderless icon button; the caption lives in ToolTip/AccessibleName.</summary>
    public static Button IconButton(UiIcon icon, string accessibleName, int size = 28)
    {
        var button = new Button
        {
            Text = "",
            AccessibleName = accessibleName,
            AccessibleDescription = accessibleName,
            AutoSize = false,
            Size = new Size(size, size),
            MinimumSize = new Size(size, size),
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            BackColor = Color.White,
            ImageAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(0),
            Margin = new Padding(2, 0, 0, 0),
            TabStop = true,
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Hover;
        button.FlatAppearance.MouseDownBackColor = Pressed;
        Attach(button, icon);
        return button;
    }

    /// <summary>Changes the glyph of an already created button (e.g. eye ↔ eye-off).</summary>
    public static void SetIcon(Button button, UiIcon icon)
    {
        Specs.Remove(button);
        Specs.Add(button, new Spec { Icon = icon });
        Apply(button, icon);
    }

    /// <summary>Re-renders all registered buttons for the current monitor DPI.</summary>
    public static void ApplyAll(Control root)
    {
        ApplyTo(root);
    }

    private static void ApplyTo(Control control)
    {
        if (control is Button button && Specs.TryGetValue(button, out var spec))
            Apply(button, spec.Icon);

        foreach (Control child in control.Controls)
            ApplyTo(child);
    }

    private static void Attach(Button button, UiIcon icon)
    {
        Specs.Add(button, new Spec { Icon = icon });
        Apply(button, icon);
    }

    private static void Apply(Button button, UiIcon icon)
    {
        var size = IconSize(button.DeviceDpi);
        var previous = button.Image;
        button.Image = CreateImage(icon, size);
        previous?.Dispose();
    }

    private static int IconSize(int deviceDpi) => deviceDpi >= 120 ? 20 : 16;

    private static Bitmap CreateImage(UiIcon icon, int size)
    {
        lock (Gate)
            return new Bitmap(GetCached(icon, size));
    }

    private static Bitmap GetCached(UiIcon icon, int size)
    {
        if (Cache.TryGetValue((icon, size), out var cached))
            return cached;

        var bitmap = Draw(icon, size);
        Cache[(icon, size)] = bitmap;
        return bitmap;
    }

    private static Bitmap Draw(UiIcon icon, int size)
    {
        var bitmap = new Bitmap(size, size);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.Clear(Color.Transparent);

        var scale = size / 20f;
        using var pen = new Pen(Ink, Math.Max(1f, 1.55f * scale))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var brush = new SolidBrush(Ink);
        using var soft = new SolidBrush(Color.FromArgb(226, 232, 240));

        PointF P(float x, float y) => new(x * scale, y * scale);
        RectangleF R(float x, float y, float width, float height) =>
            new(x * scale, y * scale, width * scale, height * scale);
        void DrawRect(float x, float y, float width, float height)
        {
            var rect = R(x, y, width, height);
            graphics.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
        }

        switch (icon)
        {
            case UiIcon.FolderOpen:
                DrawFolder(graphics, pen, P, 18f, 16f);
                break;

            case UiIcon.FolderEdit:
                DrawFolder(graphics, pen, P, 15f, 13f);
                graphics.DrawLine(pen, P(11f, 17f), P(17f, 11f));
                graphics.DrawLine(pen, P(13.7f, 11f), P(17f, 11f));
                graphics.DrawLine(pen, P(17f, 11f), P(17f, 14.3f));
                break;

            case UiIcon.Broom:
                graphics.DrawLine(pen, P(15.5f, 3.5f), P(9f, 10f));
                using (var bristles = new GraphicsPath())
                {
                    bristles.AddPolygon(new[]
                    {
                        P(9f, 9f), P(12f, 12f), P(8f, 16f), P(5f, 13f),
                    });
                    graphics.FillPath(soft, bristles);
                    graphics.DrawPath(pen, bristles);
                }
                graphics.DrawLine(pen, P(6.2f, 14.2f), P(5.4f, 16.2f));
                graphics.DrawLine(pen, P(8.4f, 15.4f), P(7.8f, 17f));
                break;

            case UiIcon.Refresh:
                var arc = R(3.5f, 3.5f, 13f, 13f);
                graphics.DrawArc(pen, arc, 40f, 285f);
                graphics.DrawLine(pen, P(15f, 6f), P(11.4f, 6.2f));
                graphics.DrawLine(pen, P(15f, 6f), P(15f, 9.7f));
                break;

            case UiIcon.Warning:
                using (var triangle = new GraphicsPath())
                {
                    triangle.AddPolygon(new[] { P(10f, 3f), P(18f, 17f), P(2f, 17f) });
                    graphics.FillPath(soft, triangle);
                    graphics.DrawPath(pen, triangle);
                }
                graphics.DrawLine(pen, P(10f, 7.5f), P(10f, 12f));
                var dot = R(9.2f, 13.6f, 1.6f, 1.6f);
                graphics.FillEllipse(brush, dot);
                break;

            case UiIcon.InstallService:
                graphics.DrawLine(pen, P(10f, 3f), P(10f, 11.5f));
                graphics.DrawLine(pen, P(6.4f, 8f), P(10f, 11.5f));
                graphics.DrawLine(pen, P(13.6f, 8f), P(10f, 11.5f));
                graphics.DrawLines(pen, new[]
                {
                    P(3f, 13f), P(3f, 17f), P(17f, 17f), P(17f, 13f),
                });
                break;

            case UiIcon.UninstallService:
                graphics.DrawLine(pen, P(3.5f, 6f), P(16.5f, 6f));
                graphics.DrawLine(pen, P(8f, 3.8f), P(12f, 3.8f));
                graphics.DrawLines(pen, new[]
                {
                    P(5.5f, 6f), P(6.5f, 17f), P(13.5f, 17f), P(14.5f, 6f),
                });
                graphics.DrawLine(pen, P(9f, 9f), P(9f, 14f));
                graphics.DrawLine(pen, P(11f, 9f), P(11f, 14f));
                break;

            case UiIcon.Eye:
                DrawEye(graphics, pen, P, R, brush);
                break;

            case UiIcon.EyeOff:
                DrawEye(graphics, pen, P, R, brush);
                graphics.DrawLine(pen, P(3f, 3f), P(17f, 17f));
                break;

            case UiIcon.Copy:
                DrawRect(3f, 6f, 9f, 11f);
                DrawRect(8f, 3f, 9f, 11f);
                break;
        }

        return bitmap;
    }

    private static void DrawFolder(
        Graphics graphics, Pen pen, Func<float, float, PointF> p, float right, float bottom)
    {
        var scaleX = right / 18f;
        var scaleY = bottom / 16f;
        PointF Q(float x, float y) => p(x * scaleX, y * scaleY);

        using var folder = new GraphicsPath();
        folder.AddPolygon(new[]
        {
            Q(2f, 6f), Q(8f, 6f), Q(10f, 8f), Q(18f, 8f), Q(18f, 16f), Q(2f, 16f),
        });
        using var fill = new SolidBrush(Color.FromArgb(226, 232, 240));
        graphics.FillPath(fill, folder);
        graphics.DrawPath(pen, folder);
    }

    private static void DrawEye(
        Graphics graphics, Pen pen, Func<float, float, PointF> p,
        Func<float, float, float, float, RectangleF> r, Brush brush)
    {
        using var eye = new GraphicsPath();
        eye.AddBezier(p(2f, 10f), p(5.5f, 4.5f), p(14.5f, 4.5f), p(18f, 10f));
        eye.AddBezier(p(18f, 10f), p(14.5f, 15.5f), p(5.5f, 15.5f), p(2f, 10f));
        graphics.DrawPath(pen, eye);
        graphics.FillEllipse(brush, r(7.6f, 7.6f, 4.8f, 4.8f));
    }
}
