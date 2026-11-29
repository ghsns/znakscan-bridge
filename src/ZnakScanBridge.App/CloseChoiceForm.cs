using System.Drawing;

namespace ZnakScanBridge.App;

internal enum CloseChoice
{
    Minimize,
    Exit,
    Cancel,
}

/// <summary>
/// Asked on window close (and on tray exit) while tasks are still pending or in work.
/// Three explicit buttons instead of MessageBox.YesNoCancel: the labels say what happens.
/// </summary>
internal sealed class CloseChoiceForm : DpiForm
{
    public CloseChoiceForm()
    {
        Text = "ZnakScan Bridge";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Color.White;
        ClientSize = new Size(500, 200);
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(18, 16, 18, 12),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label
        {
            Text = "Есть незавершённые задания.",
            AutoSize = true,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 11f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 8),
        };
        root.Controls.Add(title, 0, 0);

        var body = new Label
        {
            Text = "Свернуть в трей и продолжить или выйти?",
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 12),
        };
        root.Controls.Add(body, 0, 1);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0),
        };

        var cancel = new Button
        {
            Text = "Отмена",
            AutoSize = true,
            DialogResult = DialogResult.Cancel,
            Margin = new Padding(8, 0, 0, 0),
        };
        var exit = new Button
        {
            Text = "Выйти",
            AutoSize = true,
            DialogResult = DialogResult.No,
            Margin = new Padding(8, 0, 0, 0),
        };
        var minimize = new Button
        {
            Text = "Свернуть и продолжить",
            AutoSize = true,
            DialogResult = DialogResult.Yes,
            Margin = new Padding(0),
        };

        buttons.Controls.Add(cancel);
        buttons.Controls.Add(exit);
        buttons.Controls.Add(minimize);
        root.Controls.Add(buttons, 0, 2);

        Controls.Add(root);
        AcceptButton = minimize;
        CancelButton = cancel;
    }

    public CloseChoice Choice => DialogResult switch
    {
        DialogResult.Yes => CloseChoice.Minimize,
        DialogResult.No => CloseChoice.Exit,
        _ => CloseChoice.Cancel,
    };
}
