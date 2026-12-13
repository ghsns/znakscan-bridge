using System.Drawing;
using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Manual support report dialog: shows the masked zip, asks for a comment and only
/// uploads after an explicit click. The local file is never deleted.
/// </summary>
internal sealed class SupportReportForm : DpiForm
{
    private readonly string _reportPath;
    private readonly SupportReportSettings _settings;
    private readonly SupportReportUploader _uploader;
    private readonly bool _ownsUploader;
    private bool _busy;

    internal Label ReportInfo { get; }
    internal Label Hint { get; }
    internal TextBox CommentBox { get; }
    internal Button SendButton { get; }
    internal Button MailButton { get; }
    internal Button ShowFileButton { get; }
    internal Button CancelActionButton { get; }
    internal SupportUploadResult? LastResult { get; private set; }

    public SupportReportForm(
        string reportPath,
        SupportReportSettings settings,
        SupportReportUploader? uploader = null)
    {
        _reportPath = reportPath;
        _settings = settings;
        _ownsUploader = uploader is null;
        _uploader = uploader ?? new SupportReportUploader();

        Text = "Отчёт об ошибке";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(700, 400);
        MinimumSize = new Size(700, 400);
        BackColor = Color.White;
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
        Padding = new Padding(12);

        var size = SafeSize(reportPath);
        ReportInfo = new Label
        {
            Text = $"Отчёт: {reportPath}\nРазмер: {size / 1024.0:0.0} КБ",
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 6),
        };

        var warning = new Label
        {
            Text = "Журналы замаскированы: телефоны, пользователь Windows, IP-адреса, " +
                   "пути In/Out/Processed и имена файлов заменены. В отчёте остаются " +
                   "технические данные: версия, ОС, тексты ошибок и коды.",
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 8),
        };

        var commentLabel = new Label
        {
            Text = "Что делали и что пошло не так:",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        };

        CommentBox = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            MaxLength = SupportReportDefaults.MaxCommentLength,
            PlaceholderText = "Что делали и что пошло не так",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 6),
        };

        Hint = new Label
        {
            Text = settings.CanUpload
                ? "Отчёт будет отправлен на сервер поддержки; срок хранения — 1 день."
                : "Ключ отправки не настроен — отправьте отчёт почтой.",
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = settings.CanUpload ? Color.FromArgb(51, 65, 85) : Color.FromArgb(180, 83, 9),
            Margin = new Padding(0, 0, 0, 8),
        };

        SendButton = ActionButton("Отправить разработчику", 165);
        SendButton.Enabled = _settings.CanUpload;
        SendButton.Click += async (_, _) => await SendAsync();
        MailButton = ActionButton("Открыть почту", 120);
        MailButton.Click += (_, _) => Diagnostics.ComposeMail(_reportPath, CommentBox.Text);
        ShowFileButton = ActionButton("Показать файл", 125);
        ShowFileButton.Click += (_, _) => Diagnostics.Reveal(_reportPath);
        CancelActionButton = ActionButton("Отмена", 85);
        CancelActionButton.DialogResult = DialogResult.Cancel;

        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 0),
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        foreach (var button in new[] { ShowFileButton, MailButton, SendButton, CancelActionButton })
        {
            button.AutoSize = false;
            button.MinimumSize = Size.Empty;
            button.Dock = DockStyle.Fill;
            button.Height = 34;
            button.Margin = new Padding(3, 0, 3, 0);
            buttons.Controls.Add(button);
        }

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Margin = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(ReportInfo, 0, 0);
        layout.Controls.Add(warning, 0, 1);
        layout.Controls.Add(commentLabel, 0, 2);
        layout.Controls.Add(CommentBox, 0, 3);
        layout.Controls.Add(Hint, 0, 4);
        layout.Controls.Add(buttons, 0, 5);
        Controls.Add(layout);

        AcceptButton = SendButton;
        base.CancelButton = CancelActionButton;
    }

    private static Button ActionButton(string text, int minimumWidth) => new()
    {
        Text = text,
        AutoSize = true,
        MinimumSize = new Size(minimumWidth, 30),
        Margin = new Padding(6, 0, 0, 0),
    };

    private static long SafeSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private async Task SendAsync()
    {
        if (_busy || !_settings.CanUpload)
            return;

        _busy = true;
        SetBusy(true);
        try
        {
            SupportUploadResult result;
            try
            {
                result = await _uploader.UploadAsync(
                    _reportPath,
                    _settings,
                    CommentBox.Text,
                    AppInfo.Version,
                    Environment.OSVersion.VersionString);
            }
            catch (Exception ex)
            {
                result = SupportUploadResult.Failure("ошибка: " + ex.Message);
            }

            LastResult = result;
            if (result.Ok)
            {
                var expiry = result.ExpiresAt is { } at
                    ? $" Срок хранения — 1 день (до {at.ToLocalTime():dd.MM.yyyy HH:mm})."
                    : " Срок хранения — 1 день.";
                Hint.Text = $"Отчёт отправлен. id: {result.Id}.{expiry}";
                Hint.ForeColor = Color.FromArgb(22, 101, 52);
                MessageBox.Show(this,
                    $"Отчёт отправлен разработчику.\n\nid: {result.Id}\n{expiry.Trim()}",
                    "Отчёт об ошибке", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                var error = result.Error ?? "неизвестная ошибка";
                Hint.Text = "Не отправлено: " + error + " — можно отправить отчёт почтой.";
                Hint.ForeColor = Color.FromArgb(185, 28, 28);
                MessageBox.Show(this,
                    "Не удалось отправить отчёт.\n\n" + error +
                    "\n\nЛокальный файл сохранён. Нажмите «Открыть почту», чтобы отправить его вручную.",
                    "Отчёт об ошибке", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _busy = false;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        SendButton.Text = busy ? "Отправка…" : "Отправить разработчику";
        SendButton.Enabled = !busy && _settings.CanUpload;
        MailButton.Enabled = !busy;
        ShowFileButton.Enabled = !busy;
        CancelActionButton.Enabled = !busy;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsUploader)
            _uploader.Dispose();
        base.Dispose(disposing);
    }
}
