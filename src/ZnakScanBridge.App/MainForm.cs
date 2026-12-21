using System.Diagnostics;
using System.Drawing;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal sealed class MainForm : DpiForm
{
    private readonly AppBootstrap _app;
    private readonly Label _statusLabel;
    private readonly Panel _banner;
    private readonly Label _bannerLabel;
    private readonly TabControl _mainTabs;
    private readonly TabPage _connectionPage;
    private readonly Panel _updateBanner;
    private readonly Label _updateLabel;
    private readonly LinkLabel _updateLink;
    private readonly Button _networkButton;
    private readonly PictureBox _qr;
    private readonly ComboBox _addresses;
    private readonly Button _copyQr;
    private readonly Label _pairCode;
    private readonly Label _pairHint;
    private readonly CheckBox _autostart;
    private readonly CheckBox _showOnStart;
    private readonly CheckBox _minimizeToTray;
    private readonly CheckBox _deleteAfterProcess;
    private readonly NumericUpDown _retentionDays;
    private readonly Button _clearArchive;
    private readonly CheckBox _sendTo;
    private readonly CheckBox _notifyMaster;
    private readonly CheckBox _notifyNewTasks;
    private readonly CheckBox _notifyResults;
    private readonly CheckBox _notifyPhone;
    private readonly CheckBox _notifyQueue;
    private readonly CheckBox _notifyUpdates;
    private readonly CheckBox _notifyErrors;
    private readonly CheckBox _notifyHints;
    private readonly Button _checkUpdates;
    private readonly Button _installService;
    private readonly Button _uninstallService;
    private readonly Label _archiveHint;
    private readonly TextBox _inPath;
    private readonly TextBox _outPath;
    private readonly TextBox _processedPath;
    private readonly Label _paired;
    private readonly ListView _devices;
    private readonly Button _revokeDevice;
    private readonly Button _revokeAll;
    private readonly Label _counts;
    private readonly ListView _queue;
    private readonly ListView _recent;
    private readonly Button _releaseButton;
    private readonly CheckBox _relayEnabled;
    private readonly CheckBox _lanDiscovery;
    private readonly Label _relayStatus;
    private readonly Label _relayCode;
    private readonly Label _relaySas;
    private readonly Label _relayLicense;
    private readonly Label _relayLookup;
    private readonly ListView _relayPhones;
    private readonly Button _relayAddPhone;
    private readonly Button _relayRemovePhone;
    private bool _relayPhonesUpdating;
    private string? _relaySelectedSid;
    private Action? _relayLayout;
    private bool _relayColumnsLayoutScheduled;
    private readonly QrOverlayPictureBox _relayQr;
    private readonly Label _relayLast;
    private readonly Button _relayCopyCode;
    private readonly Button _relayCopyQr;
    private readonly Button _relayCheckNow;
    private readonly Button _relayReissue;
    private readonly CheckBox _errorReports;
    private readonly TextBox _supportKey;
    private readonly Button _supportKeySave;
    private readonly Button _supportKeyDelete;
    private readonly Label _supportKeyState;
    private readonly Label _dataDirLabel;
    private readonly TabPage _settingsPage;
    private readonly GroupBox _scanKeyGroup;
    private readonly Label _scanAddress;
    private readonly TextBox _scanKey;
    private readonly Button _scanKeyToggle;
    private readonly Button _scanKeyCopy;
    private readonly Label _scanKeyCopied;
    private readonly Label _scanKeyState;
    private readonly Label _oneCSettingsPath;
    private readonly Button _oneCSettingsWrite;
    private readonly Label _oneCSettingsState;
    private readonly System.Windows.Forms.Timer _scanKeyHintTimer;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ToolTip _toolTip = new();

    private QrForm? _qrWindow;
    private JournalForm? _journalWindow;
    private string? _qrUrl;
    private string? _relayQrPayload;
    /// <summary>Payload of the picture currently shown; survives a used code so the QR stays visible.</summary>
    private string? _relayQrImagePayload;
    private string _recentSignature = "";
    private string _queueSignature = "";
    private bool _updating;
    private bool _allowClose;
    private bool _networkBusy;
    private bool _relayBusy;
    // X-Scan-Key is hidden by default; toggled only from the Settings page.
    private bool _scanKeyVisible;
    // True while the delete-after-processing confirmation is open: the 2 s timer
    // must not overwrite the checkbox (and its dependent controls) from config.
    private bool _deleteAfterProcessPrompting;

    public event Action? HiddenToTray;

    /// <summary>The user chose to leave the application (close dialog or the tray-minimize option is off).</summary>
    public event Action? ExitRequested;

    /// <summary>
    /// «Установить как службу…» / «Удалить службу…»: трей закрывается, порт
    /// освобождается, а TrayAppContext запускает elevated-помощник.
    /// </summary>
    public event Action<BridgeServiceAction>? ServiceRequested;

    public MainForm(AppBootstrap app)
    {
        _app = app;
        Text = AppInfo.Title;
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
            Text = AppInfo.Title,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 14f, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 0),
        });
        titlePanel.Controls.Add(new Label
        {
            Text = AppInfo.Tagline,
            ForeColor = Color.FromArgb(100, 116, 139),
            AutoSize = true,
            Margin = new Padding(2, 0, 0, 0),
        });
        titlePanel.Controls.Add(new Label
        {
            Text = $"Версия {AppInfo.Version}",
            ForeColor = Color.FromArgb(148, 163, 184),
            AutoSize = true,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 8.25f),
            Margin = new Padding(2, 1, 0, 0),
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

        // Update banner: text on the left, «Установить сейчас» on the right. The
        // link is shown only when the update is actually downloaded and verified.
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
        var updateLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Margin = new Padding(0),
        };
        updateLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        updateLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _updateLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            MaximumSize = new Size(760, 0),
            ForeColor = Color.FromArgb(30, 64, 175),
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9f, FontStyle.Bold),
            Text = "",
            Margin = new Padding(0, 2, 8, 0),
        };
        _updateLink = new LinkLabel
        {
            Text = "Установить сейчас",
            AutoSize = true,
            Visible = false,
            LinkColor = Color.FromArgb(29, 78, 216),
            ActiveLinkColor = Color.FromArgb(30, 64, 175),
            VisitedLinkColor = Color.FromArgb(29, 78, 216),
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9f, FontStyle.Bold),
            Margin = new Padding(0, 2, 0, 0),
        };
        _updateLink.LinkClicked += OnInstallUpdateNow;
        updateLayout.Controls.Add(_updateLabel, 0, 0);
        updateLayout.Controls.Add(_updateLink, 1, 0);
        _updateBanner.Controls.Add(updateLayout);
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
        // The banner belongs to the local (Wi-Fi) connection page only: relay does
        // not need inbound ports or administrator rights.

        var mainTabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        var connectionPage = new TabPage("Подключение по локальной сети") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        var relayPage = new TabPage("Связь через интернет") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        var queuePage = new TabPage("Очередь") { Padding = new Padding(8), BackColor = Color.White };
        var operationsPage = new TabPage("Операции") { Padding = new Padding(8), BackColor = Color.White };
        var settingsPage = new TabPage("Настройки") { AutoScroll = true, Padding = new Padding(8), BackColor = Color.White };
        _mainTabs = mainTabs;
        _connectionPage = connectionPage;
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
            // A wide window must not stretch the pairing block across the
            // whole screen: QR + text stay a readable column.
            MaximumSize = new Size(1180, 0),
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
            MaximumSize = new Size(880, 0),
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
        _pairHint = pairCodeHint;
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

        _devices = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            Height = 96,
            Width = 560,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Margin = new Padding(0, 0, 0, 4),
        };
        _devices.Columns.Add("Устройство", 220);
        _devices.Columns.Add("ID", 120);
        _devices.Columns.Add("Активность", 150);
        _devices.SelectedIndexChanged += (_, _) => UpdateRevokeState();
        _toolTip.SetToolTip(_devices,
            "Каждому телефону выдаётся отдельный токен. «Отозвать» отключает только выбранный телефон.");
        pairRight.Controls.Add(_devices);

        var deviceButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
        };
        _revokeDevice = new Button { Text = "Отозвать", AutoSize = true };
        _revokeDevice.Click += (_, _) => RevokeSelectedDevice();
        _toolTip.SetToolTip(_revokeDevice,
            "Отключает выбранный телефон: его токен перестаёт приниматься, остальные работают.");
        _revokeAll = new Button { Text = "Отозвать все", AutoSize = true };
        _revokeAll.Click += (_, _) => RevokeAllDevices();
        _toolTip.SetToolTip(_revokeAll,
            "Отключает все телефоны. Каждый телефон нужно сопрячь заново по QR.");
        deviceButtons.Controls.Add(_revokeDevice);
        deviceButtons.Controls.Add(_revokeAll);
        pairRight.Controls.Add(deviceButtons);

        var pairHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "QR одноразовый: действует 5 минут и меняется после каждого сопряжения — " +
                   "фото старого QR не подойдёт. Дальше телефон работает по своему токену в заголовке " +
                   "запроса; данные не покидают локальную сеть.",
            Margin = new Padding(0, 2, 0, 0),
        };
        pairRight.Controls.Add(pairHint);

        var pairChildOrder = new Control[]
        {
            pairInstructions, _addresses, pairCodeRow, pairCodeHint, pairButtons, _paired,
            _devices, deviceButtons, pairHint,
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
                    if (child == _addresses || child == _devices)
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
            // QR + phone details; on a 4K/wide window the right block stops
            // growing instead of stretching the list and buttons edge to edge.
            MaximumSize = new Size(1200, 0),
        };
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        relayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _relayQr = new QrOverlayPictureBox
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
            MaximumSize = new Size(900, 0),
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

        // One row per phone: each has its own code/QR, connection state and SAS.
        _relayPhones = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            ShowItemToolTips = true,
            Height = 116,
            Width = 420,
            Margin = new Padding(0, 0, 0, 6),
        };
        // Ширины ниже — только стартовые: LayoutRelayPhoneColumns() подгоняет
        // каждую колонку под фактический заголовок/содержимое и ширину списка,
        // чтобы имена, коды, статусы и трафик не обрезались по умолчанию.
        _relayPhones.Columns.Add("Устройство", 150);
        _relayPhones.Columns.Add("Код", 110);
        _relayPhones.Columns.Add("Статус", 150);
        _relayPhones.Columns.Add("Сверка", 75);
        _relayPhones.Columns.Add("Передача", 190);
        _relayPhones.Columns.Add("Трафик", 150);
        _relayPhones.SelectedIndexChanged += OnRelayPhoneSelected;
        _toolTip.SetToolTip(_relayPhones,
            "Телефоны интернет-режима. У каждого свой код, QR и код сверки. " +
            "Задание уходит только одному из них.");
        relayRight.Controls.Add(_relayPhones);

        var relayCodeCaption = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Код выбранного телефона:",
            Margin = new Padding(0, 0, 0, 2),
        };
        relayRight.Controls.Add(relayCodeCaption);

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

        _relaySas = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(22, 101, 52),
            Font = new Font(Font.FontFamily, Font.Size + 2.5f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6),
            Text = "",
            Visible = false,
        };
        _toolTip.SetToolTip(_relaySas,
            "Три символа должны совпасть с кодом на телефоне. " +
            "Появляются после подключения телефона.");
        relayRight.Controls.Add(_relaySas);

        // License status is pure information: neutral colour, never a warning.
        _relayLicense = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 6),
            Text = "Лицензия телефона: нет данных",
        };
        _toolTip.SetToolTip(_relayLicense,
            "Статус лицензии, который сообщает телефон. Только информация: " +
            "на обмен файлами и на подключение не влияет.");
        relayRight.Controls.Add(_relayLicense);

        // Queue «Информация о товаре»: evidence that a request actually arrived,
        // not just a status. Updated by the 2 s timer together with the licence.
        _relayLookup = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 6),
            Text = "Информация о товаре: запросов не было",
        };
        _toolTip.SetToolTip(_relayLookup,
            "Очередь запросов «Информация о товаре»: сколько ждёт ответа 1С, " +
            "сколько готово, не найдено или завершилось ошибкой. Только информация.");
        relayRight.Controls.Add(_relayLookup);

        // A fixed 3×2 grid: five buttons never clip at the right edge and
        // never turn into one very wide row. Empty last cell keeps the rows
        // even; the grid itself is capped like the rest of the relay block.
        // Position comes from LayoutRelayRight: Dock here would pin the grid
        // to the top of the panel and draw it over the checkbox/status rows.
        var relayButtons = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 2,
            AutoSize = false,
            // MaximumSize clamps the current height, so the height floor comes
            // from MinimumSize: the grid keeps both button rows visible.
            MaximumSize = new Size(880, 0),
            MinimumSize = new Size(0, 76),
            Margin = new Padding(0, 0, 0, 4),
        };
        for (var column = 0; column < 3; column++)
            relayButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3f));
        relayButtons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        relayButtons.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Button RelayButton(string text) => new()
        {
            Text = text,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 32,
            MinimumSize = new Size(120, 32),
            Margin = new Padding(0, 0, 6, 6),
        };
        _relayAddPhone = RelayButton("Добавить телефон");
        _relayAddPhone.Click += OnAddRelayPhone;
        _toolTip.SetToolTip(_relayAddPhone,
            "Создаёт ещё один код и QR для второго телефона. Каждый телефон получает свою сессию.");
        _relayCopyQr = RelayButton("Копировать QR");
        _relayCopyQr.Click += (_, _) =>
        {
            if (!_relayQr.Used)
                CopyQrImage(_relayQrPayload);
        };
        _toolTip.SetToolTip(_relayCopyQr, "Копирует QR как картинку — вставьте в Word, Paint или мессенджер.");
        _relayCopyCode = RelayButton("Скопировать код");
        _relayCopyCode.Click += (_, _) => CopyText(SelectedRelayCode());
        _toolTip.SetToolTip(_relayCopyCode, "Копирует код из 8 символов выбранного телефона.");
        _relayRemovePhone = RelayButton("Удалить телефон");
        _relayRemovePhone.Click += OnRemoveRelayPhone;
        _toolTip.SetToolTip(_relayRemovePhone,
            "Убирает телефон из интернет-режима. Неотправленные ему задания вернутся в общий список.");
        _relayCheckNow = RelayButton("Проверить сейчас");
        _relayCheckNow.Click += OnCheckRelayNow;
        _toolTip.SetToolTip(_relayCheckNow,
            "Разбудить экономный режим и сразу проверить сообщения на сервере.");
        relayButtons.Controls.Add(_relayAddPhone, 0, 0);
        relayButtons.Controls.Add(_relayCopyQr, 1, 0);
        relayButtons.Controls.Add(_relayCopyCode, 2, 0);
        relayButtons.Controls.Add(_relayRemovePhone, 0, 1);
        relayButtons.Controls.Add(_relayCheckNow, 1, 1);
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
            _relayEnabled, _relayStatus, _relayPhones, relayCodeCaption, _relayCode, _relaySas,
            _relayLicense, _relayLookup, relayButtons, _relayLast, relayHint, relayResetRow, relayReissueHint,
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
                // Two passes: MaximumSize re-wraps a label, and its new height
                // is only known after the first pass. Without the second pass
                // the last paragraph was cut by the panel edge.
                for (var pass = 0; pass < 2; pass++)
                {
                    var y = 0;
                    foreach (var child in relayChildOrder)
                    {
                        if (!child.Visible)
                            continue;
                        child.Left = 0;
                        child.Top = y;
                        if (child is Label { AutoSize: true } label)
                            label.MaximumSize = new Size(width, 0);
                        else if (child is ListView list)
                        {
                            list.Width = width;
                            if (ReferenceEquals(list, _relayPhones))
                                ScheduleRelayPhoneColumnsLayout();
                        }
                        else if (child == relayButtons)
                        {
                            relayButtons.Width = width;
                            relayButtons.PerformLayout();
                        }
                        y += child.Height + 6;
                    }
                    relayRight.Height = y + 8;
                }
            }
            finally
            {
                layingOutRelay = false;
            }
        }
        relayRight.SizeChanged += (_, _) => LayoutRelayRight();
        _relayLayout = LayoutRelayRight;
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

        // Folders live on the Settings tab: they are configured once, not everyday.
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
                   "Срок хранения настраивается ниже, в разделе «Общие».",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 4, 0, 0),
        };
        folderLayout.Controls.Add(processedHint, 0, 4);
        folderLayout.SetColumnSpan(processedHint, 3);

        folderGroup.Controls.Add(folderLayout);

        // Pairing is the everyday view; folders moved to "Настройки".
        _lanDiscovery = new CheckBox
        {
            Text = "Обнаружение в локальной сети (UDP 8738)",
            AutoSize = true,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 6, 0, 2),
        };
        _lanDiscovery.CheckedChanged += OnLanDiscoveryChanged;
        _toolTip.SetToolTip(_lanDiscovery,
            "Телефон находит компьютер по Wi-Fi автоматически. " +
            "Если выключить, поиск по сети отключается; HTTP-сервер и связь через интернет работают как обычно.");
        connectionPage.Controls.Add(_lanDiscovery);

        connectionPage.Controls.Add(pairGroup);
        // Added last so Dock.Top puts it above the pairing block, only on this page.
        connectionPage.Controls.Add(_banner);

        // Settings: only options that are not duplicated on the pairing pages.
        var settingsGroup = new GroupBox
        {
            Text = "  Общие  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var settings = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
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

        var instructionsLink = new LinkLabel
        {
            Text = "Инструкции на сайте",
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 0),
            LinkColor = Color.FromArgb(31, 122, 77),
        };
        instructionsLink.LinkClicked += (_, _) => OpenUrl(AppInfo.InstructionsUrl);
        settings.Controls.Add(instructionsLink);
        settings.SetFlowBreak(instructionsLink, true);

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

        _clearArchive = UiIcons.TextButton("Очистить", UiIcon.Broom, minimumHeight: 26);
        _clearArchive.Margin = new Padding(12, 0, 0, 0);
        _clearArchive.Click += OnClearArchive;
        _toolTip.SetToolTip(_clearArchive,
            "Удаляет все файлы из Processed. Задания уже завершены, повторно они не выдаются.");
        retentionRow.Controls.Add(_clearArchive);

        settings.Controls.Add(retentionRow);
        settings.SetFlowBreak(retentionRow, true);

        var serviceTitle = new Label
        {
            Text = "Сервис",
            AutoSize = true,
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 16, 0, 2),
        };
        settings.Controls.Add(serviceTitle);
        settings.SetFlowBreak(serviceTitle, true);

        _sendTo = new CheckBox
        {
            Text = "«Отправить» в Проводнике (CSV/JSON → ZnakScan)",
            AutoSize = true,
            Checked = SendToIntegration.PointsTo(Environment.ProcessPath ?? Application.ExecutablePath),
            Margin = new Padding(0, 4, 0, 4),
        };
        _sendTo.CheckedChanged += OnSendToChanged;
        _toolTip.SetToolTip(_sendTo,
            "Правый клик по CSV/JSON в Проводнике → «Отправить» → ZnakScan.");
        settings.Controls.Add(_sendTo);
        settings.SetFlowBreak(_sendTo, true);

        var serviceRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 0),
            MaximumSize = new Size(880, 0),
        };
        _checkUpdates = UiIcons.TextButton("Проверить обновления", UiIcon.Refresh);
        _checkUpdates.Click += OnCheckUpdatesClick;
        _toolTip.SetToolTip(_checkUpdates, "Проверяет новую версию программы; скачанная установится автоматически, когда не идёт обмен (или при закрытии).");
        serviceRow.Controls.Add(_checkUpdates);

        var report = UiIcons.TextButton("Отчёт об ошибке…", UiIcon.Warning);
        _toolTip.SetToolTip(report, "Собирает журналы и конфиг в zip и предлагает отправить их в поддержку.");
        report.Click += (_, _) => SupportReport.Send(_app, this);
        serviceRow.Controls.Add(report);

        // Служба Windows для серверов: запускается до входа в Windows, без окна
        // и трея. UAC неизбежен, поэтому помощник — отдельный запуск.
        _installService = UiIcons.TextButton("Установить как службу…", UiIcon.InstallService);
        _installService.Click += OnInstallServiceClick;
        _toolTip.SetToolTip(_installService,
            "Служба Windows от LocalSystem: запускается до входа в Windows, без окна и трея. " +
            "Нужны права администратора (UAC). У службы своя папка данных и новый код сопряжения.");
        serviceRow.Controls.Add(_installService);

        _uninstallService = UiIcons.TextButton("Удалить службу…", UiIcon.UninstallService);
        _uninstallService.Click += OnUninstallServiceClick;
        _toolTip.SetToolTip(_uninstallService,
            "Останавливает и удаляет службу Windows. Можно сохранить или удалить папку данных службы.");
        serviceRow.Controls.Add(_uninstallService);

        settings.Controls.Add(serviceRow);
        settings.SetFlowBreak(serviceRow, true);
        settings.SizeChanged += (_, _) =>
            serviceRow.MaximumSize = new Size(Math.Max(320, settings.ClientSize.Width - 8), 0);

        settingsGroup.Controls.Add(settings);

        // Tray balloons: only popups are switched off, the journal and counters stay.
        var notificationsGroup = new GroupBox
        {
            Text = "  Уведомления  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var notifyLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 4,
            Margin = new Padding(0),
            Padding = new Padding(2),
        };
        // Fixed 4+3 grid: wrapped FlowLayoutPanels report the wrong height at
        // some DPI/width combinations and the second row gets clipped.
        for (var i = 0; i < 4; i++)
        {
            notifyLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            notifyLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        _notifyMaster = new CheckBox
        {
            Text = "Показывать всплывающие уведомления",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 0, 2),
        };
        _notifyMaster.CheckedChanged += OnNotificationChanged;
        _toolTip.SetToolTip(_notifyMaster,
            "Общий выключатель всплывающих окон в трее. Журнал «Операции» и счётчики работают всегда.");
        notifyLayout.Controls.Add(_notifyMaster, 0, 0);
        notifyLayout.SetColumnSpan(_notifyMaster, 4);

        var notifyHint = new Label
        {
            Text = "Отключайте только мешающие типы: журнал «Операции» и счётчики в трее ведутся независимо от этих настроек.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 4),
        };
        notifyLayout.Controls.Add(notifyHint, 0, 1);
        notifyLayout.SetColumnSpan(notifyHint, 4);

        _notifyNewTasks = AddNotificationCheck(notifyLayout, 0, 2, "Новые задания",
            "Новое задание или файл в In, пачка заданий с телефона.");
        _notifyResults = AddNotificationCheck(notifyLayout, 1, 2, "Результаты и файлы",
            "«Файл сохранён», «Файл с телефона», «Результат из интернета».");
        _notifyPhone = AddNotificationCheck(notifyLayout, 2, 2, "Подключение телефона",
            "«Телефон подключён», потеря и восстановление связи.");
        _notifyQueue = AddNotificationCheck(notifyLayout, 3, 2, "Очередь",
            "«Задание освобождено» — захват снят и пакет снова доступен.");
        _notifyUpdates = AddNotificationCheck(notifyLayout, 0, 3, "Обновления",
            "«Доступно обновление…» — новая версия установится автоматически, когда не идёт обмен (или при закрытии).");
        _notifyErrors = AddNotificationCheck(notifyLayout, 1, 3, "Ошибки и сбои",
            "Сбой прошлого запуска, ошибки интернет-режима и сервера.");
        _notifyHints = AddNotificationCheck(notifyLayout, 2, 3, "Системные подсказки",
            "«Окно скрыто в область уведомлений…» и прочие подсказки.");

        notificationsGroup.Controls.Add(notifyLayout);

        var errorsGroup = new GroupBox
        {
            Text = "  Отчёты об ошибках  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var errorsLayout = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0),
        };
        _errorReports = new CheckBox
        {
            Text = "Отправлять отчёты об ошибках",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        _errorReports.CheckedChanged += OnErrorReportsChanged;
        errorsLayout.Controls.Add(_errorReports);

        var supportKeyRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            MaximumSize = new Size(820, 0),
            Margin = new Padding(0, 2, 0, 2),
        };
        supportKeyRow.Controls.Add(new Label
        {
            Text = "Ключ отправки:",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 6, 8, 0),
        });
        _supportKey = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 240,
            MaxLength = 512,
            AccessibleName = "Ключ отправки отчётов",
            Margin = new Padding(0, 3, 6, 0),
        };
        _toolTip.SetToolTip(_supportKey,
            "Ключ X-Support-Key для кнопки «Отправить разработчику». " +
            "После сохранения не показывается и в журнал не пишется.");
        supportKeyRow.Controls.Add(_supportKey);

        _supportKeySave = new Button
        {
            Text = "Сохранить ключ",
            AutoSize = true,
            Margin = new Padding(0, 2, 6, 0),
        };
        _supportKeySave.Click += OnSaveSupportKey;
        _toolTip.SetToolTip(_supportKeySave,
            "Сохранить ключ в config.json (DPAPI) и очистить поле.");
        supportKeyRow.Controls.Add(_supportKeySave);

        _supportKeyDelete = new Button
        {
            Text = "Удалить ключ",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(0, 2, 6, 0),
        };
        _supportKeyDelete.Click += OnDeleteSupportKey;
        _toolTip.SetToolTip(_supportKeyDelete,
            "Удалить сохранённый ключ. Без ключа кнопка отправки станет недоступна.");
        supportKeyRow.Controls.Add(_supportKeyDelete);

        _supportKeyState = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(0, 6, 0, 0),
            Visible = false,
        };
        supportKeyRow.Controls.Add(_supportKeyState);
        errorsLayout.Controls.Add(supportKeyRow);

        errorsLayout.Controls.Add(new Label
        {
            Text = "Ключ нужен только для кнопки «Отправить разработчику». " +
                   "Хранится зашифрованным, в журнал не пишется; без ключа отправка недоступна.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 0, 0, 4),
        });

        errorsLayout.Controls.Add(new Label
        {
            Text = "Отправляются только версия, ОС, текст и стек ошибки. " +
                   "Никакие другие данные не передаются.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0),
        });
        errorsGroup.Controls.Add(errorsLayout);

        // «Внешние программы: очередь сканов»: address and X-Scan-Key for any
        // external integration. The key is read-only, hidden by default and
        // never written to the journal.
        var scanGroup = new GroupBox
        {
            Text = "  Внешние программы: очередь сканов  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var scanLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 7,
            Margin = new Padding(0),
        };
        scanLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 7; i++)
            scanLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _scanAddress = new Label
        {
            Text = "Адрес API: " + ScanKeyUi.Address(_app.Config.Current.Port),
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 0, 0, 4),
        };
        scanLayout.Controls.Add(_scanAddress, 0, 0);

        // Caption — stretching field — eye — copy. The icon buttons follow the
        // field height, so the row looks like one control instead of four blocks.
        var scanKeyRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0),
        };
        scanKeyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scanKeyRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scanKeyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scanKeyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scanKeyRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        scanKeyRow.Controls.Add(new Label
        {
            Text = "Ключ X-Scan-Key:",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 0, 8, 0),
        }, 0, 0);

        _scanKey = new TextBox
        {
            ReadOnly = true,
            UseSystemPasswordChar = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 4, 0),
        };
        _toolTip.SetToolTip(_scanKey, "Ключ для заголовка X-Scan-Key. По умолчанию скрыт.");
        scanKeyRow.Controls.Add(_scanKey, 1, 0);

        _scanKeyToggle = UiIcons.IconButton(UiIcon.Eye, "Показать ключ", 1);
        _scanKeyToggle.MinimumSize = Size.Empty;
        _scanKeyToggle.Size = new Size(1, 1);
        _scanKeyToggle.Margin = new Padding(2, 0, 2, 0);
        _scanKeyToggle.Click += (_, _) => SetScanKeyVisible(!_scanKeyVisible);
        _toolTip.SetToolTip(_scanKeyToggle,
            "Показать ключ на экране. В журнал, отчёты и заголовок окна ключ не попадает.");
        scanKeyRow.Controls.Add(_scanKeyToggle, 2, 0);

        _scanKeyCopy = UiIcons.IconButton(UiIcon.Copy, "Копировать ключ", 1);
        _scanKeyCopy.MinimumSize = Size.Empty;
        _scanKeyCopy.Size = new Size(1, 1);
        _scanKeyCopy.Margin = new Padding(2, 0, 0, 0);
        _scanKeyCopy.Click += OnCopyScanKey;
        _toolTip.SetToolTip(_scanKeyCopy,
            "Скопировать ключ в буфер обмена для внешней программы.");
        scanKeyRow.Controls.Add(_scanKeyCopy, 3, 0);

        void FitKeyButtons()
        {
            var height = _scanKey.Height > 0 ? _scanKey.Height : _scanKey.PreferredHeight;
            if (height <= 0)
                return;
            foreach (var button in new[] { _scanKeyToggle, _scanKeyCopy })
            {
                button.MinimumSize = Size.Empty;
                if (button.Width != height)
                    button.Width = height;
                if (button.Height != height)
                    button.Height = height;
            }
        }

        _scanKey.SizeChanged += (_, _) => FitKeyButtons();
        scanKeyRow.Layout += (_, _) => FitKeyButtons();
        scanLayout.Controls.Add(scanKeyRow, 0, 1);

        _scanKeyCopied = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(0, 2, 0, 0),
            Visible = false,
        };
        scanLayout.Controls.Add(_scanKeyCopied, 0, 2);

        _scanKeyState = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 2, 0, 2),
            Visible = false,
        };
        scanLayout.Controls.Add(_scanKeyState, 0, 3);

        _oneCSettingsPath = new Label
        {
            Text = "Файл настроек: " + _app.OneCSettingsPath,
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, 4, 0, 2),
        };
        _toolTip.SetToolTip(_oneCSettingsPath,
            "Bridge сам обновляет этот файл при запуске и при смене порта или ключа. " +
            "Права на папку настраивает администратор; ключ на диске открытым текстом.");
        scanLayout.Controls.Add(_oneCSettingsPath, 0, 4);

        var oneCRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 2),
        };
        _oneCSettingsWrite = new Button
        {
            Text = "Записать файл настроек",
            AutoSize = true,
            Margin = new Padding(0, 2, 8, 0),
        };
        _oneCSettingsWrite.Click += (_, _) => OnWriteOneCSettings();
        _toolTip.SetToolTip(_oneCSettingsWrite,
            "Записать адрес и ключ в файл настроек сейчас. Обычно это происходит автоматически.");
        oneCRow.Controls.Add(_oneCSettingsWrite);

        _oneCSettingsState = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(0, 6, 0, 0),
            Visible = false,
        };
        oneCRow.Controls.Add(_oneCSettingsState);
        scanLayout.Controls.Add(oneCRow, 0, 5);

        scanLayout.Controls.Add(new Label
        {
            Text = "Скопируйте адрес и ключ во внешнюю программу — она работает " +
                   "с локальным API Bridge. Ключ не показывается в журнале.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 4, 0, 0),
        }, 0, 6);
        scanGroup.Controls.Add(scanLayout);
        _scanKeyGroup = scanGroup;

        var dataGroup = new GroupBox
        {
            Text = "  Папка данных  ",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(8),
        };
        var dataLayout = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var dataAdvice = DataFolderAdvice(_app.DataLocation);
        _dataDirLabel = new Label
        {
            Text = $"Папка данных: {_app.DataLocation.DataDir}" +
                   (string.IsNullOrWhiteSpace(_app.DataLocation.Warning)
                       ? ""
                       : "\n" + _app.DataLocation.Warning) +
                   (dataAdvice is null ? "" : "\n" + dataAdvice),
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = string.IsNullOrWhiteSpace(_app.DataLocation.Warning) && dataAdvice is null
                ? Color.FromArgb(51, 65, 85)
                : Color.FromArgb(180, 83, 9),
            Margin = new Padding(0, 0, 0, 4),
        };
        dataLayout.Controls.Add(_dataDirLabel);
        var dataButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0),
        };
        var openDataDir = new Button { Text = "Открыть папку", AutoSize = true };
        openDataDir.Click += OnOpenDataDir;
        dataButtons.Controls.Add(openDataDir);
        if (_app.DataLocation.Mode == DataDirectoryMode.AppData)
        {
            var makePortable = new Button { Text = "Сделать переносимым…", AutoSize = true };
            makePortable.Click += OnMakePortable;
            _toolTip.SetToolTip(makePortable,
                "Скопирует настройки, состояние и журналы в выбранную папку, перенесёт (или скопирует) " +
                "файлы из In/Out/Processed в <папка>\\In, <папка>\\Out и <папка>\\Processed, " +
                "перенастроит config.json на новые папки и перезапустит Bridge с --data-dir. " +
                "Файлы в папке базы 1С только копируются, оригиналы остаются. Секреты привязаны " +
                "к учётной записи Windows (DPAPI) и на другом компьютере потребуют повторного сопряжения.");
            dataButtons.Controls.Add(makePortable);
        }
        dataLayout.Controls.Add(new Label
        {
            Text = "В этой папке лежат config.json, state.json, relay-state.json, error-queue.json и logs. " +
                   "Путь к config.json фиксирован для внешних программ. Portable-режим: положите config.json рядом с exe.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0, 4, 0, 0),
        });
        dataLayout.Controls.Add(dataButtons);
        dataGroup.Controls.Add(dataLayout);

        var settingsLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6,
            Margin = new Padding(0),
            // One readable column; a maximised 4K window must not stretch every
            // group box and field across the whole screen.
            MaximumSize = new Size(920, 0),
        };
        settingsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 6; i++)
            settingsLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        settingsLayout.Controls.Add(folderGroup, 0, 0);
        settingsLayout.Controls.Add(settingsGroup, 0, 1);
        settingsLayout.Controls.Add(notificationsGroup, 0, 2);
        settingsLayout.Controls.Add(scanGroup, 0, 3);
        settingsLayout.Controls.Add(dataGroup, 0, 4);
        settingsLayout.Controls.Add(errorsGroup, 0, 5);
        settingsPage.Controls.Add(settingsLayout);
        _settingsPage = settingsPage;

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
        _recent.Columns.Add("Дата и время", 132);
        _recent.Columns.Add("Событие", 150);
        _recent.Columns.Add("Детали", 560);
        _recent.Resize += (_, _) => LayoutListColumns();
        operationsLayout.Controls.Add(_recent, 0, 0);

        var operationsBottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 4, 0, 0),
        };
        var processed = new Button { Text = "Открыть Processed", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
        processed.Click += (_, _) => OpenFolder(_app.Config.Current.ProcessedDir);
        var refresh = new Button { Text = "Обновить", AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
        refresh.Click += (_, _) => RefreshUi();
        var openLog = new Button { Text = "Журнал", AutoSize = true, Margin = new Padding(0) };
        openLog.Click += (_, _) => ShowJournalWindow();
        operationsBottom.Controls.Add(processed);
        operationsBottom.Controls.Add(refresh);
        operationsBottom.Controls.Add(openLog);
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

        // Hides «Скопировано» shortly after the key is placed on the clipboard.
        _scanKeyHintTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _scanKeyHintTimer.Tick += (_, _) =>
        {
            _scanKeyHintTimer.Stop();
            _scanKeyCopied.Visible = false;
        };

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
            UiIcons.ApplyAll(this);
            _timer.Start();
            RefreshUi();
        };
        DpiChanged += (_, _) => UiIcons.ApplyAll(this);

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
            Margin = new Padding(0, 0, 4, 0),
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
        // Start tiny so the row height is owned by the path field, not by the
        // buttons. After layout the square icons are matched to the real TextBox
        // height, which also works after DPI scaling.
        var open = UiIcons.IconButton(UiIcon.FolderOpen, $"Открыть папку {which}", 1);
        open.MinimumSize = Size.Empty;
        open.Size = new Size(1, 1);
        open.Margin = new Padding(2, 0, 0, 0);
        open.Click += (_, _) => OpenFolder(path());
        _toolTip.SetToolTip(open, $"Открыть папку {which} в Проводнике.");
        var change = UiIcons.IconButton(UiIcon.FolderEdit, $"Сменить папку {which}", 1);
        change.MinimumSize = Size.Empty;
        change.Size = new Size(1, 1);
        change.Margin = new Padding(2, 0, 0, 0);
        change.Click += (_, _) => ChangeFolder(which);
        _toolTip.SetToolTip(change, $"Выбрать другую папку {which}.");
        buttons.Controls.Add(open);
        buttons.Controls.Add(change);

        void FitButtonHeight()
        {
            var height = box.Height > 0 ? box.Height : box.PreferredHeight;
            if (height <= 0)
                return;
            foreach (var button in new[] { open, change })
            {
                button.MinimumSize = Size.Empty;
                if (button.Width != height)
                    button.Width = height;
                if (button.Height != height)
                    button.Height = height;
            }
        }

        box.SizeChanged += (_, _) => FitButtonHeight();
        buttons.SizeChanged += (_, _) => FitButtonHeight();
        layout.Layout += (_, _) => FitButtonHeight();

        layout.Controls.Add(buttons, 2, row);
        return box;
    }

    private CheckBox AddNotificationCheck(TableLayoutPanel layout, int column, int row, string text, string tooltip)
    {
        var box = new CheckBox
        {
            Text = text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Checked = true,
            Margin = new Padding(0, 2, 8, 2),
        };
        box.CheckedChanged += OnNotificationChanged;
        _toolTip.SetToolTip(box, tooltip);
        layout.Controls.Add(box, column, row);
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

        // ZNAKSCAN_UI_SCROLL=end scrolls the selected page down for screenshots.
        // Repeating a few times lets the scrollbar's max height settle after the
        // layout re-wraps (the vertical scrollbar itself changes the client width).
        if (string.Equals(Environment.GetEnvironmentVariable("ZNAKSCAN_UI_SCROLL"), "end",
                StringComparison.OrdinalIgnoreCase) &&
            tabs.SelectedTab is { AutoScroll: true } page)
        {
            var remaining = 5;
            var timer = new System.Windows.Forms.Timer { Interval = 400 };
            timer.Tick += (_, _) =>
            {
                page.AutoScrollPosition = new Point(0, page.VerticalScroll.Maximum);
                if (--remaining > 0)
                    return;
                timer.Stop();
                timer.Dispose();
            };
            timer.Start();
        }
    }

    public void FocusNetworkButton()
    {
        if (_banner.Visible)
        {
            if (_mainTabs.TabPages.Contains(_connectionPage))
                _mainTabs.SelectedTab = _connectionPage;
            _networkButton.Focus();
            _banner.BackColor = Color.FromArgb(253, 230, 138);
        }
    }

    /// <summary>Трей → «Ключ для 1С…»: открыть «Настройки» на блоке ключа.</summary>
    public void ShowScanKeySection()
    {
        if (_mainTabs.TabPages.Contains(_settingsPage))
            _mainTabs.SelectedTab = _settingsPage;
        _settingsPage.ScrollControlIntoView(_scanKeyGroup);
        _scanKey.Focus();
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

    private void OnSendToChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        var exe = Environment.ProcessPath ?? Application.ExecutablePath;
        if (_sendTo.Checked)
        {
            if (SendToIntegration.Install(exe, out var error))
            {
                _app.Config.Update(c => c.ExplorerSendTo = true);
                return;
            }

            MessageBox.Show(this, "Не удалось добавить пункт «Отправить → ZnakScan»: " + error,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _updating = true;
            try { _sendTo.Checked = false; } finally { _updating = false; }
            return;
        }

        if (SendToIntegration.Remove(out var removeError))
        {
            _app.Config.Update(c => c.ExplorerSendTo = false);
            return;
        }

        MessageBox.Show(this, "Не удалось убрать пункт «Отправить → ZnakScan»: " + removeError,
            AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        _updating = true;
        try { _sendTo.Checked = true; } finally { _updating = false; }
    }

    private async void OnCheckUpdatesClick(object? sender, EventArgs e)
    {
        var button = sender as Button;
        if (button is not null)
            button.Enabled = false;
        try
        {
            var state = await _app.Updates.CheckNowAsync();
            switch (state.Status)
            {
                case UpdateStatus.Idle:
                    MessageBox.Show(this,
                        UpdateCheckText.ForIdle(AppInfo.Version, state.Version),
                        "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    break;
                case UpdateStatus.Failed:
                    MessageBox.Show(this,
                        "Не удалось проверить обновления.\n\n" + (state.Detail ?? "Подробности в журнале."),
                        "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    break;
                // Ready/Available/Downloading показываются баннером над вкладками.
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось проверить обновления: " + ex.Message,
                "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (button is not null)
                button.Enabled = true;
        }
    }

    /// <summary>
    /// «Установить сейчас»: the user does not have to hide the window and wait for
    /// the idle timer. Only real transfers/tasks block it; a downloaded and verified
    /// update is then applied by the normal exit path (TrayAppContext.ExitApp).
    /// </summary>
    private void OnInstallUpdateNow(object? sender, LinkLabelLinkClickedEventArgs e)
    {
        var state = _app.Updates.State;
        if (state.Status != UpdateStatus.Ready)
        {
            MessageBox.Show(this,
                "Обновление ещё не скачано. Дождитесь окончания загрузки — баннер обновится.",
                "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!_app.HasNoActiveExchange())
        {
            var detail = _app.Transfers.IsActive
                ? "Сейчас идёт передача файла с телефоном или на телефон."
                : "Есть незавершённые задания или файлы, ждущие обработки.";
            MessageBox.Show(this,
                detail + "\n\nОбновление установится автоматически, когда обмен закончится " +
                "и окно будет скрыто в трее; также можно закрыть программу вручную.",
                "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Установить обновление {state.Version} сейчас?\n\n" +
            "Программа закроется, заменит себя новой версией и запустится снова. " +
            "Скачанный файл уже проверен по SHA-256 и подписи.",
            "Обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        _app.Log.Info($"Обновления: {state.Version} — установка по ссылке «Установить сейчас».");
        // Let the click handler return before the tray context disposes the form.
        BeginInvoke(new Action(() => ExitRequested?.Invoke()));
    }

    private void OnInstallServiceClick(object? sender, EventArgs e)
    {
        var dataDir = ServiceLayout.DefaultDataDirectory;
        var pending = _app.HasUnfinishedWork()
            ? "\n\nВнимание: в текущей очереди есть незавершённые задания. Они останутся " +
              "в старой папке In и не перейдут службе — завершите их до установки."
            : "";
        var answer = MessageBox.Show(this,
            "Установить МОСТ как службу Windows?\n\n" +
            "• Служба работает от имени LocalSystem и запускается до входа в Windows.\n" +
            "• Окна и значка в трее у службы нет.\n" +
            "• Текущий экземпляр будет закрыт, порт 8737 освободится.\n" +
            "• Служба создаст свою папку данных " + dataDir + " с новым config.json " +
            "и новым ключом скана — настройки, очередь и телефоны из трея не переносятся.\n" +
            "• Телефоны придётся сопрячь заново: 6-значный код появится в файле " +
            Path.Combine(dataDir, "pairing-code.txt") + ".\n" +
            "• Windows покажет запрос UAC — без прав администратора установка невозможна." +
            pending + "\n\n" +
            "Продолжить?",
            AppInfo.Title + " — служба Windows",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        ServiceRequested?.Invoke(BridgeServiceAction.Install);
    }

    private void OnUninstallServiceClick(object? sender, EventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Удалить службу Windows?\n\n" +
            "Служба будет остановлена и удалена, ежедневная задача перезапуска — тоже.\n" +
            "Windows покажет запрос UAC. Затем можно сохранить или удалить папку данных службы.\n\n" +
            "После удаления запустите МОСТ снова — он займёт порт 8737.\n\n" +
            "Продолжить?",
            AppInfo.Title + " — служба Windows",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        ServiceRequested?.Invoke(BridgeServiceAction.Uninstall);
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
            if (_deleteAfterProcess.Checked != cfg.DeleteAfterProcess && !_deleteAfterProcessPrompting)
                _deleteAfterProcess.Checked = cfg.DeleteAfterProcess;
            if (_retentionDays.Value != cfg.ProcessedRetentionDays)
                _retentionDays.Value = Math.Clamp(cfg.ProcessedRetentionDays,
                    (int)_retentionDays.Minimum, (int)_retentionDays.Maximum);
            if (_relayEnabled.Checked != cfg.RelayEnabled) _relayEnabled.Checked = cfg.RelayEnabled;
            if (_lanDiscovery.Checked != cfg.LanDiscoveryEnabled) _lanDiscovery.Checked = cfg.LanDiscoveryEnabled;
            if (_errorReports.Checked != cfg.ErrorReportEnabled) _errorReports.Checked = cfg.ErrorReportEnabled;
            var sendToReady = SendToIntegration.PointsTo(Environment.ProcessPath ?? Application.ExecutablePath);
            if (_sendTo.Checked != sendToReady) _sendTo.Checked = sendToReady;
            SyncNotificationBoxes(cfg.Notifications ?? new NotificationSettings());
            SyncScanKey(cfg);
            SyncSupportKey(cfg);
        }
        finally
        {
            _updating = false;
        }

        UpdateQr();
        RefreshRelayUi();
        RefreshDevices(cfg);
    }

    /// <summary>
    /// Settings → «Внешние программы: очередь сканов»: the loopback address follows
    /// the port and the key follows the config. Nothing here is written to the journal.
    /// </summary>
    private void SyncScanKey(AppConfig cfg)
    {
        var address = "Адрес API: " + ScanKeyUi.Address(cfg.Port);
        if (_scanAddress.Text != address)
            _scanAddress.Text = address;

        var settingsPath = "Файл настроек: " + _app.OneCSettingsPath;
        if (_oneCSettingsPath.Text != settingsPath)
            _oneCSettingsPath.Text = settingsPath;
        _oneCSettingsWrite.Enabled = cfg.OneCScanSettingsEnabled;

        var key = cfg.ScanApiKey;
        if (!string.Equals(_scanKey.Text, key, StringComparison.Ordinal))
            _scanKey.Text = key;

        var hasKey = !string.IsNullOrWhiteSpace(key);
        _scanKeyToggle.Enabled = hasKey;
        _scanKeyCopy.Enabled = hasKey;
        _scanKeyState.Visible = !hasKey;
        if (!hasKey)
        {
            _scanKeyState.Text = ScanKeyUi.Masked(key);
            SetScanKeyVisible(false);
        }
    }

    private void OnWriteOneCSettings()
    {
        var result = _app.WriteOneCSettingsNow();
        _oneCSettingsState.Text = result.Ok
            ? (result.Changed ? "Записано: " + result.Path : "Уже актуально: " + result.Path)
            : "Не удалось: " + result.Message;
        _oneCSettingsState.ForeColor = result.Ok
            ? Color.FromArgb(22, 101, 52)
            : Color.FromArgb(185, 28, 28);
        _oneCSettingsState.Visible = true;
    }

    /// <summary>Eye/eye-off icon: the key stays masked until the user asks.</summary>
    private void SetScanKeyVisible(bool visible)
    {
        _scanKeyVisible = visible;
        _scanKey.UseSystemPasswordChar = !visible;
        _scanKeyToggle.AccessibleName = visible ? "Скрыть ключ" : "Показать ключ";
        _scanKeyToggle.AccessibleDescription = _scanKeyToggle.AccessibleName;
        UiIcons.SetIcon(_scanKeyToggle, visible ? UiIcon.EyeOff : UiIcon.Eye);
        _toolTip.SetToolTip(_scanKeyToggle, visible
            ? "Скрыть ключ на экране."
            : "Показать ключ на экране. В журнал, отчёты и заголовок окна ключ не попадает.");
    }

    private void OnCopyScanKey(object? sender, EventArgs e)
    {
        var key = _app.Config.Current.ScanApiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            ShowScanKeyCopyHint(ScanKeyUi.Masked(key));
            return;
        }

        try
        {
            Clipboard.SetText(key);
            ShowScanKeyCopyHint("Скопировано");
        }
        catch (Exception ex)
        {
            // The key itself never reaches the journal, only the clipboard error.
            _app.Log.Warn("Ключ X-Scan-Key: не удалось скопировать в буфер обмена: " + ex.Message);
            ShowScanKeyCopyHint("Не удалось скопировать");
        }
    }

    private void ShowScanKeyCopyHint(string text)
    {
        _scanKeyCopied.Text = text;
        _scanKeyCopied.Visible = true;
        _scanKeyHintTimer.Stop();
        _scanKeyHintTimer.Start();
    }

    private void SyncNotificationBoxes(NotificationSettings settings)
    {
        _notifyMaster.Checked = settings.Enabled;
        _notifyNewTasks.Checked = settings.NewTasks;
        _notifyResults.Checked = settings.ResultsAndFiles;
        _notifyPhone.Checked = settings.PhoneConnection;
        _notifyQueue.Checked = settings.Queue;
        _notifyUpdates.Checked = settings.Updates;
        _notifyErrors.Checked = settings.Errors;
        _notifyHints.Checked = settings.SystemHints;
        ApplyNotificationMaster(settings.Enabled);
    }

    /// <summary>Type checkboxes are greyed out while the master switch is off.</summary>
    private void ApplyNotificationMaster(bool enabled)
    {
        foreach (var box in new[]
                 {
                     _notifyNewTasks, _notifyResults, _notifyPhone, _notifyQueue,
                     _notifyUpdates, _notifyErrors, _notifyHints,
                 })
        {
            box.Enabled = enabled;
        }
    }

    private void OnErrorReportsChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        _app.Config.Update(c => c.ErrorReportEnabled = _errorReports.Checked);
        _app.Log.Info(_errorReports.Checked
            ? "Отчёты об ошибках включены."
            : "Отчёты об ошибках выключены.");
    }

    /// <summary>
    /// The support key is never loaded into the UI: only the placeholder tells
    /// whether it is configured. Saving goes through ConfigStore (DPAPI).
    /// </summary>
    private void SyncSupportKey(AppConfig cfg)
    {
        var effective = SupportReportSettings.FromConfig(cfg);
        _supportKey.PlaceholderText = effective.CanUpload ? "ключ задан" : "ключ не задан";
        _supportKeyDelete.Enabled = !string.IsNullOrWhiteSpace(cfg.SupportReportKey);
    }

    internal bool SaveSupportReportKey(string? value)
    {
        var key = (value ?? "").Trim();
        if (key.Length == 0)
        {
            ShowSupportKeyState("Введите ключ", false);
            return false;
        }
        if (key.Length > 512)
        {
            ShowSupportKeyState("Ключ слишком длинный", false);
            return false;
        }

        _app.Config.Update(c => c.SupportReportKey = key);
        _supportKey.Clear();
        _app.Log.Info("Ключ отправки отчётов сохранён.");
        SyncSupportKey(_app.Config.Current);
        ShowSupportKeyState("Сохранено", true);
        return true;
    }

    /// <summary>Deletes the stored key and refreshes the placeholder/delete state.</summary>
    internal void DeleteSupportReportKey()
    {
        if (string.IsNullOrWhiteSpace(_app.Config.Current.SupportReportKey))
            return;

        _app.Config.Update(c => c.SupportReportKey = "");
        _supportKey.Clear();
        _app.Log.Info("Ключ отправки отчётов удалён.");
        SyncSupportKey(_app.Config.Current);
        ShowSupportKeyState("Ключ удалён", true);
    }

    private void OnSaveSupportKey(object? sender, EventArgs e) =>
        SaveSupportReportKey(_supportKey.Text);

    private void OnDeleteSupportKey(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_app.Config.Current.SupportReportKey))
            return;

        var answer = MessageBox.Show(this,
            "Удалить сохранённый ключ отправки отчётов?\n\n" +
            "Кнопка «Отправить разработчику» станет недоступна, пока ключ не задан снова. " +
            "Отчёт можно будет отправить почтой.",
            AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        DeleteSupportReportKey();
    }

    private void ShowSupportKeyState(string text, bool ok)
    {
        _supportKeyState.Text = text;
        _supportKeyState.ForeColor = ok
            ? Color.FromArgb(22, 101, 52)
            : Color.FromArgb(185, 28, 28);
        _supportKeyState.Visible = true;
    }

    private static string? DataFolderAdvice(DataDirectoryLocation location)
    {
        if (location.Mode != DataDirectoryMode.Portable)
            return null;

        var dir = location.DataDir.TrimEnd(Path.DirectorySeparatorChar);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var suspects = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(user, "Downloads"),
            Path.GetTempPath(),
        };

        foreach (var suspect in suspects)
        {
            if (string.IsNullOrWhiteSpace(suspect))
                continue;
            var root = suspect.TrimEnd(Path.DirectorySeparatorChar);
            if (dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            {
                return "Рекомендуется отдельная папка (например, C:\\ZnakScan\\Bridge): " +
                       "из «Загрузок», с рабочего стола или временной папки данные легко потерять.";
            }
        }

        return null;
    }

    private void OnOpenDataDir(object? sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_app.DataLocation.DataDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = _app.DataLocation.DataDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть папку данных:\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnMakePortable(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Куда перенести папку данных Bridge: config.json, state.json, relay-state.json, " +
                          "error-queue.json, logs и папки In/Out/Processed",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        PortableMigrationPlan plan;
        try
        {
            plan = PortableMigration.Plan(dialog.SelectedPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            MessageBox.Show(this, "Некорректная папка:\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var current = _app.Config.Current;
        var targetNonEmpty = PortableMigration.TargetIsNonEmpty(plan.TargetDir);
        if (targetNonEmpty)
        {
            var overwrite = MessageBox.Show(this,
                $"Папка «{plan.TargetDir}» уже содержит файлы.\n\n" +
                "Продолжить? Прежние config.json/state.json/relay-state.json/error-queue.json и logs " +
                "будут сохранены в резервной копии внутри целевой папки (_backup-…), затем заменены.",
                AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (overwrite != DialogResult.Yes)
                return;
        }

        var fromOneC = PortableMigration.LooksLikeOneCBase(current.InDir) ||
                       PortableMigration.LooksLikeOneCBase(current.OutDir) ||
                       PortableMigration.LooksLikeOneCBase(current.ProcessedDir);

        var answer = MessageBox.Show(this,
            $"Папка данных: {plan.TargetDir}\n" +
            $"In:        {plan.InDir}\n" +
            $"Out:       {plan.OutDir}\n" +
            $"Processed: {plan.ProcessedDir}\n\n" +
            (fromOneC
                ? "Файлы из папки 1С будут скопированы, оригиналы останутся на месте.\n\n"
                : "") +
            "«Да» — перенести файлы заданий/результатов/архива в новые папки.\n" +
            "«Нет» — только перенастроить папки, файлы не трогать.\n\n" +
            "Секреты (токены, ключи relay) зашифрованы для текущей учётной записи Windows: " +
            "на другом компьютере их нужно будет ввести заново (сопряжение телефона и интернет-режим).",
            "Сделать переносимым?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        var result = PortableMigration.Apply(
            _app.DataLocation.DataDir, plan.TargetDir, current,
            moveFiles: answer == DialogResult.Yes, out var error,
            overwriteExistingTarget: targetNonEmpty);

        foreach (var warning in result.Warnings)
            _app.Log.Warn("Portable: " + warning);

        if (error is not null)
        {
            MessageBox.Show(this,
                "Не удалось подготовить перенос. Данные не перенесены: исходные папки In/Out/Processed " +
                "и исходный config.json не изменены, программа продолжает работать со старыми путями.\n\n" +
                error,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _app.Log.Info($"Portable: In/Out/Processed → {result.Plan.InDir}; {result.Plan.OutDir}; " +
                      $"{result.Plan.ProcessedDir}; скопировано {result.Copied}, перенесено {result.Moved}, " +
                      $"предупреждений {result.Warnings.Count}; перезапуск с --data-dir.");
        _app.RequestRestart("--data-dir", plan.TargetDir);
    }

    private void OnNotificationChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        var settings = new NotificationSettings
        {
            Enabled = _notifyMaster.Checked,
            NewTasks = _notifyNewTasks.Checked,
            ResultsAndFiles = _notifyResults.Checked,
            PhoneConnection = _notifyPhone.Checked,
            Queue = _notifyQueue.Checked,
            Updates = _notifyUpdates.Checked,
            Errors = _notifyErrors.Checked,
            SystemHints = _notifyHints.Checked,
        };

        ApplyNotificationMaster(settings.Enabled);
        _app.Config.Update(c => c.Notifications = settings);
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
        // One-time ticket, not the master token: a photo of this QR is useless
        // after 5 minutes or after the first successful pairing.
        var url = LanAddresses.BuildTicketUrl(host, cfg.Port, _app.PairingTicket.Current);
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

    /// <summary>
    /// Line under the 6-digit code: the code lives an hour, the QR is one-time and
    /// rotates every 5 minutes or right after a pairing. The countdown comes from
    /// the ticket itself, so the text cannot drift from what the QR holds.
    /// </summary>
    private string PairHintText()
    {
        var codeLeft = _app.PairingCode.ExpiresAt - DateTimeOffset.UtcNow;
        var codeText = codeLeft > TimeSpan.Zero
            ? $"Код действует ещё {FormatLeft(codeLeft)}, затем сменится."
            : "Код обновится в ближайшую минуту.";
        var qrLeft = _app.PairingTicket.Remaining;
        var qrText = qrLeft > TimeSpan.Zero
            ? $"QR одноразовый: обновится через {FormatLeft(qrLeft)}."
            : "QR обновляется…";
        return codeText + " " + qrText;
    }

    private static string FormatLeft(TimeSpan left)
    {
        var total = Math.Max(0, (int)left.TotalSeconds);
        return total >= 60 ? $"{total / 60} мин {total % 60:00} с" : $"{total} с";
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
                _bannerLabel.Text = "Нужен доступ по локальной сети (Wi-Fi) — один раз, с правами администратора. " +
                                    "Для связи через интернет не требуется.";
                _networkButton.Text = "Разрешить сетевой доступ";
            }
            _networkButton.Enabled = !_networkBusy;

            var update = _app.Updates.State;
            _updateBanner.Visible = update.Status is UpdateStatus.Ready or UpdateStatus.Available or UpdateStatus.Downloading;
            _updateLink.Visible = update.Status == UpdateStatus.Ready;
            if (_updateBanner.Visible)
            {
                _updateLabel.Text = update.Status switch
                {
                    UpdateStatus.Ready =>
                        $"Обновление {update.Version} готово и проверено — установится само, когда окно скрыто " +
                        "в трее (или при закрытии) и нет обмена с телефоном. Можно установить сразу:",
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

            // While the confirmation dialog is open the checkbox holds the user's
            // intent, which is not in the config yet; do not repaint these controls
            // from the stale config or the checkbox would visually reset.
            if (!_deleteAfterProcessPrompting)
            {
                _retentionDays.Enabled = !cfg.DeleteAfterProcess;
                _archiveHint.Text = cfg.DeleteAfterProcess
                    ? "Сейчас включено «удалять сразу после обработки» — Processed не используется, новые файлы в архив не попадают."
                    : "Processed — архив: завершённые задания не выдаются повторно и остаются для истории. " +
                      "Файлы старше указанного срока удаляются автоматически, 0 — хранить всегда.";
            }

            if (_deleteAfterProcess.Checked != cfg.DeleteAfterProcess && !_deleteAfterProcessPrompting)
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
            _pairHint.Text = PairHintText();

            RefreshDevices(cfg);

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
        var phones = _app.Relay.Phones;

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

        UpdateRelayPhonesList(phones);
        var selected = SelectedRelayPhone(phones);
        var selectedStatus = selected?.Status ?? status;

        _relayStatus.Text = RelayStatusText(phones.Count, status);
        _relayStatus.ForeColor = status.State switch
        {
            RelayState.Connected => Color.FromArgb(22, 101, 52),
            RelayState.Error or RelayState.Expired => Color.FromArgb(185, 28, 28),
            RelayState.WaitingPhone or RelayState.Starting => Color.FromArgb(180, 83, 9),
            _ => Color.FromArgb(100, 116, 139),
        };

        var codeUsed = selected?.CodeUsed ?? false;
        // The picture stays visible for a used code (with the red overlay), but the
        // copy payload is cleared, so a used QR can never be copied.
        var qrImagePayload = _app.Relay.BuildQrPayload(selected?.Sid);
        _relayQrPayload = codeUsed ? null : qrImagePayload;
        _relayQr.Used = codeUsed;

        var code = codeUsed ? "" : (selectedStatus.ShortCode ?? "").Trim();
        _relayCode.Text = codeUsed
            ? "код использован"
            : code.Length == 8 ? $"{code[..4]}-{code[4..]}" : "-";
        _relayCode.ForeColor = codeUsed || code.Length != 8
            ? Color.FromArgb(148, 163, 184)
            : Color.Black;

        var sas = (selectedStatus.Sas ?? "").Trim();
        var sasText = sas.Length == 3 ? $"Сверка с телефоном: {sas}" : "";
        if (!string.Equals(_relaySas.Text, sasText, StringComparison.Ordinal) ||
            _relaySas.Visible != (sasText.Length > 0))
        {
            _relaySas.Text = sasText;
            _relaySas.Visible = sasText.Length > 0;
            _relayLayout?.Invoke();
        }
        _relayLicense.Text = RelayLicenseText.Describe(selectedStatus.License);
        _relayLicense.ForeColor = RelayLicenseText.IsMuted(selectedStatus.License)
            ? Color.FromArgb(100, 116, 139)
            : Color.FromArgb(51, 65, 85);
        _relayLookup.Text = LookupQueueText();

        _relayReissue.Enabled = !_relayBusy && selected is not null;
        _relayAddPhone.Enabled = !_relayBusy && phones.Count < RelayDefaults.MaxPhones;
        _relayRemovePhone.Enabled = !_relayBusy && selected is not null && cfg.RelayEnabled;
        _relayCheckNow.Enabled = !_relayBusy && cfg.RelayEnabled;
        _relayCopyCode.Enabled = !_relayBusy && !codeUsed && code.Length == 8;
        // The button is an action, not a status: the used state is shown in
        // the code field and the table. Keeping the dynamic label made it look
        // like a dead «Код использован» button.
        _relayCopyCode.Text = "Скопировать код";
        _toolTip.SetToolTip(_relayCopyCode, codeUsed
            ? "Код уже использован: телефон сопряжён. Скопировать его нельзя."
            : "Копирует код из 8 символов выбранного телефона.");
        _relayCopyQr.Enabled = !_relayBusy && !string.IsNullOrWhiteSpace(_relayQrPayload);
        _toolTip.SetToolTip(_relayCopyQr, codeUsed
            ? "QR уже использован для сопряжения. Скопировать его нельзя — перевыпустите код."
            : "Копирует QR как картинку — вставьте в Word, Paint или мессенджер.");

        if (selectedStatus.LastTransferAt is { } at)
        {
            var direction = selectedStatus.LastTransferDirection == "receive" ? "получено" : "отправлено";
            _relayLast.Text = $"Последняя передача: {direction} «{selectedStatus.LastTransferName}» · " +
                              $"{at.ToLocalTime():dd.MM HH:mm}";
        }
        else
        {
            _relayLast.Text = selected is null
                ? "Передач ещё не было."
                : $"«{selected.Name}»: передач ещё не было.";
        }
        if (selectedStatus.PendingAcks > 0)
            _relayLast.Text += $" · непринятых служебных сообщений relay: {selectedStatus.PendingAcks}";

        // The picture stays visible for a used code (with the red overlay), but the
        // copy payload is cleared, so a used QR can never be copied.
        if (!string.Equals(qrImagePayload, _relayQrImagePayload, StringComparison.Ordinal))
        {
            _relayQrImagePayload = qrImagePayload;
            var old = _relayQr.Image;
            try
            {
                _relayQr.Image = string.IsNullOrWhiteSpace(qrImagePayload) ? null : QrImage.Create(qrImagePayload, 7);
            }
            catch
            {
                _relayQr.Image = null;
            }
            old?.Dispose();
        }
    }

    /// <summary>
    /// Строка очереди «Информация о товаре»: видно, что запрос действительно дошёл.
    /// Метка информационная, поэтому любая ошибка чтения не должна ломать окно.
    /// </summary>
    private string LookupQueueText()
    {
        try
        {
            var state = _app.Lookup.GetState();
            // NextId = 1, пока не было ни одного запроса. После ротации/истечения
            // очередь может быть пустой, поэтому «не было» определяется по NextId.
            if (state.NextId <= 1)
                return "Информация о товаре: запросов не было";

            var text = $"Информация о товаре: ждёт ответа {state.Pending}, готово {state.Ready}";
            if (state.NotFound > 0)
                text += $", не найдено {state.NotFound}";
            if (state.Error > 0)
                text += $", ошибок {state.Error}";
            var lastId = state.LatestId > 0 ? state.LatestId : state.NextId - 1;
            return text + $" · последний id {lastId}";
        }
        catch (Exception ex)
        {
            _app.Log.Error("Не удалось прочитать состояние очереди «Информация о товаре»", ex);
            return "Информация о товаре: состояние недоступно";
        }
    }

    private static string RelayStatusText(int phones, RelayStatus status)
    {
        if (phones == 0)
            return "Телефоны не добавлены. Нажмите «Добавить телефон» и отсканируйте QR.";

        if (phones == 1)
        {
            return status.State switch
            {
                RelayState.Disabled => "Связь через интернет выключена. Локальная сеть работает как обычно.",
                RelayState.Starting => "Подключение к серверу…",
                RelayState.WaitingPhone => status.Sparse
                    ? "Подключено. Ждёт телефон (экономный режим)."
                    : "Подключено. Отсканируйте QR телефоном или введите код.",
                RelayState.Connected when status.Paused =>
                    "Подключено. Телефон вернулся в локальную сеть — задания через интернет на паузе.",
                RelayState.Connected => status.Sparse
                    ? "Подключено. Телефон на связи (экономный режим)."
                    : "Подключено. Телефон на связи.",
                RelayState.Expired => "Сессия истекла — нажмите «Перевыпустить код».",
                _ => "Нет связи: " + status.Detail,
            };
        }

        return status.State switch
        {
            RelayState.Disabled => "Связь через интернет выключена. Локальная сеть работает как обычно.",
            RelayState.Starting => "Подключение к серверу…",
            RelayState.WaitingPhone => "Подключено. " + status.Detail,
            RelayState.Connected => "Подключено. " + status.Detail,
            RelayState.Expired => "Сессия истекла — перевыпустите код у нужного телефона.",
            _ => "Нет связи: " + status.Detail,
        };
    }

    private RelayPhone? SelectedRelayPhone(IReadOnlyList<RelayPhone> phones)
    {
        if (phones.Count == 0)
        {
            _relaySelectedSid = null;
            return null;
        }

        var selected = _relaySelectedSid is null
            ? null
            : phones.FirstOrDefault(p => string.Equals(p.Sid, _relaySelectedSid, StringComparison.Ordinal));
        if (selected is not null)
            return selected;

        _relaySelectedSid = phones[0].Sid;
        return phones[0];
    }

    private string SelectedRelayCode()
    {
        var phone = SelectedRelayPhone(_app.Relay.Phones);
        if (phone is null || phone.CodeUsed)
            return "";
        return (phone.Status.ShortCode ?? "").Replace("-", "");
    }

    private void UpdateRelayPhonesList(IReadOnlyList<RelayPhone> phones)
    {
        var signature = string.Join("|", phones.Select(p =>
            $"{p.Sid}:{p.Name}:{p.Status.State}:{p.Status.Sparse}:{p.Status.Paused}:{p.Status.Sas}:{p.Status.ShortCode}:{p.CodeUsed}:" +
            $"{p.Status.LastTransferAt:O}:{p.Status.LastTransferName}"));
        if (!string.Equals(_relayPhones.Tag as string, signature, StringComparison.Ordinal))
        {
            _relayPhonesUpdating = true;
            _relayPhones.BeginUpdate();
            try
            {
                _relayPhones.Items.Clear();
                foreach (var phone in phones)
                {
                    var item = new ListViewItem(phone.Name) { Tag = phone.Sid };
                    var code = phone.CodeUsed ? "" : (phone.Status.ShortCode ?? "").Trim();
                    item.SubItems.Add(phone.CodeUsed
                        ? "использован"
                        : code.Length == 8 ? $"{code[..4]}-{code[4..]}" : "—");
                    item.SubItems.Add(RelayPhoneStateText(phone.Status));
                    item.SubItems.Add(string.IsNullOrWhiteSpace(phone.Status.Sas) ? "—" : phone.Status.Sas!);
                    item.SubItems.Add(phone.Status.LastTransferAt is { } at
                        ? $"{at.ToLocalTime():dd.MM HH:mm} · {phone.Status.LastTransferName}"
                        : "—");
                    item.SubItems.Add(RelayTrafficText.Short(phone.Traffic));
                    item.ForeColor = phone.Status.State switch
                    {
                        RelayState.Connected => Color.FromArgb(22, 101, 52),
                        RelayState.Error or RelayState.Expired => Color.FromArgb(185, 28, 28),
                        RelayState.WaitingPhone or RelayState.Starting => Color.FromArgb(180, 83, 9),
                        _ => Color.FromArgb(100, 116, 139),
                    };
                    _relayPhones.Items.Add(item);
                }
                _relayPhones.Tag = signature;
            }
            finally
            {
                _relayPhones.EndUpdate();
                _relayPhonesUpdating = false;
            }
        }

        LayoutRelayPhoneColumns();
        UpdateRelayPhoneTraffic(phones);
        UpdateRelayPhoneSelection(phones);
    }

    /// <summary>Traffic changes every poll; update the cells without rebuilding rows.</summary>
    private void UpdateRelayPhoneTraffic(IReadOnlyList<RelayPhone> phones)
    {
        var bySid = phones.ToDictionary(p => p.Sid, StringComparer.Ordinal);
        var textChanged = false;
        foreach (ListViewItem item in _relayPhones.Items)
        {
            if (item.Tag is not string sid || !bySid.TryGetValue(sid, out var phone))
                continue;

            if (item.SubItems.Count > 5)
            {
                var traffic = RelayTrafficText.Short(phone.Traffic);
                if (!string.Equals(item.SubItems[5].Text, traffic, StringComparison.Ordinal))
                {
                    item.SubItems[5].Text = traffic;
                    textChanged = true;
                }
            }

            var last = string.IsNullOrWhiteSpace(phone.Status.LastTransferName)
                ? "Передач ещё не было."
                : $"Последняя передача: {phone.Status.LastTransferName}";
            item.ToolTipText =
                $"{phone.Name}\n{RelayPhoneStateText(phone.Status)}\n{last}\n" +
                RelayTrafficText.Detail(phone.Traffic);
        }

        // Трафик обычно приходит уже после первого показа списка: расширяем
        // колонку под новое значение, чтобы оно не оказалось обрезанным.
        if (textChanged)
            LayoutRelayPhoneColumns();
    }

    private void UpdateRelayPhoneSelection(IReadOnlyList<RelayPhone> phones)
    {
        if (_relaySelectedSid is null && phones.Count > 0)
            _relaySelectedSid = phones[0].Sid;
        if (_relaySelectedSid is not null &&
            !phones.Any(p => string.Equals(p.Sid, _relaySelectedSid, StringComparison.Ordinal)))
            _relaySelectedSid = phones.Count > 0 ? phones[0].Sid : null;

        _relayPhonesUpdating = true;
        try
        {
            foreach (ListViewItem item in _relayPhones.Items)
            {
                item.Selected = _relaySelectedSid is not null &&
                                string.Equals(item.Tag as string, _relaySelectedSid, StringComparison.Ordinal);
            }
        }
        finally
        {
            _relayPhonesUpdating = false;
        }
    }

    private static string RelayPhoneStateText(RelayStatus status) => status.State switch
    {
        RelayState.Connected when status.Paused => "пауза (локально)",
        RelayState.Connected => status.Sparse ? "на связи (экономно)" : "на связи",
        RelayState.WaitingPhone => "ожидает код",
        RelayState.Starting => "подключение…",
        RelayState.Disabled => "интернет выкл.",
        RelayState.Expired => "код истёк",
        _ => "нет связи",
    };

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
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayEnabled.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private void OnLanDiscoveryChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        _app.Config.Update(c => c.LanDiscoveryEnabled = _lanDiscovery.Checked);
        _app.Log.Info(_lanDiscovery.Checked
            ? "Обнаружение в локальной сети включено."
            : "Обнаружение в локальной сети выключено (UDP-анонс не отправляется).");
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

        var phone = SelectedRelayPhone(_app.Relay.Phones);
        if (phone is null)
        {
            MessageBox.Show(this, "Сначала добавьте телефон.", AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Nothing is changed until the user confirms.
        var connected = phone.Status.State == RelayState.Connected;
        var warning = connected || phone.CodeUsed
            ? $"Телефон «{phone.Name}» уже подключён. После перевыпуска он будет отключён: " +
              "старый код и QR перестанут работать, на телефоне нужно будет отсканировать новый QR. " +
              "Остальные телефоны и локальная сеть не затрагиваются."
            : $"Телефон «{phone.Name}» нужно будет подключить к интернет-режиму заново (новый QR и код). " +
              "Остальные телефоны и локальная сеть не затрагиваются.";
        var answer = MessageBox.Show(this,
            warning,
            "Перевыпустить код телефона?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        _relayBusy = true;
        _relayReissue.Enabled = false;
        try
        {
            var renewed = await _app.Relay.RegenerateSessionAsync(phone.Sid);
            _relaySelectedSid = renewed.Sid;
            _app.Operations.Add("relay.session", $"код телефона «{renewed.Name}» перевыпущен");
            _app.Log.Info($"Код интернет-режима «{renewed.Name}» перевыпущен; остальные устройства не затронуты.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось перевыпустить код:\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayReissue.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private void OnRelayPhoneSelected(object? sender, EventArgs e)
    {
        if (_relayPhonesUpdating || _relayBusy)
            return;

        var sid = _relayPhones.SelectedItems.Count > 0
            ? _relayPhones.SelectedItems[0].Tag as string
            : null;
        if (sid is null || string.Equals(sid, _relaySelectedSid, StringComparison.Ordinal))
            return;

        _relaySelectedSid = sid;
        RefreshRelayUi();
    }

    private async void OnAddRelayPhone(object? sender, EventArgs e)
    {
        if (_relayBusy)
            return;

        if (_app.Config.Current.RelaySessions.Count >= RelayDefaults.MaxPhones)
        {
            MessageBox.Show(this, $"Не более {RelayDefaults.MaxPhones} телефонов одновременно.",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _relayBusy = true;
        _relayAddPhone.Enabled = false;
        try
        {
            var phone = await _app.Relay.AddPhoneAsync();
            _relaySelectedSid = phone.Sid;
            _app.Operations.Add("relay.session", $"добавлен телефон «{phone.Name}»");
            _app.Log.Info($"Интернет-режим: добавлен телефон «{phone.Name}».");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Не удалось добавить телефон:\n\n" + ex.Message +
                "\n\nПроверьте подключение к сети. Локальная сеть продолжает работать.",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayAddPhone.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    private async void OnRemoveRelayPhone(object? sender, EventArgs e)
    {
        if (_relayBusy)
            return;

        var phone = SelectedRelayPhone(_app.Relay.Phones);
        if (phone is null)
            return;

        var answer = MessageBox.Show(this,
            $"Удалить телефон «{phone.Name}» из интернет-режима?\n\n" +
            "Его код и QR перестанут работать. Задания, отправленные ему и ещё не " +
            "вернувшие результат, вернутся в общий список и уйдут другим телефонам.",
            "Удалить телефон?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        _relayBusy = true;
        _relayRemovePhone.Enabled = false;
        try
        {
            await _app.Relay.RemoveSessionAsync(phone.Sid);
            _relaySelectedSid = null;
            _app.Operations.Add("relay.session", $"телефон «{phone.Name}» удалён");
            _app.Log.Info($"Интернет-режим: телефон «{phone.Name}» удалён.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось удалить телефон:\n\n" + ex.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _relayBusy = false;
            _relayRemovePhone.Enabled = true;
            ApplyConfig(_app.Config.Current);
            RefreshUi();
        }
    }

    /// <summary>Fills the device list: every phone with its own token.</summary>
    private void RefreshDevices(AppConfig cfg)
    {
        if (_devices.IsDisposed)
            return;

        var selected = _devices.SelectedItems.Count > 0 ? _devices.SelectedItems[0].Tag as string : null;
        var signature = string.Join("|", cfg.PairedDevices.Select(d =>
            $"{d.Id}:{d.Name}:{d.LastSeenAt?.UtcTicks ?? 0}"));
        if (!string.Equals(_devices.Tag as string, signature, StringComparison.Ordinal))
        {
            _devices.BeginUpdate();
            try
            {
                _devices.Items.Clear();

                foreach (var device in cfg.PairedDevices
                             .OrderByDescending(d => d.LastSeenAt ?? d.PairedAt))
                {
                    var item = new ListViewItem(device.Name) { Tag = device.Id };
                    item.SubItems.Add(device.Id.Length == 0 ? "—" : device.ShortId);
                    item.SubItems.Add(ActivityText(device));
                    _devices.Items.Add(item);
                    if (selected is not null && string.Equals(selected, device.Id, StringComparison.OrdinalIgnoreCase))
                        item.Selected = true;
                }

                _devices.Tag = signature;
            }
            finally
            {
                _devices.EndUpdate();
            }
        }

        _paired.Text = cfg.PairedDevices.Count == 0
            ? "Телефон ещё не сопряжён."
            : $"Сопряжено: {cfg.PairedDevices.Count}.";
        _paired.ForeColor = cfg.PairedDevices.Count == 0
            ? Color.FromArgb(100, 116, 139)
            : Color.FromArgb(22, 101, 52);

        UpdateRevokeState();
    }

    private void UpdateRevokeState()
    {
        _revokeDevice.Enabled = _devices.SelectedItems.Count > 0 &&
                                _devices.SelectedItems[0].Tag is string id && id.Length > 0;
    }

    private static string ActivityText(PairedDevice device)
    {
        if (device.LastSeenAt is not { } seen)
            return "ещё не выходил на связь";
        var delta = DateTimeOffset.UtcNow - seen;
        if (delta < TimeSpan.FromMinutes(2))
            return "сейчас";
        if (delta < TimeSpan.FromHours(1))
            return $"{Math.Max(1, (int)delta.TotalMinutes)} мин назад";
        if (seen.UtcDateTime.Date == DateTime.UtcNow.Date)
            return $"сегодня {seen.ToLocalTime():HH:mm}";
        return seen.ToLocalTime().ToString("dd.MM HH:mm");
    }

    private void RevokeSelectedDevice()
    {
        if (_devices.SelectedItems.Count == 0)
            return;

        var item = _devices.SelectedItems[0];
        if (item.Tag is not string id)
            return;

        var answer = MessageBox.Show(this,
            $"Отозвать «{item.Text}»?\n\nЭтот телефон получит ошибку доступа, остальные продолжат работать. " +
            "Чтобы вернуть его, введите 6-значный код из окна программы.",
            "Отозвать устройство?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        if (_app.Config.RevokeDevice(id))
        {
            _app.Operations.Add("device.revoke", $"отозвано устройство {DeviceTokens.ShortId(id)}", null, true,
                DeviceTokens.ShortId(id));
            _app.Log.Info($"Устройство {DeviceTokens.ShortId(id)} отозвано вручную.");
        }

        ApplyConfig(_app.Config.Current);
        RefreshUi();
    }

    private void RevokeAllDevices()
    {
        var answer = MessageBox.Show(this,
            "Отключить все телефоны?\n\n" +
            "Каждый телефон придётся сопрячь заново по коду. Задания и результаты не удаляются.",
            "Отозвать все устройства?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        var count = _app.Config.Current.PairedDevices.Count;
        _app.Config.RevokeAllDevices();
        _app.Operations.Add("device.revoke", $"отозваны все устройства ({count})", null, true);
        _app.Log.Info($"Отозваны все устройства ({count}).");

        ApplyConfig(_app.Config.Current);
        RefreshUi();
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
            _recent.Columns[0].Width = Math.Max(132, (int)(width * 0.15));
            _recent.Columns[1].Width = (int)(width * 0.18);
            _recent.Columns[2].Width = Math.Max(200, width - _recent.Columns[0].Width -
                                                      _recent.Columns[1].Width);
        }
    }

    /// <summary>
    /// Relay phone table: каждой колонке — ширина под её заголовок и текущие
    /// значения (имя устройства, код, статус, сверка, передача, трафик), плюс
    /// запас на поля. Если места больше — делим остаток между колонками; если
    /// меньше — не сжимаем до обрезки, а оставляем горизонтальную прокрутку.
    /// Метод идемпотентен: LayoutRelayRight и обновление строк вызывают его
    /// многократно, в том числе на каждом DPI-масштабе.
    /// </summary>
    private void LayoutRelayPhoneColumns()
    {
        const int columns = 6;
        if (_relayPhonesUpdating || _relayPhones.IsDisposed ||
            _relayPhones.Columns.Count != columns)
            return;
        var available = _relayPhones.ClientSize.Width;
        if (available <= 0)
            return;

        // OnHandleCreated вставляет колонки в только что созданный ListView и
        // синхронно рассылает SizeChanged. В этот момент Items.Count уже
        // равен числу строк, но Items[i] ещё возвращает null. Не измеряем
        // строки в таком состоянии — повторим после завершения создания окна.
        if (_relayPhones.IsHandleCreated && _relayPhones.Items.Count > 0 &&
            _relayPhones.Items[0] is null)
        {
            ScheduleRelayPhoneColumnsLayout();
            return;
        }

        var font = _relayPhones.Font;
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var desired = new int[columns];
        for (var column = 0; column < columns; column++)
        {
            var header = _relayPhones.Columns[column];
            if (header is null)
                return;
            var needed = TextRenderer.MeasureText(
                header.Text, font,
                new Size(int.MaxValue, int.MaxValue), flags).Width;
            foreach (ListViewItem item in _relayPhones.Items)
            {
                if (item is null || item.SubItems is null || column >= item.SubItems.Count)
                    continue;
                var sub = item.SubItems[column];
                if (sub is null)
                    continue;
                var text = sub.Text;
                if (string.IsNullOrEmpty(text))
                    continue;
                needed = Math.Max(needed, TextRenderer.MeasureText(
                    text, font, new Size(int.MaxValue, int.MaxValue), flags).Width);
            }

            // 14 px — поля ячейки/заголовка; с запасом 20 px шесть колонок на
            // минимальном окне 900 px уже не влезали и появлялась прокрутка.
            // Минимум 48 px не даёт колонке превратиться в две буквы с многоточием.
            desired[column] = Math.Max(48, needed + 14);
        }

        var total = desired.Sum();
        if (total < available - 4)
        {
            var extra = available - 4 - total;
            var each = extra / columns;
            var remainder = extra % columns;
            for (var column = 0; column < columns; column++)
                desired[column] += each + (column < remainder ? 1 : 0);
        }

        for (var column = 0; column < columns; column++)
        {
            var header = _relayPhones.Columns[column];
            if (header is not null && header.Width != desired[column])
                header.Width = desired[column];
        }
    }

    /// <summary>
    /// Откладывает пересчёт колонок до конца текущей обработки сообщения.
    /// Нужно при SizeChanged во время OnHandleCreated, когда строки ListView
    /// ещё недоступны. Повторные вызовы до выполнения схлопываются в один.
    /// </summary>
    private void ScheduleRelayPhoneColumnsLayout()
    {
        if (!IsHandleCreated || IsDisposed || _relayColumnsLayoutScheduled)
            return;
        _relayColumnsLayoutScheduled = true;
        try
        {
            BeginInvoke(new Action(() =>
            {
                _relayColumnsLayoutScheduled = false;
                if (!IsDisposed)
                    LayoutRelayPhoneColumns();
            }));
        }
        catch (InvalidOperationException)
        {
            _relayColumnsLayoutScheduled = false;
        }
    }

    private void UpdateQueueList(IReadOnlyList<PackageView> tasks)
    {        var signature = tasks.Count == 0
            ? "0"
            : string.Join("|", tasks.Select(t =>
                $"{t.Id}:{t.Status}:{t.ClaimedBy}:{t.ClaimedByName}:{t.ClaimExpiresAt:O}:{t.ResultReceived}:" +
                $"{t.Kind}:{t.RequestId}"));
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
                var isCollect = string.Equals(task.Kind, TaskKind.Collect, StringComparison.Ordinal);
                var display = isCollect
                    ? $"Сбор · {task.RequestId}"
                    : task.File;
                var item = new ListViewItem(display) { Tag = task.Id };
                item.SubItems.Add(UiText.StatusLabel(task));
                item.ToolTipText = isCollect
                    ? $"Сбор кодов · {task.RequestId} · файл: {task.File}" +
                      (string.IsNullOrWhiteSpace(task.Title) ? "" : $" · {task.Title}")
                    : $"ID: {task.Id}";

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
            AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;

        var outcome = _app.Tasks.Release(task.Id);
        switch (outcome.Status)
        {
            case ReleaseStatus.Ok:
                _app.Operations.Add("task.release", task.File, "ПК", true, outcome.PreviousClaim ?? "ПК");
                break;

            case ReleaseStatus.AlreadyPending:
                MessageBox.Show(this, "Задание уже свободно.", AppInfo.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            case ReleaseStatus.ResultReceived:
                MessageBox.Show(this,
                    "По заданию уже получен результат. Освобождать его нельзя — завершите обработку (ack).",
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            case ReleaseStatus.Done:
                MessageBox.Show(this, "Задание уже обработано.", AppInfo.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;

            default:
                MessageBox.Show(this, outcome.Message ?? "Не удалось освободить задание.",
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
            MessageBox.Show(this, "Архив Processed уже пуст.", AppInfo.Title,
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
        MessageBox.Show(this, $"Удалено файлов: {removed}.", AppInfo.Title,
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
                var item = new ListViewItem(op.Time.ToLocalTime().ToString("dd.MM.yy HH:mm:ss"));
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
                        AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

        // Same modal-dialog race as the delete-after-processing checkbox: capture
        // the intent before showing any warning, never read the control afterwards.
        var wanted = _autostart.Checked;
        try
        {
            Autostart.SetEnabled(wanted, DataDirectory.StartupArguments(_app.DataLocation));
            _app.Config.Update(c => c.Autostart = wanted);
        }
        catch (Exception ex)
        {
            // The refresh timer may have reset the checkbox while the warning was
            // open, so restore the committed value from config instead of toggling
            // whatever the control happens to show.
            _updating = true;
            try
            {
                _autostart.Checked = _app.Config.Current.Autostart;
            }
            finally
            {
                _updating = false;
            }
            MessageBox.Show(this, $"Не удалось изменить автозапуск: {ex.Message}",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnDeleteAfterProcessChanged(object? sender, EventArgs e)
    {
        if (_updating)
            return;

        // Capture the intent before any dialog. The 2 s RefreshUi timer runs inside
        // MessageBox's modal message loop and would otherwise reset the checkbox
        // from the config (where the new value is saved only at the end); reading
        // the control after the dialog would then persist the wrong value.
        var wanted = _deleteAfterProcess.Checked;
        var confirmed = true;
        if (wanted)
        {
            _deleteAfterProcessPrompting = true;
            try
            {
                confirmed = MessageBox.Show(this,
                    "Обработанные задания будут удаляться из папки In без возможности восстановления. " +
                    "Продолжить?",
                    AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
            }
            finally
            {
                _deleteAfterProcessPrompting = false;
            }
        }

        var value = DeleteAfterProcessPrompt.Decide(wanted, confirmed);

        // Show exactly what was saved, even if a refresh slipped in.
        _updating = true;
        try
        {
            _deleteAfterProcess.Checked = value;
        }
        finally
        {
            _updating = false;
        }

        _app.Config.Update(c => c.DeleteAfterProcess = value);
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
            AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
            MessageBox.Show($"Не удалось открыть папку: {ex.Message}", AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось открыть ссылку: {ex.Message}", AppInfo.Title,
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
