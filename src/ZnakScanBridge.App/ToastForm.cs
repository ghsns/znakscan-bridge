using System.Drawing;
using System.Drawing.Drawing2D;

namespace ZnakScanBridge.App;

/// <summary>
/// Borderless bottom-right notification that does not steal focus. Click opens the main window.
/// </summary>
internal sealed class ToastForm : DpiForm
{
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Action _onClick;

    public ToastForm(string title, string detail, string hint, Action onClick)
    {
        _onClick = onClick;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(15, 23, 42);
        Size = new Size(420, 124);
        Padding = new Padding(14);
        DoubleBuffered = true;
        Cursor = Cursors.Hand;

        var icon = new PictureBox
        {
            Image = AppIcon.Load().ToBitmap(),
            SizeMode = PictureBoxSizeMode.Zoom,
            Location = new Point(16, 22),
            Size = new Size(48, 48),
            BackColor = Color.Transparent,
        };

        var titleLabel = new Label
        {
            Text = title,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
            Location = new Point(78, 16),
            Size = new Size(300, 24),
            BackColor = Color.Transparent,
        };

        var detailLabel = new Label
        {
            Text = detail,
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Segoe UI", 9.5f),
            Location = new Point(78, 42),
            Size = new Size(320, 38),
            BackColor = Color.Transparent,
        };

        var hintLabel = new Label
        {
            Text = hint,
            ForeColor = Color.FromArgb(74, 222, 128),
            Font = new Font("Segoe UI", 8.5f),
            Location = new Point(78, 86),
            Size = new Size(320, 20),
            BackColor = Color.Transparent,
        };

        var close = new Label
        {
            Text = "✕",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Segoe UI", 9f),
            Location = new Point(390, 6),
            Size = new Size(20, 20),
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            BackColor = Color.Transparent,
        };
        close.Click += (_, _) => Close();

        Controls.Add(icon);
        Controls.Add(titleLabel);
        Controls.Add(detailLabel);
        Controls.Add(hintLabel);
        Controls.Add(close);

        foreach (Control control in Controls)
        {
            if (control != close)
                control.Click += (_, _) => OpenFromToast();
        }

        Click += (_, _) => OpenFromToast();
        Paint += OnPaint;

        _timer = new System.Windows.Forms.Timer { Interval = 12_000 };
        _timer.Tick += (_, _) => Close();
        _timer.Start();

        Shown += (_, _) => PositionBottomRight();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WsExNoActivate = 0x08000000;
            const int WsExToolWindow = 0x00000080;
            var cp = base.CreateParams;
            cp.ExStyle |= WsExNoActivate | WsExToolWindow;
            return cp;
        }
    }

    private void OpenFromToast()
    {
        _timer.Stop();
        Hide();
        _onClick();
        Close();
    }

    private void PositionBottomRight()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
    }

    private void OnPaint(object? sender, PaintEventArgs e)
    {
        using var pen = new Pen(Color.FromArgb(51, 65, 85), 1);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 14);
        e.Graphics.DrawPath(pen, path);
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _timer.Dispose();
        base.Dispose(disposing);
    }
}
