using System.Drawing;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Last 50 operations: time, event, file/detail and device. No code contents, no token.
/// </summary>
internal sealed class JournalForm : DpiForm
{
    private readonly AppBootstrap _app;
    private readonly ListView _list;
    private readonly System.Windows.Forms.Timer _timer;
    private string _signature = "";

    public JournalForm(AppBootstrap app)
    {
        _app = app;
        Text = $"Журнал · {AppInfo.Title}";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        ClientSize = new Size(900, 540);
        MinimumSize = new Size(720, 420);
        BackColor = Color.FromArgb(245, 247, 251);
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(12),
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        _list = new ListView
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
        _list.Columns.Add("Дата и время", 132);
        _list.Columns.Add("Событие", 150);
        _list.Columns.Add("Файл / детали", 380);
        _list.Columns.Add("Устройство", 240);
        _list.Resize += (_, _) => LayoutColumns();
        root.Controls.Add(_list, 0, 0);

        var note = new Label
        {
            Text = "Последние 50 операций. Без содержимого кодов и токена.",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        root.Controls.Add(note, 0, 1);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var close = new Button { Text = "Закрыть", AutoSize = true, Height = 30 };
        close.Click += (_, _) => Close();
        var openFolder = new Button { Text = "Папка журналов", AutoSize = true, Height = 30 };
        openFolder.Click += (_, _) => OpenFolder(_app.Log.Directory);
        var refresh = new Button { Text = "Обновить", AutoSize = true, Height = 30 };
        refresh.Click += (_, _) => RefreshList(force: true);
        buttons.Controls.Add(close);
        buttons.Controls.Add(openFolder);
        buttons.Controls.Add(refresh);
        root.Controls.Add(buttons, 0, 2);

        Controls.Add(root);

        _timer = new System.Windows.Forms.Timer { Interval = 1500 };
        _timer.Tick += (_, _) => RefreshList();
        Shown += (_, _) =>
        {
            LayoutColumns();
            RefreshList(force: true);
            _timer.Start();
        };
        FormClosed += (_, _) =>
        {
            _timer.Dispose();
            _app.Operations.Added -= OnOperationAdded;
        };

        _app.Operations.Added += OnOperationAdded;
    }

    private void OnOperationAdded(OperationEntry entry)
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try { BeginInvoke(() => RefreshList()); } catch { /* shutting down */ }
    }

    private void LayoutColumns()
    {
        if (_list.Columns.Count != 4)
            return;
        var width = Math.Max(400, _list.ClientSize.Width - 4);
        _list.Columns[0].Width = Math.Max(132, (int)(width * 0.16));
        _list.Columns[1].Width = (int)(width * 0.18);
        _list.Columns[3].Width = (int)(width * 0.27);
        _list.Columns[2].Width = Math.Max(160, width - _list.Columns[0].Width -
                                                _list.Columns[1].Width - _list.Columns[3].Width);
    }

    private void RefreshList(bool force = false)
    {        if (!IsHandleCreated || IsDisposed)
            return;

        var entries = _app.Operations.Snapshot(50);
        var signature = entries.Count == 0
            ? "0"
            : string.Join("|", entries.Select(e => $"{e.Time:O}:{e.Kind}:{e.Detail}:{e.Device}"));
        if (!force && signature == _signature)
            return;

        _signature = signature;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var entry in entries)
            {
                var item = new ListViewItem(entry.Time.ToLocalTime().ToString("dd.MM.yy HH:mm:ss")) { Tag = entry };
                item.SubItems.Add(UiText.KindLabel(entry.Kind));
                item.SubItems.Add(entry.Detail);

                var device = entry.Device;
                if (!string.IsNullOrWhiteSpace(entry.Ip) && entry.Ip != "?")
                    device = string.IsNullOrWhiteSpace(device) ? entry.Ip : $"{device} · {entry.Ip}";
                item.SubItems.Add(device ?? "");

                item.ForeColor = entry.Ok ? Color.FromArgb(30, 41, 59) : Color.FromArgb(185, 28, 28);
                _list.Items.Add(item);
            }
        }
        finally
        {
            _list.EndUpdate();
        }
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
}
