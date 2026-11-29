using System.Drawing;

namespace ZnakScanBridge.App;

/// <summary>
/// Per-monitor DPI layout.
///
/// Programmatic forms report AutoScaleDimensions equal to the current DPI, so built-in
/// AutoScale does nothing on 4K at 150-200%. Once the handle exists we install the
/// 96-DPI design dimensions (or an emulated design DPI from ZNAKSCAN_UI_SCALE) and call
/// PerformAutoScale; nested AutoSize/TableLayout/FlowLayout containers are recalculated.
/// </summary>
internal class DpiForm : Form
{
    private bool _scaled;

    public DpiForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_scaled)
            return;
        _scaled = true;

        var actual = DeviceDpi / 96f;
        var desired = ReadForcedScale() ?? actual;
        if (desired <= 0f)
            desired = actual;

        var designDpi = DeviceDpi / desired;
        AutoScaleDimensions = new SizeF(designDpi, designDpi);
        PerformAutoScale();
        PerformLayout();

        if (Math.Abs(desired - actual) > 0.01f)
        {
            var fontFactor = desired / actual;
            if (Math.Abs(fontFactor - 1f) > 0.01f)
                ScaleFonts(this, fontFactor);
        }
    }

    private static float? ReadForcedScale()
    {
        var raw = Environment.GetEnvironmentVariable("ZNAKSCAN_UI_SCALE");
        if (float.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var scale) &&
            scale is >= 0.5f and <= 3f)
            return scale;
        return null;
    }

    private static void ScaleFonts(Control parent, float factor)
    {
        foreach (Control child in parent.Controls)
        {
            if (child.Font is { } font)
                child.Font = new Font(font.FontFamily,
                    Math.Max(1f, font.SizeInPoints * factor), font.Style, GraphicsUnit.Point);
            ScaleFonts(child, factor);
        }
    }
}
