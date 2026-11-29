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
    private readonly Label _url;
    private readonly TextBox _token;
    private readonly CheckBox _showToken;
    private readonly CheckBox _autostart;
    private readonly CheckBox _showOnStart;
    private readonly CheckBox _deleteAfterProcess;
    private readonly NumericUpDown _port;
    private readonly TextBox _inPath;
    private readonly TextBox _outPath;
    private readonly TextBox _processedPath;
    private readonly Label _paired;
    private readonly Label _counts;
    private readonly ListView _queue;
    private readonly ListView _recent;
    private readonly Button _releaseButton;
    private readonly CheckBox _relayEnabled;
    private readonly TextBox _relayUrl;
    private readonly TextBox _relayBridgeKey;
    private readonly Panel _relayAdvanced;
    private readonly Label _relayStatus;
    private readonly Label _relayCode;
    private readonly PictureBox _relayQr;
    private readonly Label _relayLast;
    private readonly Button _relayApply;
    private readonly Button _relayNewCode;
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

    public MainForm(AppBootstrap app)
    {
        _app = app;
        Text = "ZnakScan Bridge";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1000, 820);
        MinimumSize = new Size(780, 540);
        BackColor = Color.FromArgb(245, 247, 251);
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
        AutoScroll = false;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(14, 10, 14, 10),
            BackColor = Color.Transparent,
        };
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
            MinimumSize = new Size(0, 52),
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
        var connectionPage = new TabPage("Подключение") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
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
            Margin = new Padding(0, 2, 0, 8),
            Padding = new Padding(10),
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
        pairLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 258));
        pairLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _qr = new PictureBox
        {
            Size = new Size(240, 240),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(2, 10, 8, 2),
        };
        pairLayout.Controls.Add(_qr, 0, 0);

        var pairRight = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 280,
            MinimumSize = new Size(600, 0),
            Margin = new Padding(4, 8, 4, 4),
        };

        var pairInstructions = new Label
        {
            Text = "1. Подключите телефон к той же Wi-Fi сети, что и компьютер.\n" +
                   "2. Отсканируйте QR камерой. Ссылка запомнит токен — повторять не нужно.",
            AutoSize = true,
            MaximumSize = new Size(620, 0),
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

        _url = new Label
        {
            AutoSize = false,
            Visible = false,
            Width = 620,
            Height = 40,
            MinimumSize = new Size(300, 40),
            BackColor = Color.White,
            ForeColor = Color.Black,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(4, 0, 4, 0),
            Font = new Font(FontFamily.GenericMonospace, 9f),
            Margin = new Padding(0, 0, 0, 6),
        };
        pairRight.Controls.Add(_url);

        var pairButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
        };
        var copyUrl = new Button { Text = "Скопировать код", AutoSize = true };
        copyUrl.Click += (_, _) => CopyText(_url.Text);
        var showQr = new Button { Text = "Показать QR", AutoSize = true };
        showQr.Click += (_, _) => ShowQrWindow();
        pairButtons.Controls.Add(copyUrl);
        pairButtons.Controls.Add(showQr);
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
            MaximumSize = new Size(620, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Токен нужен только для сопряжения. Дальше телефон работает по нему в заголовке запроса; " +
                   "данные не покидают локальную сеть.",
            Margin = new Padding(0, 2, 0, 0),
        };
        pairRight.Controls.Add(pairHint);

        var pairChildOrder = new Control[] { pairInstructions, _addresses, _url, pairButtons, _paired, pairHint };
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
                    if (!child.Visible)
                        continue;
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
            Margin = new Padding(0, 2, 0, 8),
            Padding = new Padding(10),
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
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 258));
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _relayQr = new PictureBox
        {
            Size = new Size(240, 240),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(2, 10, 8, 2),
        };
        relayLayout.Controls.Add(_relayQr, 0, 0);

        var relayRight = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 430,
            Margin = new Padding(4, 8, 4, 4),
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
            MaximumSize = new Size(640, 0),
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
        var relayCopyCode = new Button { Text = "Скопировать код", AutoSize = true };
        relayCopyCode.Click += (_, _) => CopyText((_app.Relay.Status.ShortCode ?? "").Replace("-", ""));
        var relayCopyQr = new Button { Text = "Копировать QR", AutoSize = true };
        relayCopyQr.Click += (_, _) => CopyText(_relayQrPayload ?? "");
        relayButtons.Controls.Add(relayCopyCode);
        relayButtons.Controls.Add(relayCopyQr);
        relayRight.Controls.Add(relayButtons);

        var relayNewRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
        };
        _relayNewCode = new Button { Text = "Новый код", AutoSize = true };
        _relayNewCode.Click += OnRelayNewCode;
        relayNewRow.Controls.Add(_relayNewCode);
        relayRight.Controls.Add(relayNewRow);

        _relayLast = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 4),
            Text = "Передач ещё не было.",
        };
        relayRight.Controls.Add(_relayLast);

        var relayHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Файлы из In уходят на телефон автоматически, результаты сохраняются в Out. " +
                   "QR и код нужны только для сопряжения. Содержимое файлов не пишется в журнал.",
            Margin = new Padding(0, 2, 0, 0),
        };
        relayRight.Controls.Add(relayHint);

        // Administrator-only relay settings, collapsed by default.
        var relayAdvancedToggle = new LinkLabel
        {
            Text = "▸ Дополнительно (сервер и ключ)",
            AutoSize = true,
            LinkColor = Color.FromArgb(37, 99, 235),
            ActiveLinkColor = Color.FromArgb(29, 78, 216),
            VisitedLinkColor = Color.FromArgb(37, 99, 235),
            LinkBehavior = LinkBehavior.HoverUnderline,
            Margin = new Padding(0, 4, 0, 2),
        };
        relayRight.Controls.Add(relayAdvancedToggle);

        _relayAdvanced = new Panel
        {
            Visible = false,
            AutoSize = false,
            Margin = new Padding(0, 0, 0, 4),
        };

        var relayUrlLabel = new Label
        {
            Text = "Адрес сервера:",
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 2),
        };
        _relayAdvanced.Controls.Add(relayUrlLabel);

        _relayUrl = new TextBox
        {
            Width = 560,
            Height = 28,
            MinimumSize = new Size(300, 28),
            Margin = new Padding(0, 0, 0, 6),
        };
        _relayAdvanced.Controls.Add(_relayUrl);

        var relayKeyLabel = new Label
        {
            Text = "Ключ установки (X-Bridge-Key, только если требует сервер):",
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            MaximumSize = new Size(640, 0),
            Margin = new Padding(0, 0, 0, 2),
        };
        _relayAdvanced.Controls.Add(relayKeyLabel);

        _relayBridgeKey = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 560,
            Height = 28,
            MinimumSize = new Size(300, 28),
            Font = new Font(FontFamily.GenericMonospace, 9f),
            Margin = new Padding(0, 0, 0, 6),
        };
        _relayAdvanced.Controls.Add(_relayBridgeKey);

        _relayApply = new Button
        {
            Text = "Применить",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
        };
        _relayApply.Click += OnRelayApply;
        _relayAdvanced.Controls.Add(_relayApply);

        var relayAdvancedChildren = new Control[]
        {
            relayUrlLabel, _relayUrl, relayKeyLabel, _relayBridgeKey, _relayApply,
        };

        var layingOutRelayAdvanced = false;
        void LayoutRelayAdvanced()
        {
            if (layingOutRelayAdvanced || _relayAdvanced.Width <= 0)
                return;
            layingOutRelayAdvanced = true;
            try
            {
                var width = Math.Max(300, _relayAdvanced.Width - 4);
                var y = 0;
                foreach (var child in relayAdvancedChildren)
                {
                    child.Left = 0;
                    child.Top = y;
                    if (child == _relayUrl || child == _relayBridgeKey)
                        child.Width = width;
                    else if (child is Label { AutoSize: true } label)
                        label.MaximumSize = new Size(width, 0);
                    y += child.Height + 6;
                }
                _relayAdvanced.Height = y + 2;
            }
            finally
            {
                layingOutRelayAdvanced = false;
            }
        }
        _relayAdvanced.SizeChanged += (_, _) => LayoutRelayAdvanced();

        relayRight.Controls.Add(_relayAdvanced);

        var relayChildOrder = new Control[]
        {
            _relayEnabled, _relayStatus, _relayCode, relayButtons, relayNewRow,
            _relayLast, relayHint, relayAdvancedToggle, _relayAdvanced,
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
                _relayAdvanced.Width = width;
                LayoutRelayAdvanced();
                var y = 0;
                foreach (var child in relayChildOrder)
                {
                    child.Left = 0;
                    child.Top = y;
                    if (!child.Visible)
                        continue;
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
        relayAdvancedToggle.LinkClicked += (_, _) =>
        {
            _relayAdvanced.Visible = !_relayAdvanced.Visible;
            relayAdvancedToggle.Text = _relayAdvanced.Visible
                ? "▾ Дополнительно (сервер и ключ)"
                : "▸ Дополнительно (сервер и ключ)";
            LayoutRelayRight();
        };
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
            RowCount = 4,
            Margin = new Padding(0),
        };
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        folderLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var i = 0; i < 3; i++)
            folderLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        folderLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _inPath = AddFolderRow(folderLayout, 0, "In:", "Входящие задания", () => _app.Config.Current.InDir, "In");
        _outPath = AddFolderRow(folderLayout, 1, "Out:", "Результаты", () => _app.Config.Current.OutDir, "Out");
        _processedPath = AddFolderRow(folderLayout, 2, "Processed:", "Обработанные", () => _app.Config.Current.ProcessedDir, "Processed");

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

        folderGroup.Controls.Add(folderLayout);

        // Pairing + folders are the everyday view; server internals live below.
        connectionPage.Controls.Add(folderGroup);
        connectionPage.Controls.Add(pairGroup);

        // Settings
        var settingsGroup = new GroupBox
        {
            Text = "  Сервер и токен  ",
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

        var settingsShowQr = new Button { Text = "Показать QR", AutoSize = true, Margin = new Padding(0, 3, 8, 0) };
        settingsShowQr.Click += (_, _) => ShowQrWindow();
        settings.Controls.Add(settingsShowQr);

        var settingsCopyCode = new Button { Text = "Скопировать код", AutoSize = true, Margin = new Padding(0, 3, 8, 0) };
        settingsCopyCode.Click += (_, _) => CopyText(_qrUrl ?? "");
        settings.Controls.Add(settingsCopyCode);
        settings.SetFlowBreak(settingsCopyCode, true);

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

        // Administrator-only fields: port and token, collapsed by default.
        var settingsAdvancedToggle = new LinkLabel
        {
            Text = "▸ Дополнительно (порт и токен)",
            AutoSize = true,
            LinkColor = Color.FromArgb(37, 99, 235),
            ActiveLinkColor = Color.FromArgb(29, 78, 216),
            VisitedLinkColor = Color.FromArgb(37, 99, 235),
            LinkBehavior = LinkBehavior.HoverUnderline,
            Margin = new Padding(0, 4, 0, 2),
        };
        var settingsAdvanced = new FlowLayoutPanel
        {
            Visible = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        settingsAdvancedToggle.LinkClicked += (_, _) =>
        {
            settingsAdvanced.Visible = !settingsAdvanced.Visible;
            settingsAdvancedToggle.Text = settingsAdvanced.Visible
                ? "▾ Дополнительно (порт и токен)"
                : "▸ Дополнительно (порт и токен)";
        };
        settings.Controls.Add(settingsAdvancedToggle);
        settings.SetFlowBreak(settingsAdvancedToggle, true);

        var portRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
        };
        portRow.Controls.Add(new Label { Text = "Порт:", AutoSize = true, Margin = new Padding(2, 8, 4, 0) });
        _port = new NumericUpDown
        {
            Minimum = 1024,
            Maximum = 65535,
            Width = 120,
            MinimumSize = new Size(110, 0),
            Margin = new Padding(0, 4, 8, 0),
        };
        portRow.Controls.Add(_port);
        var applyPort = new Button { Text = "Применить", AutoSize = true, Margin = new Padding(0, 3, 0, 0) };
        applyPort.Click += OnApplyPort;
        portRow.Controls.Add(applyPort);
        settingsAdvanced.Controls.Add(portRow);

        var tokenRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
        };
        tokenRow.Controls.Add(new Label { Text = "Токен:", AutoSize = true, Margin = new Padding(2, 8, 4, 0) });
        _token = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 300,
            MinimumSize = new Size(220, 0),
            Font = new Font(FontFamily.GenericMonospace, 9f),
            Margin = new Padding(0, 4, 4, 0),
        };
        tokenRow.Controls.Add(_token);

        _showToken = new CheckBox { Text = "Показать", AutoSize = true, Margin = new Padding(0, 8, 4, 0) };
        _showToken.CheckedChanged += (_, _) => _token.UseSystemPasswordChar = !_showToken.Checked;
        tokenRow.Controls.Add(_showToken);

        var copyToken = new Button { Text = "Копировать", AutoSize = true, Margin = new Padding(0, 3, 4, 0) };
        copyToken.Click += (_, _) => CopyText(_token.Text);
        tokenRow.Controls.Add(copyToken);

        var regen = new Button { Text = "Новый токен", AutoSize = true, Margin = new Padding(0, 3, 0, 0) };
        regen.Click += OnRegenerateToken;
        tokenRow.Controls.Add(regen);
        settingsAdvanced.Controls.Add(tokenRow);

        settings.Controls.Add(settingsAdvanced);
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
        var hide = new Button { Text = "Свернуть в трей", AutoSize = true };
        hide.Click += (_, _) => HideToTray();
        footer.Controls.Add(hide);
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
            HideToTray();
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
            if (_deleteAfterProcess.Checked != cfg.DeleteAfterProcess) _deleteAfterProcess.Checked = cfg.DeleteAfterProcess;
            if (_port.Value != cfg.Port) _port.Value = Math.Clamp(cfg.Port, (int)_port.Minimum, (int)_port.Maximum);
            if (_token.Text != cfg.Token) _token.Text = cfg.Token;
            if (_relayUrl.Text != cfg.RelayUrl) _relayUrl.Text = cfg.RelayUrl;
            if (_relayBridgeKey.Text != cfg.RelayBridgeKey) _relayBridgeKey.Text = cfg.RelayBridgeKey;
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
        _url.Text = url;
        _toolTip.SetToolTip(_url, url);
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

            _token.UseSystemPasswordChar = !_showToken.Checked;
            if (_port.Value != cfg.Port && !_port.Focused)
                _port.Value = Math.Clamp(cfg.Port, (int)_port.Minimum, (int)_port.Maximum);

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
            if (_relayUrl.Text != cfg.RelayUrl && !_relayUrl.Focused)
                _relayUrl.Text = cfg.RelayUrl;
            if (_relayBridgeKey.Text != cfg.RelayBridgeKey && !_relayBridgeKey.Focused)
                _relayBridgeKey.Text = cfg.RelayBridgeKey;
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
            RelayState.WaitingPhone => "Подключено. Отсканируйте QR телефоном или введите код.",
            RelayState.Connected => "Подключено. Телефон на связи.",
            RelayState.Expired => "Сессия истекла — нажмите «Новый код».",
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
        _relayNewCode.Enabled = !_relayBusy && cfg.RelayEnabled;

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
        _relayApply.Enabled = false;
        try
        {
            var url = _relayUrl.Text.Trim();
            var key = _relayBridgeKey.Text.Trim();
            if (url != _app.Config.Current.RelayUrl || key != _app.Config.Current.RelayBridgeKey)
                _app.Config.Update(c => { c.RelayUrl = url; c.RelayBridgeKey = key; });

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
            _relayApply.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private async void OnRelayApply(object? sender, EventArgs e)
    {
        if (_relayBusy)
            return;

        _relayBusy = true;
        _relayApply.Enabled = false;
        try
        {
            var url = _relayUrl.Text.Trim();
            var key = _relayBridgeKey.Text.Trim();
            var changed = url != _app.Config.Current.RelayUrl || key != _app.Config.Current.RelayBridgeKey;
            _app.Config.Update(c => { c.RelayUrl = url; c.RelayBridgeKey = key; });
            if (changed && _app.Config.Current.RelayEnabled)
                await _app.Relay.RegenerateSessionAsync();
            _app.Operations.Add("relay.session", "Адрес/ключ relay обновлены");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось применить настройки сервера:\n\n" + ex.Message,
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayApply.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private async void OnRelayNewCode(object? sender, EventArgs e)
    {
        if (_relayBusy)
            return;

        var answer = MessageBox.Show(this,
            "Создать новую сессию и новый код? Старый QR перестанет работать, телефон нужно сопрячь заново.",
            "ZnakScan Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;

        _relayBusy = true;
        _relayNewCode.Enabled = false;
        try
        {
            await _app.Relay.RegenerateSessionAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось создать новую сессию:\n\n" + ex.Message,
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayNewCode.Enabled = true;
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

    private void OnApplyPort(object? sender, EventArgs e)
    {
        var port = (int)_port.Value;
        if (port == _app.Config.Current.Port)
            return;

        _app.Config.Update(c => c.Port = port);
        var ok = _app.Server.Restart();
        _app.Operations.Add("network", $"порт изменён на {port}", ok: ok);
        _app.Log.Info($"Порт изменён на {port}; сервер={(ok ? "запущен" : "не запущен")}, LAN={_app.Server.LanMode}.");
        if (!ok)
        {
            MessageBox.Show(this,
                "Не удалось открыть новый порт. Возможно, он занят. Подробности в журнале.",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else if (!_app.Server.LanMode)
        {
            MessageBox.Show(this,
                "Порт изменён. Для нового порта нужно один раз заново разрешить сетевой доступ " +
                "(кнопка в жёлтой плашке).",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        RefreshUi();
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
    }

    private void OnRegenerateToken(object? sender, EventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Сгенерировать новый токен? Старые QR-ссылки перестанут работать, а телефон нужно будет сопрячь заново.",
            "ZnakScan Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;

        _app.Config.RegenerateToken();
        _app.Operations.Add("token", "токен перегенерирован");
        _app.Log.Info("Токен перегенерирован, список сопряжённых устройств очищен.");
        ApplyConfig(_app.Config.Current);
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
