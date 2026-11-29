using System.Drawing;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>Large QR code for pairing a phone, with the plain URL as a fallback.</summary>
internal sealed class QrForm : DpiForm
{
    private readonly AppBootstrap _app;
    private readonly PictureBox _qr;
    private readonly ComboBox _addresses;
    private readonly TextBox _url;
    private readonly Label _hint;
    private readonly Label _paired;
    private string? _renderedUrl;
    private bool _updating;

    public QrForm(AppBootstrap app)
    {
        _app = app;
        Text = "Сопряжение телефона · ZnakScan Bridge";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(245, 247, 251);
        ClientSize = new Size(620, 820);
        MinimumSize = new Size(520, 640);
        AutoScroll = true;
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(18),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label
        {
            Text = "Наведите камеру на QR-код",
            Font = new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 13f, FontStyle.Bold),
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            Margin = new Padding(0, 0, 0, 4),
        };
        var subtitle = new Label
        {
            Text = "Телефон должен быть в той же Wi-Fi сети. Сопряжение выполняется один раз.",
            ForeColor = Color.FromArgb(71, 85, 105),
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            Margin = new Padding(0, 0, 0, 10),
        };

        _qr = new PictureBox
        {
            Size = new Size(360, 360),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 4, 0, 12),
        };

        _addresses = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Top,
            Height = 28,
            Margin = new Padding(0, 0, 0, 6),
        };
        _addresses.SelectedIndexChanged += (_, _) =>
        {
            if (!_updating)
                UpdateQr();
        };

        _url = new TextBox
        {
            ReadOnly = true,
            Dock = DockStyle.Top,
            Font = new Font(FontFamily.GenericMonospace, 9f),
            Margin = new Padding(0, 0, 0, 8),
        };

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 8),
        };
        var copy = new Button { Text = "Скопировать ссылку", AutoSize = true, Height = 32 };
        copy.Click += (_, _) => CopyUrl();
        var openIn = new Button { Text = "Открыть папку In", AutoSize = true, Height = 32 };
        openIn.Click += (_, _) => OpenFolder(_app.Config.Current.InDir);
        buttons.Controls.Add(copy);
        buttons.Controls.Add(openIn);

        _paired = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(0, 0, 0, 4),
        };

        _hint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            ForeColor = Color.FromArgb(120, 53, 15),
            Margin = new Padding(0, 0, 0, 0),
        };

        var close = new Button { Text = "Закрыть", AutoSize = true, Height = 32, Anchor = AnchorStyles.Right };
        close.Click += (_, _) => Close();

        var right = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
        };
        right.Controls.Add(_addresses);
        right.Controls.Add(_url);
        right.Controls.Add(buttons);
        right.Controls.Add(_paired);
        right.Controls.Add(_hint);

        root.Controls.Add(title, 0, 0);
        root.Controls.Add(subtitle, 0, 1);
        root.Controls.Add(_qr, 0, 2);
        root.Controls.Add(right, 0, 3);
        var spacer = new Panel { Dock = DockStyle.Fill };
        root.Controls.Add(spacer, 0, 4);
        var footer = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill,
            AutoSize = true,
        };
        footer.Controls.Add(close);
        root.Controls.Add(footer, 0, 5);

        Controls.Add(root);

        _app.Config.Changed += OnConfigChanged;
        _app.Server.StateChanged += OnServerStateChanged;
        FormClosed += (_, _) =>
        {
            _app.Config.Changed -= OnConfigChanged;
            _app.Server.StateChanged -= OnServerStateChanged;
        };

        LoadAddresses();
        UpdateQr();
        UpdatePaired();
        UpdateHint();
    }

    private void OnConfigChanged(ZnakScanBridge.Core.AppConfig cfg)
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        BeginInvoke(() =>
        {
            UpdateQr(force: true);
            UpdatePaired();
            UpdateHint();
        });
    }

    private void OnServerStateChanged()
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        BeginInvoke(UpdateHint);
    }

    private void LoadAddresses()
    {
        _updating = true;
        _addresses.Items.Clear();
        var addresses = LanAddresses.GetLanAddresses();
        if (addresses.Count == 0)
            _addresses.Items.Add(new AddressItem("127.0.0.1", "только этот ПК"));
        else
            foreach (var address in addresses)
                _addresses.Items.Add(new AddressItem(address.Address, address.InterfaceName));

        var cfg = _app.Config.Current;
        var preferred = cfg.LastAddress;
        var index = 0;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            for (var i = 0; i < _addresses.Items.Count; i++)
            {
                if (_addresses.Items[i] is AddressItem item &&
                    string.Equals(item.Address, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
        }
        _addresses.SelectedIndex = index;
        _updating = false;
    }

    private void UpdateQr(bool force = false)
    {
        var cfg = _app.Config.Current;
        var host = (_addresses.SelectedItem as AddressItem)?.Address ?? LanAddresses.PrimaryHost();
        var url = LanAddresses.BuildPairUrl(host, cfg.Port, cfg.Token);
        if (!force && string.Equals(url, _renderedUrl, StringComparison.Ordinal))
            return;

        _renderedUrl = url;
        _url.Text = url;
        var old = _qr.Image;
        try
        {
            _qr.Image = QrImage.Create(url, 8);
        }
        catch
        {
            _qr.Image = null;
        }
        old?.Dispose();
    }

    private void UpdatePaired()
    {
        var cfg = _app.Config.Current;
        if (cfg.PairedDevices.Count == 0)
        {
            _paired.Text = "Телефон ещё не сопряжён.";
        }
        else
        {
            var last = cfg.PairedDevices.OrderByDescending(d => d.PairedAt).First();
            _paired.Text = $"Сопряжено устройств: {cfg.PairedDevices.Count}. Последнее: {last.Name} " +
                           $"({last.PairedAt.ToLocalTime():dd.MM HH:mm}).";
        }
    }

    private void UpdateHint()
    {
        if (_app.Server.LanMode)
        {
            _hint.Text = "Если камера не открывает ссылку — включите в телефоне Wi-Fi и проверьте, что сеть отмечена как «Частная».";
            _hint.ForeColor = Color.FromArgb(71, 85, 105);
        }
        else
        {
            _hint.Text = "Сейчас Bridge доступен только с этого компьютера. Нажмите «Разрешить сетевой доступ» в главном окне — " +
                         "после этого QR начнёт работать для телефона.";
            _hint.ForeColor = Color.FromArgb(180, 83, 9);
        }
    }

    private void CopyUrl()
    {
        try
        {
            Clipboard.SetText(_url.Text);
        }
        catch { /* clipboard busy */ }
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
        catch { /* ignore */ }
    }

    private sealed record AddressItem(string Address, string InterfaceName)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(InterfaceName)
            ? Address
            : $"{Address} · {InterfaceName}";
    }
}
