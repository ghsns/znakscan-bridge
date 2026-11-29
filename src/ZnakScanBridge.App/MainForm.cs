using System.Drawing;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal sealed class MainForm : DpiForm
{
    private readonly AppBootstrap _app;
    private readonly Label _statusLabel;
    private readonly Panel _banner;
    private readonly Label _bannerLabel;
    private readonly Panel _updateBanner;
    private readonly Label _updateLabel;
    private readonly Button _networkButton;
    private readonly PictureBox _qr;
    private readonly ComboBox _addresses;
    private readonly Button _copyQr;
    private readonly Label _pairCode;
    private readonly CheckBox _autostart;
    private readonly CheckBox _showOnStart;
    private readonly CheckBox _minimizeToTray;
    private readonly CheckBox _deleteAfterProcess;
    private readonly NumericUpDown _retentionDays;
    private readonly Button _clearArchive;
    private readonly Label _archiveHint;
    private readonly TextBox _inPath;
    private readonly TextBox _outPath;
    private readonly TextBox _processedPath;
    private readonly Label _paired;
    private readonly Label _counts;
    private readonly ListView _queue;
    private readonly ListView _recent;
    private readonly Button _releaseButton;
    private readonly CheckBox _relayEnabled;
    private readonly Label _relayStatus;
    private readonly Label _relayCode;
    private readonly PictureBox _relayQr;
    private readonly Label _relayLast;
    private readonly Button _relayCopyCode;
    private readonly Button _relayCopyQr;
    private readonly Button _relayCheckNow;
    private readonly Button _relayReissue;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ToolTip _toolTip = new();

    private QrForm? _qrWindow;
    private JournalForm? _journalWindow;
    private string? _qrUrl;
    private string? _relayQrPayload;
    private string _recentSignature = "";
    private string _queueSignature = "";
    private bool _updating;
    private bool _allowClose;
    private bool _networkBusy;
    private bool _relayBusy;

    public event Action? HiddenToTray;

    /// <summary>The user chose to leave the application (close dialog or the tray-minimize option is off).</summary>
    public event Action? ExitRequested;

    public MainForm(AppBootstrap app)
    {
        _app = app;
        Text = "ZnakScan Bridge";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 620);
        MinimumSize = new Size(900, 620);
        BackColor = Color.FromArgb(245, 247, 251);
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
        AutoScroll = false;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(12, 8, 12, 8),
            BackColor = Color.Transparent,
        };
        // An explicit 100% column keeps content inside the window at any DPI;
        // the implicit AutoSize column could grow wider than the form.
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Header
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Margin = new Padding(0),
            MinimumSize = new Size(0, 48),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var titlePanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0),
        };
        titlePanel.Controls.Add(new Label
        {
            Text = "ZnakScan Bridge",
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 14f, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 0),
        });
        titlePanel.Controls.Add(new Label
        {
            Text = "Задания из 1С/Excel → телефон → результаты. Локальная сеть или связь через интернет.",
            ForeColor = Color.FromArgb(100, 116, 139),
            AutoSize = true,
            Margin = new Padding(2, 0, 0, 0),
        });
        header.Controls.Add(titlePanel, 0, 0);

        _statusLabel = new Label
        {
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleRight,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(22, 101, 52),
            Text = "● Запуск…",
            Margin = new Padding(8, 0, 0, 0),
        };
        header.Controls.Add(_statusLabel, 1, 0);
        root.Controls.Add(header, 0, 0);

        // Update banner: "Доступно обновление 1.2.2 — установится при закрытии".
        _updateBanner = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.FromArgb(219, 234, 254),
            Margin = new Padding(0, 4, 0, 4),
            Padding = new Padding(10, 6, 8, 6),
            Visible = false,
        };
        _updateLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            MaximumSize = new Size(900, 0),
            ForeColor = Color.FromArgb(30, 64, 175),
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9f, FontStyle.Bold),
            Text = "",
        };
        _updateBanner.Controls.Add(_updateLabel);
        root.Controls.Add(_updateBanner, 0, 1);

        // Banner
        _banner = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.FromArgb(254, 243, 199),
            Margin = new Padding(0, 4, 0, 6),
            Padding = new Padding(10, 6, 8, 6),
            Visible = false,
        };
        var bannerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Margin = new Padding(0),
        };
        bannerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bannerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _bannerLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            MaximumSize = new Size(620, 0),
            ForeColor = Color.FromArgb(120, 53, 15),
            Text = "",
        };
        _networkButton = new Button
        {
            Text = "Разрешить сетевой доступ",
            AutoSize = true,
            Height = 30,
            Margin = new Padding(8, 2, 0, 2),
        };
        _networkButton.Click += OnNetworkClick;
        bannerLayout.Controls.Add(_bannerLabel, 0, 0);
        bannerLayout.Controls.Add(_networkButton, 1, 0);
        _banner.Controls.Add(bannerLayout);
        root.Controls.Add(_banner, 0, 2);

        var mainTabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        var connectionPage = new TabPage("Подключение по локальной сети") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        var relayPage = new TabPage("Связь через интернет") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        var queuePage = new TabPage("Очередь") { Padding = new Padding(8), BackColor = Color.White };
        var operationsPage = new TabPage("Операции") { Padding = new Padding(8), BackColor = Color.White };
        var settingsPage = new TabPage("Настройки") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        mainTabs.TabPages.Add(connectionPage);
        mainTabs.TabPages.Add(relayPage);
        mainTabs.TabPages.Add(queuePage);
        mainTabs.TabPages.Add(operationsPage);
        mainTabs.TabPages.Add(settingsPage);
        root.Controls.Add(mainTabs, 0, 3);

        // Pairing
        var pairGroup = new GroupBox
        {
            Text = "  Сопряжение телефона  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 0, 6),
            Padding = new Padding(8),
        };
        var pairLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
        };
        pairLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        pairLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _qr = new PictureBox
        {
            Size = new Size(232, 232),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(2, 6, 8, 2),
        };
        pairLayout.Controls.Add(_qr, 0, 0);

        var pairRight = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 268,
            MinimumSize = new Size(560, 0),
            Margin = new Padding(4, 6, 4, 2),
        };

        var pairInstructions = new Label
        {
            Text = "1. Подключите телефон к той же Wi-Fi сети — он найдёт компьютер автоматически.\n" +
                   "2. Введите код ниже или отсканируйте QR камерой.",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 6),
        };
        pairRight.Controls.Add(pairInstructions);

        _addresses = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 620,
            Height = 28,
            MinimumSize = new Size(300, 28),
            Margin = new Padding(0, 0, 0, 6),
        };
        _addresses.SelectedIndexChanged += (_, _) =>
        {
            if (!_updating)
                UpdateQr(force: true);
        };
        pairRight.Controls.Add(_addresses);

        var pairCodeRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 4),
        };
        pairCodeRow.Controls.Add(new Label
        {
            Text = "Код для телефона:",
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 12, 8, 0),
        });
        _pairCode = new Label
        {
            Text = "000 000",
            AutoSize = true,
            BackColor = Color.White,
            ForeColor = Color.Black,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font(FontFamily.GenericMonospace, 20f, FontStyle.Bold),
            Padding = new Padding(12, 2, 12, 2),
            MinimumSize = new Size(150, 40),
            Margin = new Padding(0, 2, 10, 0),
        };
        pairCodeRow.Controls.Add(_pairCode);
        _pairCode.Text = PairingCode.Display(_app.PairingCode.Current);
        pairRight.Controls.Add(pairCodeRow);

        var pairCodeHint = new Label
        {
            Text = "Введите этот код на телефоне",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 6),
        };
        pairRight.Controls.Add(pairCodeHint);

        var pairButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
        };
        _copyQr = new Button { Text = "Копировать QR", AutoSize = true };
        _copyQr.Click += (_, _) => CopyQrImage(_qrUrl);
        _toolTip.SetToolTip(_copyQr, "Копирует QR как картинку — вставьте в Word, Paint или мессенджер.");
        var copyCode = new Button { Text = "Скопировать код", AutoSize = true };
        copyCode.Click += (_, _) => CopyText(_app.PairingCode.Current);
        _toolTip.SetToolTip(copyCode, "Копирует 6-значный код для ввода на телефоне.");
        pairButtons.Controls.Add(_copyQr);
        pairButtons.Controls.Add(copyCode);
        pairRight.Controls.Add(pairButtons);

        _paired = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(0, 0, 0, 4),
        };
        pairRight.Controls.Add(_paired);

        var pairHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Код и QR нужны только для сопряжения. Дальше телефон работает по токену в заголовке запроса; " +
                   "данные не покидают локальную сеть.",
            Margin = new Padding(0, 2, 0, 0),
        };
        pairRight.Controls.Add(pairHint);

        var pairChildOrder = new Control[]
        {
            pairInstructions, _addresses, pairCodeRow, pairCodeHint, pairButtons, _paired, pairHint,
        };
        var layingOutPair = false;
        void LayoutPairRight()
        {
            if (layingOutPair || pairRight.ClientSize.Width <= 0)
                return;
            layingOutPair = true;
            try
            {
                var width = Math.Max(320, pairRight.ClientSize.Width - 8);
                var y = 0;
                foreach (var child in pairChildOrder)
                {
                    child.Left = 0;
                    child.Top = y;
                    if (child == _addresses)
                        child.Width = width;
                    y += child.Height + 8;
                }
                pairRight.Height = y + 6;
            }
            finally
            {
                layingOutPair = false;
            }
        }
        pairRight.SizeChanged += (_, _) => LayoutPairRight();
        foreach (var child in pairChildOrder)
            child.SizeChanged += (_, _) => LayoutPairRight();
        Shown += (_, _) => LayoutPairRight();

        pairLayout.Controls.Add(pairRight, 1, 0);
        pairGroup.Controls.Add(pairLayout);

        // Internet connection (relay)
        var relayGroup = new GroupBox
        {
            Text = "  Связь через интернет  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 0, 6),
            Padding = new Padding(8),
        };
        var relayLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
        };
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _relayQr = new PictureBox
        {
            Size = new Size(232, 232),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(2, 6, 8, 2),
        };
        relayLayout.Controls.Add(_relayQr, 0, 0);

        var relayRight = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 400,
            Margin = new Padding(4, 6, 4, 2),
        };

        _relayEnabled = new CheckBox
        {
            Text = "Включить связь через интернет",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        _relayEnabled.CheckedChanged += OnRelayEnabledChanged;
        relayRight.Controls.Add(_relayEnabled);

        _relayStatus = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 4),
            Text = "Связь через интернет выключена.",
        };
        relayRight.Controls.Add(_relayStatus);

        _relayCode = new Label
        {
            AutoSize = false,
            Width = 260,
            Height = 44,
            BackColor = Color.White,
            ForeColor = Color.Black,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font(FontFamily.GenericMonospace, 18f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6),
        };
        relayRight.Controls.Add(_relayCode);

        var relayButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 4),
        };
        _relayCopyQr = new Button { Text = "Копировать QR", AutoSize = true };
        _relayCopyQr.Click += (_, _) => CopyQrImage(_relayQrPayload);
        _toolTip.SetToolTip(_relayCopyQr, "Копирует QR как картинку — вставьте в Word, Paint или мессенджер.");
        _relayCopyCode = new Button { Text = "Скопировать код", AutoSize = true };
        _relayCopyCode.Click += (_, _) => CopyText((_app.Relay.Status.ShortCode ?? "").Replace("-", ""));
        _toolTip.SetToolTip(_relayCopyCode, "Копирует код из 8 символов.");
        _relayCheckNow = new Button { Text = "Проверить сейчас", AutoSize = true };
        _relayCheckNow.Click += OnCheckRelayNow;
        _toolTip.SetToolTip(_relayCheckNow,
            "Разбудить экономный режим и сразу проверить сообщения на сервере.");
        relayButtons.Controls.Add(_relayCopyQr);
        relayButtons.Controls.Add(_relayCopyCode);
        relayButtons.Controls.Add(_relayCheckNow);
        relayRight.Controls.Add(relayButtons);

        _relayLast = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 4),
            Text = "Передач ещё не было.",
        };
        relayRight.Controls.Add(_relayLast);

        var relayHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Файлы из In уходят на телефон автоматически, результаты сохраняются в Out. " +
                   "QR и код нужны только для сопряжения. Содержимое файлов не пишется в журнал.",
            Margin = new Padding(0, 2, 0, 0),
        };
        relayRight.Controls.Add(relayHint);

        // Destructive action, deliberately at the end of the page.
        var relayResetRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 10, 0, 0),
        };
        _relayReissue = new Button { Text = "Перевыпустить код", AutoSize = true };
        _relayReissue.Click += OnReissueCode;
        _toolTip.SetToolTip(_relayReissue,
            "Нужно, если телефон потерян или старый QR/код попал к посторонним. " +
            "После перевыпуска старые QR и код перестают работать.");
        relayResetRow.Controls.Add(_relayReissue);
        relayRight.Controls.Add(relayResetRow);

        var relayReissueHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Нужно, если телефон потерян или старый QR/код попал к посторонним. " +
                   "После перевыпуска старые QR и код перестают работать — подключите телефоны заново.",
            Margin = new Padding(0, 2, 0, 0),
        };
        relayRight.Controls.Add(relayReissueHint);

        var relayChildOrder = new Control[]
        {
            _relayEnabled, _relayStatus, _relayCode, relayButtons,
            _relayLast, relayHint, relayResetRow, relayReissueHint,
        };
        var layingOutRelay = false;
        void LayoutRelayRight()
        {
            if (layingOutRelay || relayRight.ClientSize.Width <= 0)
                return;
            layingOutRelay = true;
            try
            {
                var width = Math.Max(360, relayRight.ClientSize.Width - 8);
                var y = 0;
                foreach (var child in relayChildOrder)
                {
                    child.Left = 0;
                    child.Top = y;
                    if (child is Label { AutoSize: true } label)
                        label.MaximumSize = new Size(width, 0);
                    y += child.Height + 6;
                }
                relayRight.Height = y + 8;
            }
            finally
            {
                layingOutRelay = false;
            }
        }
        relayRight.SizeChanged += (_, _) => LayoutRelayRight();
        relayPage.Enter += (_, _) =>
        {
            LayoutRelayRight();
            if (IsHandleCreated)
                BeginInvoke(new Action(LayoutRelayRight));
        };
        relayPage.VisibleChanged += (_, _) =>
        {
            if (relayPage.Visible)
                LayoutRelayRight();
        };
        foreach (var child in relayChildOrder)
            child.SizeChanged += (_, _) => LayoutRelayRight();
        Shown += (_, _) => LayoutRelayRight();

        relayLayout.Controls.Add(relayRight, 1, 0);
        relayGroup.Controls.Add(relayLayout);
        relayPage.Controls.Add(relayGroup);

        // Folders
        var folderGroup = new GroupBox
        {
            Text = "  Папки  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var folderLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 5,
            Margin = new Padding(0),
        };
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var i = 0; i < 3; i++)
            folderLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        folderLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        folderLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _inPath = AddFolderRow(folderLayout, 0, "In:", "Входящие задания", () => _app.Config.Current.InDir, "In");
        _outPath = AddFolderRow(folderLayout, 1, "Out:", "Результаты", () => _app.Config.Current.OutDir, "Out");
        _processedPath = AddFolderRow(folderLayout, 2, "Processed:",
            "Архив обработанных заданий: они не выдаются телефонам повторно и остаются для истории.",
            () => _app.Config.Current.ProcessedDir, "Processed");

        _deleteAfterProcess = new CheckBox
        {
            Text = "Удалять задание после обработки (вместо перемещения в Processed)",
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 4, 0, 0),
        };
        _deleteAfterProcess.CheckedChanged += OnDeleteAfterProcessChanged;
        folderLayout.Controls.Add(_deleteAfterProcess, 0, 3);
        folderLayout.SetColumnSpan(_deleteAfterProcess, 3);

        var processedHint = new Label
        {
            Text = "Processed — архив обработанных заданий: они не выдаются повторно и остаются для истории. " +
                   "Срок хранения настраивается на вкладке «Настройки».",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 4, 0, 0),
        };
        folderLayout.Controls.Add(processedHint, 0, 4);
        folderLayout.SetColumnSpan(processedHint, 3);

        folderGroup.Controls.Add(folderLayout);

        // Pairing + folders are the everyday view; server internals live below.
        connectionPage.Controls.Add(folderGroup);
        connectionPage.Controls.Add(pairGroup);

        // Settings: only options that are not duplicated on the pairing pages.
        var settingsGroup = new GroupBox
        {
            Text = "  Общие  ",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var settings = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            WrapContents = true,
            Margin = new Padding(0),
            Padding = new Padding(2),
        };

        _autostart = new CheckBox
        {
            Text = "Автозапуск Windows",
            AutoSize = true,
            Margin = new Padding(0, 8, 18, 0),
        };
        _autostart.CheckedChanged += OnAutostartChanged;
        settings.Controls.Add(_autostart);

        _showOnStart = new CheckBox
        {
            Text = "Показывать окно при запуске",
            AutoSize = true,
            Margin = new Padding(0, 8, 18, 0),
        };
        _showOnStart.CheckedChanged += OnShowOnStartChanged;
        settings.Controls.Add(_showOnStart);
        settings.SetFlowBreak(_showOnStart, true);

        _minimizeToTray = new CheckBox
        {
            Text = "Сворачивать в трей при закрытии",
            AutoSize = true,
            Margin = new Padding(0, 8, 18, 0),
        };
        _minimizeToTray.CheckedChanged += OnMinimizeToTrayChanged;
        settings.Controls.Add(_minimizeToTray);
        settings.SetFlowBreak(_minimizeToTray, true);

        var settingsHint = new Label
        {
            Text = "QR и код сопряжения — на вкладках «Подключение по локальной сети» и «Связь через интернет». " +
                   "Адрес сервера, порт и ключи задаются автоматически.",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 12, 0, 0),
        };
        settings.Controls.Add(settingsHint);
        settings.SetFlowBreak(settingsHint, true);

        var archiveTitle = new Label
        {
            Text = "Архив обработанных (Processed)",
            AutoSize = true,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 16, 0, 2),
        };
        settings.Controls.Add(archiveTitle);
        settings.SetFlowBreak(archiveTitle, true);

        _archiveHint = new Label
        {
            Text = "Processed — архив: завершённые задания не выдаются повторно и остаются для истории. " +
                   "Файлы старше указанного срока удаляются автоматически, 0 — хранить всегда.",
            AutoSize = true,
            MaximumSize = new Size(700, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 0),
        };
        settings.Controls.Add(_archiveHint);
        settings.SetFlowBreak(_archiveHint, true);

        var retentionRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 6, 0, 4),
        };
        retentionRow.Controls.Add(new Label
        {
            Text = "Удалять файлы старше",
            AutoSize = true,
            Margin = new Padding(0, 8, 6, 0),
        });
        _retentionDays = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 3650,
            Width = 74,
            Margin = new Padding(0, 4, 6, 0),
        };
        _retentionDays.ValueChanged += OnRetentionChanged;
        retentionRow.Controls.Add(_retentionDays);
        retentionRow.Controls.Add(new Label
        {
            Text = "дней (0 — хранить всегда)",
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 0),
        });
        settings.Controls.Add(retentionRow);
        settings.SetFlowBreak(retentionRow, true);

        _clearArchive = new Button
        {
            Text = "Очистить архив",
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 0),
        };
        _clearArchive.Click += OnClearArchive;
        _toolTip.SetToolTip(_clearArchive,
            "Удаляет все файлы из Processed. Задания уже завершены, повторно они не выдаются.");
        settings.Controls.Add(_clearArchive);
        settings.SetFlowBreak(_clearArchive, true);

        var versionLabel = new Label
        {
            Text = $"Версия {AppInfo.Version}",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 16, 0, 0),
        };
        settings.Controls.Add(versionLabel);

        settingsGroup.Controls.Add(settings);
        settingsPage.Controls.Add(settingsGroup);

        // Queue tab
        var queueLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(0),
        };
        queueLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        queueLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        queueLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _counts = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(51, 65, 85),
            Text = "Ожидают: 0 · в работе: 0",
            Margin = new Padding(0, 0, 0, 6),
        };
        queueLayout.Controls.Add(_counts, 0, 0);

        _queue = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = false,
            HideSelection = false,
            MultiSelect = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Margin = new Padding(0),
        };
        _queue.Columns.Add("Файл", 300);
        _queue.Columns.Add("Статус", 120);
        _queue.Columns.Add("Взято", 300);
        _queue.Columns.Add("Размер", 90);
        _queue.SelectedIndexChanged += (_, _) => UpdateReleaseButton();
        _queue.Resize += (_, _) => LayoutListColumns();
        queueLayout.Controls.Add(_queue, 0, 1);

        var queueBottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
        };
        _releaseButton = new Button
        {
            Text = "Освободить",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(0, 4, 8, 0),
        };
        _releaseButton.Click += OnReleaseClick;
        queueBottom.Controls.Add(_releaseButton);
        queueBottom.Controls.Add(new Label
        {
            Text = "Снимает захват; пакет снова станет доступен телефонам.",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 8, 0, 0),
        });
        queueLayout.Controls.Add(queueBottom, 0, 2);
        queuePage.Controls.Add(queueLayout);

        // Operations tab
        var operationsLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
        };
        operationsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        operationsLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _recent = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = false,
            HideSelection = true,
            MultiSelect = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Margin = new Padding(0),
        };
        _recent.Columns.Add("Время", 72);
        _recent.Columns.Add("Событие", 150);
        _recent.Columns.Add("Детали", 560);
        _recent.Resize += (_, _) => LayoutListColumns();
        operationsLayout.Controls.Add(_recent, 0, 0);

        var operationsBottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0, 4, 0, 0),
        };
        var openLog = new Button { Text = "Журнал", AutoSize = true };
        openLog.Click += (_, _) => ShowJournalWindow();
        var refresh = new Button { Text = "Обновить", AutoSize = true };
        refresh.Click += (_, _) => RefreshUi();
        var processed = new Button { Text = "Открыть Processed", AutoSize = true };
        processed.Click += (_, _) => OpenFolder(_app.Config.Current.ProcessedDir);
        operationsBottom.Controls.Add(openLog);
        operationsBottom.Controls.Add(refresh);
        operationsBottom.Controls.Add(processed);
        operationsLayout.Controls.Add(operationsBottom, 0, 1);
        operationsPage.Controls.Add(operationsLayout);

        // Footer
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var note = new Label
        {
            Text = "Локальная сеть по умолчанию. Связь через интернет — только исходящие HTTPS.",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 8, 12, 0),
        };
        footer.Controls.Add(note);
        root.Controls.Add(footer, 0, 4);

        Controls.Add(root);

        LoadAddresses();
        ApplyConfig(_app.Config.Current);
        RefreshUi();

        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += (_, _) => RefreshUi();
        Shown += (_, _) =>
        {
            _app.Log.Info($"DPI: DeviceDpi={DeviceDpi}, mode={AutoScaleMode}, " +
                          $"design={AutoScaleDimensions}, current={CurrentAutoScaleDimensions}, " +
                          $"client={ClientSize}, font={Font.Name} {Font.SizeInPoints:0.#}pt");
            ApplyInitialTab(mainTabs);
            LayoutListColumns();
            _timer.Start();
            RefreshUi();
        };

        _app.Config.Changed += OnConfigChanged;
        _app.Server.StateChanged += OnServerStateChanged;
        _app.Relay.StatusChanged += OnRelayStatusChanged;
        _app.UpdateStateChanged += OnServerStateChanged;

        FormClosing += (_, e) =>
        {
            if (_allowClose)
                return;

            e.Cancel = true;

            // Unfinished work always needs an explicit choice, even when the window
            // normally minimizes to tray on close.
            if (_app.HasUnfinishedWork())
            {
                using var dialog = new CloseChoiceForm();
                dialog.ShowDialog(this);
                switch (dialog.Choice)
                {
                    case CloseChoice.Minimize:
                        HideToTray();
                        break;
                    case CloseChoice.Exit:
                        BeginInvoke(new Action(() => ExitRequested?.Invoke()));
                        break;
                    // Cancel: stay open, change nothing.
                }
                return;
            }

            if (_app.Config.Current.MinimizeToTrayOnClose)
            {
                HideToTray();
                return;
            }

            // Closing the window exits the app; the tray context owns the actual shutdown.
            BeginInvoke(new Action(() => ExitRequested?.Invoke()));
        };

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
                BeginInvoke(new Action(HideToTray));
            else
                LayoutListColumns();
        };
    }

    private TextBox AddFolderRow(TableLayoutPanel layout, int row, string label, string tooltip, Func<string> path, string which)
    {
        layout.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 0, 8, 0),
        }, 0, row);

        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            Margin = new Padding(0, 3, 6, 3),
            BackColor = Color.White,
        };
        _toolTip.SetToolTip(box, tooltip);
        layout.Controls.Add(box, 1, row);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var open = new Button { Text = "Открыть", AutoSize = true, MinimumSize = new Size(74, 27), Margin = new Padding(0, 2, 2, 0) };
        open.Click += (_, _) => OpenFolder(path());
        var change = new Button { Text = "Сменить…", AutoSize = true, MinimumSize = new Size(92, 27), Margin = new Padding(0, 2, 0, 0) };
        change.Click += (_, _) => ChangeFolder(which);
        buttons.Controls.Add(open);
        buttons.Controls.Add(change);
        layout.Controls.Add(buttons, 2, row);
        return box;
    }

    /// <summary>ZNAKSCAN_UI_TAB selects a page for screenshots and UI checks.</summary>
    private static void ApplyInitialTab(TabControl tabs)
    {
        var raw = Environment.GetEnvironmentVariable("ZNAKSCAN_UI_TAB")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw))
            return;

        var index = raw switch
        {
            "relay" or "internet" or "1" => 1,
            "queue" or "2" => 2,
            "operations" or "3" => 3,
            "settings" or "4" => 4,
            _ => 0,
        };
        if (index < tabs.TabPages.Count)
            tabs.SelectedIndex = index;
    }

    public void FocusNetworkButton()
    {
        if (_banner.Visible)
        {
            _networkButton.Focus();
            _banner.BackColor = Color.FromArgb(253, 230, 138);
        }
    }

    public void ShowQrWindow()
    {
        if (_qrWindow is { IsDisposed: false })
        {
            if (!_qrWindow.Visible)
                _qrWindow.Show(this);
            _qrWindow.Activate();
            return;
        }

        _qrWindow = new QrForm(_app) { Owner = this };
        _qrWindow.FormClosed += (_, _) => _qrWindow = null;
        _qrWindow.Show(this);
    }

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    private void HideToTray()
    {
        Hide();
        try { HiddenToTray?.Invoke(); } catch { /* tray subscriber */ }
    }

    public void ShowJournalWindow()
    {
        if (_journalWindow is { IsDisposed: false })
        {
            if (!_journalWindow.Visible)
                _journalWindow.Show(this);
            _journalWindow.Activate();
            return;
        }

        _journalWindow = new JournalForm(_app) { Owner = this };
        _journalWindow.FormClosed += (_, _) => _journalWindow = null;
        _journalWindow.Show(this);
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try
        {
            BeginInvoke(() => ApplyConfig(cfg));
        }
        catch { /* shutting down */ }
    }

    private void OnServerStateChanged()
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try
        {
            BeginInvoke(RefreshUi);
        }
        catch { /* shutting down */ }
    }

    private void OnRelayStatusChanged()
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try
        {
            BeginInvoke(RefreshRelayUi);
        }
        catch { /* shutting down */ }
    }

    private void ApplyConfig(AppConfig cfg)
    {
        _updating = true;
        try
        {
            if (_inPath.Text != cfg.InDir) _inPath.Text = cfg.InDir;
            if (_outPath.Text != cfg.OutDir) _outPath.Text = cfg.OutDir;
            if (_processedPath.Text != cfg.ProcessedDir) _processedPath.Text = cfg.ProcessedDir;
            if (_autostart.Checked != cfg.Autostart) _autostart.Checked = cfg.Autostart;
            if (_showOnStart.Checked != cfg.ShowWindowOnStart) _showOnStart.Checked = cfg.ShowWindowOnStart;
            if (_minimizeToTray.Checked != cfg.MinimizeToTrayOnClose) _minimizeToTray.Checked = cfg.MinimizeToTrayOnClose;
            if (_deleteAfterProcess.Checked != cfg.DeleteAfterProcess) _deleteAfterProcess.Checked = cfg.DeleteAfterProcess;
            if (_retentionDays.Value != cfg.ProcessedRetentionDays)
                _retentionDays.Value = Math.Clamp(cfg.ProcessedRetentionDays,
                    (int)_retentionDays.Minimum, (int)_retentionDays.Maximum);
            if (_relayEnabled.Checked != cfg.RelayEnabled) _relayEnabled.Checked = cfg.RelayEnabled;
        }
        finally
        {
            _updating = false;
        }

        UpdateQr();
        RefreshRelayUi();
    }

    private void LoadAddresses()
    {
        var cfg = _app.Config.Current;
        _updating = true;
        try
        {
            _addresses.Items.Clear();
            var lan = LanAddresses.GetLanAddresses();
            if (lan.Count == 0)
                _addresses.Items.Add(new AddressItem("127.0.0.1", "нет LAN-адреса"));
            else
                foreach (var a in lan)
                    _addresses.Items.Add(new AddressItem(a.Address, a.InterfaceName));

            var index = 0;
            if (!string.IsNullOrWhiteSpace(cfg.LastAddress))
            {
                for (var i = 0; i < _addresses.Items.Count; i++)
                {
                    if (_addresses.Items[i] is AddressItem item &&
                        string.Equals(item.Address, cfg.LastAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
            }
            _addresses.SelectedIndex = index;
        }
        finally
        {
            _updating = false;
        }
    }

    private void UpdateQr(bool force = false)
    {
        var cfg = _app.Config.Current;
        var host = (_addresses.SelectedItem as AddressItem)?.Address ?? LanAddresses.PrimaryHost();
        var url = LanAddresses.BuildPairUrl(host, cfg.Port, cfg.Token);
        if (!force && string.Equals(url, _qrUrl, StringComparison.Ordinal))
            return;

        _qrUrl = url;
        var old = _qr.Image;
        try
        {
            _qr.Image = QrImage.Create(url, 7);
        }
        catch
        {
            _qr.Image = null;
        }
        old?.Dispose();
    }

    private void RefreshUi()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        try
        {
            var cfg = _app.Config.Current;
            var running = _app.Server.IsRunning;
            var lan = _app.Server.LanMode;
            var relay = _app.Relay.Status;
            var relayActive = cfg.RelayEnabled &&
                              relay.State is RelayState.Starting or RelayState.WaitingPhone or RelayState.Connected;

            if (!running)
            {
                _statusLabel.Text = "● Сервер не запущен";
                _statusLabel.ForeColor = Color.FromArgb(185, 28, 28);
            }
            else if (relayActive)
            {
                _statusLabel.Text = relay.State == RelayState.Connected
                    ? "● Через интернет"
                    : "● Связь через интернет…";
                _statusLabel.ForeColor = relay.State == RelayState.Connected
                    ? Color.FromArgb(22, 101, 52)
                    : Color.FromArgb(180, 83, 9);
            }
            else if (lan)
            {
                _statusLabel.Text = "● Локально";
                _statusLabel.ForeColor = Color.FromArgb(22, 101, 52);
            }
            else
            {
                _statusLabel.Text = "● Только этот ПК";
                _statusLabel.ForeColor = Color.FromArgb(180, 83, 9);
            }

            _banner.Visible = !running || !lan;
            if (!running)
            {
                _bannerLabel.Text = "HTTP-сервер остановлен. " + (_app.Server.LastError ?? "Проверьте журнал.");
                _networkButton.Text = "Запустить сервер";
            }
            else if (!lan)
            {
                _bannerLabel.Text = "Нужен доступ по локальной сети — один раз, с правами администратора.";
                _networkButton.Text = "Разрешить сетевой доступ";
            }
            _networkButton.Enabled = !_networkBusy;

            var update = _app.Updates.State;
            _updateBanner.Visible = update.Status is UpdateStatus.Ready or UpdateStatus.Available or UpdateStatus.Downloading;
            if (_updateBanner.Visible)
            {
                _updateLabel.Text = update.Status switch
                {
                    UpdateStatus.Ready => $"Доступно обновление {update.Version} — установится при закрытии",
                    UpdateStatus.Downloading => $"Загружается обновление {update.Version}…",
                    _ => $"Доступно обновление {update.Version} — скачивание начнётся автоматически",
                };
            }

            if (_autostart.Checked != cfg.Autostart)
            {
                _updating = true;
                _autostart.Checked = cfg.Autostart;
                _updating = false;
            }

            if (_showOnStart.Checked != cfg.ShowWindowOnStart)
            {
                _updating = true;
                _showOnStart.Checked = cfg.ShowWindowOnStart;
                _updating = false;
            }

            if (_minimizeToTray.Checked != cfg.MinimizeToTrayOnClose)
            {
                _updating = true;
                _minimizeToTray.Checked = cfg.MinimizeToTrayOnClose;
                _updating = false;
            }

            if (_retentionDays.Value != cfg.ProcessedRetentionDays)
            {
                _updating = true;
                _retentionDays.Value = Math.Clamp(cfg.ProcessedRetentionDays,
                    (int)_retentionDays.Minimum, (int)_retentionDays.Maximum);
                _updating = false;
            }

            _retentionDays.Enabled = !cfg.DeleteAfterProcess;
            _archiveHint.Text = cfg.DeleteAfterProcess
                ? "Сейчас включено «удалять сразу после обработки» — Processed не используется, новые файлы в архив не попадают."
                : "Processed — архив: завершённые задания не выдаются повторно и остаются для истории. " +
                  "Файлы старше указанного срока удаляются автоматически, 0 — хранить всегда.";

            if (_deleteAfterProcess.Checked != cfg.DeleteAfterProcess)
            {
                _updating = true;
                _deleteAfterProcess.Checked = cfg.DeleteAfterProcess;
                _updating = false;
            }

            var tasks = _app.Tasks.GetTasks();
            var pending = tasks.Count(t => t.Status == PackageStatus.Pending && !t.ResultReceived);
            var claimed = tasks.Count(t => t.Status == PackageStatus.Claimed);
            var done = _app.Tasks.CountDoneToday();
            _counts.Text = $"Ожидают: {pending} · в работе: {claimed} · обработано сегодня: {done}";
            UpdateQueueList(tasks);

            _pairCode.Text = PairingCode.Display(_app.PairingCode.Current);

            if (cfg.PairedDevices.Count == 0)
            {
                _paired.Text = "Телефон ещё не сопряжён.";
                _paired.ForeColor = Color.FromArgb(100, 116, 139);
            }
            else
            {
                var last = cfg.PairedDevices.OrderByDescending(d => d.PairedAt).First();
                _paired.Text = $"Сопряжено: {cfg.PairedDevices.Count} · последнее: {last.Name} ({last.PairedAt.ToLocalTime():dd.MM HH:mm})";
                _paired.ForeColor = Color.FromArgb(22, 101, 52);
            }

            UpdateRecentList();
            UpdateQr();
            RefreshRelayUi();
        }
        catch (Exception ex)
        {
            _app.Log.Error("Ошибка обновления окна", ex);
        }
    }

    private void RefreshRelayUi()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        var cfg = _app.Config.Current;
        var status = _app.Relay.Status;

        _updating = true;
        try
        {
            if (_relayEnabled.Checked != cfg.RelayEnabled)
                _relayEnabled.Checked = cfg.RelayEnabled;
        }
        finally
        {
            _updating = false;
        }

        _relayStatus.Text = status.State switch
        {
            RelayState.Disabled => "Связь через интернет выключена. Локальная сеть работает как обычно.",
            RelayState.Starting => "Подключение к серверу…",
            RelayState.WaitingPhone => status.Sparse
                ? "Подключено. Ждёт телефон (экономный режим)."
                : "Подключено. Отсканируйте QR телефоном или введите код.",
            RelayState.Connected => status.Sparse
                ? "Подключено. Телефон на связи (экономный режим)."
                : "Подключено. Телефон на связи.",
            RelayState.Expired => "Сессия истекла — нажмите «Перевыпустить код».",
            _ => "Нет связи: " + status.Detail,
        };
        _relayStatus.ForeColor = status.State switch
        {
            RelayState.Connected => Color.FromArgb(22, 101, 52),
            RelayState.Error or RelayState.Expired => Color.FromArgb(185, 28, 28),
            RelayState.WaitingPhone or RelayState.Starting => Color.FromArgb(180, 83, 9),
            _ => Color.FromArgb(100, 116, 139),
        };

        var code = (status.ShortCode ?? "").Trim();
        _relayCode.Text = code.Length == 8 ? $"{code[..4]}-{code[4..]}" : "—";
        _relayCode.ForeColor = code.Length == 8 ? Color.Black : Color.FromArgb(148, 163, 184);
        _relayReissue.Enabled = !_relayBusy;
        _relayCheckNow.Enabled = !_relayBusy && cfg.RelayEnabled;
        _relayCopyCode.Enabled = !_relayBusy && code.Length == 8;
        _relayCopyQr.Enabled = !_relayBusy && !string.IsNullOrWhiteSpace(_relayQrPayload);

        if (status.LastTransferAt is { } at)
        {
            var direction = status.LastTransferDirection == "receive" ? "получено" : "отправлено";
            _relayLast.Text = $"Последняя передача: {direction} «{status.LastTransferName}» · " +
                              $"{at.ToLocalTime():dd.MM HH:mm}";
        }
        else
        {
            _relayLast.Text = "Передач ещё не было.";
        }

        var payload = _app.Relay.BuildQrPayload();
        if (!string.Equals(payload, _relayQrPayload, StringComparison.Ordinal))
        {
            _relayQrPayload = payload;
            var old = _relayQr.Image;
            try
            {
                _relayQr.Image = string.IsNullOrWhiteSpace(payload) ? null : QrImage.Create(payload, 7);
            }
            catch
            {
                _relayQr.Image = null;
            }
            old?.Dispose();
        }
    }

    private async void OnRelayEnabledChanged(object? sender, EventArgs e)
    {
        if (_updating || _relayBusy)
            return;

        _relayBusy = true;
        _relayEnabled.Enabled = false;
        try
        {
            await _app.Relay.SetEnabledAsync(_relayEnabled.Checked);
        }
        catch (Exception ex)
        {
            _app.Log.Warn($"Relay: включение не удалось — {ex.Message}");
            MessageBox.Show(this,
                "Не удалось включить связь через интернет:\n\n" + ex.Message +
                "\n\nПроверьте подключение к сети. Локальная сеть продолжает работать.",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayEnabled.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private void OnCheckRelayNow(object? sender, EventArgs e)
    {
        _app.Relay.Wake();
        _app.Operations.Add("relay.session", "ручная проверка сообщений");
        RefreshRelayUi();
    }

    private async void OnReissueCode(object? sender, EventArgs e)
    {
        if (_relayBusy)
            return;

        // Nothing is changed until the user confirms.
        var answer = MessageBox.Show(this,
            "Старый QR и код перестанут работать, телефоны нужно подключить заново.",
            "Перевыпустить код?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        _relayBusy = true;
        _relayReissue.Enabled = false;
        try
        {
            _app.Config.ResetPairing();
            _app.PairingCode.Rotate();
            if (_app.Config.Current.RelayEnabled)
                await _app.Relay.RegenerateSessionAsync();
            _app.Operations.Add("token", "код перевыпущен, сопряжение сброшено");
            _app.Log.Info("Код перевыпущен: новый токен, список устройств очищен.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось перевыпустить код:\n\n" + ex.Message,
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayReissue.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private void LayoutListColumns()
    {
        if (_queue is { Columns.Count: 4 })
        {
            var width = Math.Max(420, _queue.ClientSize.Width - 4);
            _queue.Columns[0].Width = (int)(width * 0.32);
            _queue.Columns[1].Width = (int)(width * 0.14);
            _queue.Columns[3].Width = (int)(width * 0.12);
            _queue.Columns[2].Width = Math.Max(150, width - _queue.Columns[0].Width -
                                                     _queue.Columns[1].Width - _queue.Columns[3].Width);
        }

        if (_recent is { Columns.Count: 3 })
        {
            var width = Math.Max(420, _recent.ClientSize.Width - 4);
            _recent.Columns[0].Width = (int)(width * 0.10);
            _recent.Columns[1].Width = (int)(width * 0.18);
            _recent.Columns[2].Width = Math.Max(200, width - _recent.Columns[0].Width -
                                                      _recent.Columns[1].Width);
        }
    }

    private void UpdateQueueList(IReadOnlyList<PackageView> tasks)
    {        var signature = tasks.Count == 0
            ? "0"
            : string.Join("|", tasks.Select(t =>
                $"{t.Id}:{t.Status}:{t.ClaimedBy}:{t.ClaimedByName}:{t.ClaimExpiresAt:O}:{t.ResultReceived}"));
        if (signature == _queueSignature)
        {
            UpdateReleaseButton();
            return;
        }

        var selectedId = _queue.SelectedItems.Count > 0 ? _queue.SelectedItems[0].Tag as string : null;
        _queueSignature = signature;

        _queue.BeginUpdate();
        try
        {
            _queue.Items.Clear();
            foreach (var task in tasks)
            {
                var item = new ListViewItem(task.File) { Tag = task.Id };
                item.SubItems.Add(UiText.StatusLabel(task));

                if (task.Status == PackageStatus.Claimed)
                {
                    var claim = UiText.DisplayClaimer(task);
                    if (task.ClaimExpiresAt is { } expires)
                        claim += $", до {expires.ToLocalTime():HH:mm}";
                    else if (task.ResultReceived)
                        claim += " · результат получен";
                    item.SubItems.Add(claim);
                    item.ForeColor = task.ResultReceived
                        ? Color.FromArgb(29, 78, 216)
                        : Color.FromArgb(180, 83, 9);
                }
                else
                {
                    item.SubItems.Add("—");
                }

                item.SubItems.Add($"{task.Size:N0} Б");
                item.ToolTipText = $"ID: {task.Id}";
                _queue.Items.Add(item);

                if (string.Equals(task.Id, selectedId, StringComparison.Ordinal))
                    item.Selected = true;
            }
        }
        finally
        {
            _queue.EndUpdate();
        }

        UpdateReleaseButton();
    }

    private PackageView? SelectedTask()
    {
        if (_queue.SelectedItems.Count == 0)
            return null;
        var id = _queue.SelectedItems[0].Tag as string;
        return id is null ? null : _app.Tasks.GetTaskView(id);
    }

    private void UpdateReleaseButton()
    {
        var task = SelectedTask();
        _releaseButton.Enabled = task is { Status: PackageStatus.Claimed, ResultReceived: false };
    }

    private void OnReleaseClick(object? sender, EventArgs e)
    {
        var task = SelectedTask();
        if (task is null || task.Status != PackageStatus.Claimed || task.ResultReceived)
            return;

        var answer = MessageBox.Show(this,
            $"Освободить задание «{task.File}»?\n\nЗахват будет снят, и пакет снова появится у телефонов.",
            "ZnakScan Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;

        var outcome = _app.Tasks.Release(task.Id);
        switch (outcome.Status)
        {
            case ReleaseStatus.Ok:
                _app.Operations.Add("task.release", task.File, "ПК", true, outcome.PreviousClaim ?? "ПК");
                break;

            case ReleaseStatus.AlreadyPending:
                MessageBox.Show(this, "Задание уже свободно.", "ZnakScan Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            case ReleaseStatus.ResultReceived:
                MessageBox.Show(this,
                    "По заданию уже получен результат. Освобождать его нельзя — завершите обработку (ack).",
                    "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            case ReleaseStatus.Done:
                MessageBox.Show(this, "Задание уже обработано.", "ZnakScan Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            default:
                MessageBox.Show(this, outcome.Message ?? "Не удалось освободить задание.",
                    "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
        }

        RefreshUi();
    }

    private void OnShowOnStartChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;
        _app.Config.Update(c => c.ShowWindowOnStart = _showOnStart.Checked);
    }

    private void OnMinimizeToTrayChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;
        _app.Config.Update(c => c.MinimizeToTrayOnClose = _minimizeToTray.Checked);
    }

    private void OnRetentionChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;
        _app.Config.Update(c => c.ProcessedRetentionDays = (int)_retentionDays.Value);
    }

    private void OnClearArchive(object? sender, EventArgs e)
    {
        var directory = _app.Config.Current.ProcessedDir;
        var files = ProcessedArchive.CountFiles(directory);
        if (files == 0)
        {
            MessageBox.Show(this, "Архив Processed уже пуст.", "ZnakScan Bridge",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Удалить все файлы из архива Processed ({files} шт.)?\n\n" +
            "Это необратимо: история обработанных заданий будет потеряна. Повторно задания не выдаются в любом случае.",
            "Очистить архив?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        var removed = ProcessedArchive.Clear(directory);
        _app.Operations.Add("archive", $"архив Processed очищен: {removed} файлов");
        _app.Log.Info($"Архив Processed очищен вручную: {removed} файлов.");
        RefreshUi();
        MessageBox.Show(this, $"Удалено файлов: {removed}.", "ZnakScan Bridge",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void UpdateRecentList()
    {
        var snapshot = _app.Operations.Snapshot(40);
        var signature = snapshot.Count == 0
            ? "0"
            : $"{snapshot.Count}:{snapshot[0].Time:O}:{snapshot[^1].Time:O}";
        if (signature == _recentSignature)
            return;

        _recentSignature = signature;
        _recent.BeginUpdate();
        try
        {
            _recent.Items.Clear();
            foreach (var op in snapshot)
            {
                var item = new ListViewItem(op.Time.ToLocalTime().ToString("HH:mm:ss"));
                item.SubItems.Add(UiText.KindLabel(op.Kind));
                var detail = op.Detail;
                if (!string.IsNullOrWhiteSpace(op.Ip) && op.Ip != "?")
                    detail += $" · {op.Ip}";
                item.SubItems.Add(detail);
                item.ForeColor = op.Ok ? Color.FromArgb(30, 41, 59) : Color.FromArgb(185, 28, 28);
                _recent.Items.Add(item);
            }
        }
        finally
        {
            _recent.EndUpdate();
        }
    }

    private async void OnNetworkClick(object? sender, EventArgs e)
    {
        if (_networkBusy)
            return;

        if (!_app.Server.IsRunning)
        {
            _app.Server.Start();
            _app.Operations.Add("network", "запуск сервера", ok: _app.Server.IsRunning);
            RefreshUi();
            return;
        }

        _networkBusy = true;
        _networkButton.Enabled = false;
        _networkButton.Text = "Ожидание подтверждения Windows…";
        try
        {
            var port = _app.Config.Current.Port;
            _app.Log.Info($"Запрошено разрешение сетевого доступа (порт {port}).");
            var result = await Task.Run(() => NetworkSetup.EnsureLanAccess(port));
            _app.Log.Info($"NetworkSetup завершён: Ok={result.Ok}.");
            if (result.Ok)
            {
                var restarted = _app.Server.Restart();
                _app.Operations.Add("network", $"доступ по LAN на порту {port}", ok: restarted && _app.Server.LanMode);
                _app.Log.Info($"Сетевой доступ разрешён (порт {port}); режим LAN={_app.Server.LanMode}.");
                if (!restarted || !_app.Server.LanMode)
                {
                    MessageBox.Show(this,
                        "Правила добавлены, но сервер не смог открыть порт для локальной сети. " +
                        "Проверьте, не занят ли порт, и посмотрите журнал.",
                        "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                _app.Operations.Add("network", "настройка отменена или не удалась", ok: false);
                MessageBox.Show(this, result.Message, "Настройка сети",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            _app.Log.Error("Ошибка при переключении в LAN-режим", ex);
            MessageBox.Show(this,
                "Не удалось переключить сервер в режим локальной сети:\n\n" + ex.Message +
                "\n\nПриложение продолжает работать; подробности в журнале.",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _networkBusy = false;
            RefreshUi();
        }
    }

    private void OnAutostartChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        try
        {
            Autostart.SetEnabled(_autostart.Checked);
            _app.Config.Update(c => c.Autostart = _autostart.Checked);
        }
        catch (Exception ex)
        {
            _updating = true;
            _autostart.Checked = !_autostart.Checked;
            _updating = false;
            MessageBox.Show(this, $"Не удалось изменить автозапуск: {ex.Message}",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnDeleteAfterProcessChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        if (_deleteAfterProcess.Checked)
        {
            var answer = MessageBox.Show(this,
                "Обработанные задания будут удаляться из папки In без возможности восстановления. " +
                "Продолжить?",
                "ZnakScan Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes)
            {
                _updating = true;
                _deleteAfterProcess.Checked = false;
                _updating = false;
                return;
            }
        }

        _app.Config.Update(c => c.DeleteAfterProcess = _deleteAfterProcess.Checked);
        RefreshUi();
    }

    private void ChangeFolder(string which)
    {
        var cfg = _app.Config.Current;
        var current = which switch
        {
            "Out" => cfg.OutDir,
            "Processed" => cfg.ProcessedDir,
            _ => cfg.InDir,
        };

        using var dialog = new FolderBrowserDialog
        {
            Description = $"Выберите папку {which}",
            SelectedPath = current,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        var selected = dialog.SelectedPath;
        _app.Config.Update(c =>
        {
            switch (which)
            {
                case "Out": c.OutDir = selected; break;
                case "Processed": c.ProcessedDir = selected; break;
                default: c.InDir = selected; break;
            }
        });
        _app.Operations.Add("network", $"папка {which}: {selected}");
        _app.Log.Info($"Папка {which} изменена на {selected}.");
        ApplyConfig(_app.Config.Current);
        RefreshUi();
    }

    private static void CopyText(string text)
    {
        try { Clipboard.SetText(text); } catch { /* clipboard busy */ }
    }

    private void CopyQrImage(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        Bitmap? image = null;
        try
        {
            image = QrImage.Create(payload, 10);
            if (QrClipboard.Copy(image))
                return;
        }
        catch (Exception ex)
        {
            _app.Log.Warn($"QR: не удалось подготовить картинку — {ex.Message}");
        }
        finally
        {
            image?.Dispose();
        }

        MessageBox.Show(this,
            "Не удалось скопировать QR в буфер обмена. Попробуйте ещё раз.",
            "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось открыть папку: {ex.Message}", "ZnakScan Bridge",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer?.Dispose();
            _toolTip.Dispose();
            try { _journalWindow?.Close(); } catch { /* ignore */ }
            _app.Config.Changed -= OnConfigChanged;
            _app.Server.StateChanged -= OnServerStateChanged;
            _app.Relay.StatusChanged -= OnRelayStatusChanged;
            _app.UpdateStateChanged -= OnServerStateChanged;
        }
        base.Dispose(disposing);
    }

    private sealed record AddressItem(string Address, string InterfaceName)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(InterfaceName)
            ? Address
            : $"{Address} · {InterfaceName}";
    }
}
