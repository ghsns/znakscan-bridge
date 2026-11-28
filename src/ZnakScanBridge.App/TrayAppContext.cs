using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly AppBootstrap _app;
    private readonly CliOptions _cli;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly Control _invoker;
    private readonly EventWaitHandle _showEvent;
    private readonly ManualResetEvent _stopEvent = new(false);
    private Thread? _showThread;

    private MainForm? _main;
    private ToastForm? _toast;
    private bool _exiting;

    public TrayAppContext(AppBootstrap app, CliOptions cli, EventWaitHandle showEvent)
    {
        _app = app;
        _cli = cli;
        _showEvent = showEvent;

        _invoker = new Control();
        _invoker.CreateControl();

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Load(),
            Text = "ZnakScan Bridge",
            Visible = true,
        };
        _menu = new ContextMenuStrip { ShowImageMargin = false };
        _menu.Opening += (_, _) => BuildMenu();
        _tray.ContextMenuStrip = _menu;
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) => ShowMain();

        _app.PackagesChanged += OnPackagesChanged;
        _app.Server.StateChanged += OnServerStateChanged;

        try
        {
            _app.Start();
        }
        catch (Exception ex)
        {
            _app.Log.Error("Не удалось запустить Bridge", ex);
            MessageBox.Show(
                "Не удалось запустить ZnakScan Bridge:\n\n" + ex.Message +
                "\n\nПодробности: " + Path.Combine(_app.Config.LogDir, "bridge-*.log"),
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        UpdateTray();
        StartShowListener();

        if (!cli.Minimized)
            ShowMain();
        else if (app.FirstRun)
            ShowMain();

        ShowStartupNotifications();
    }

    private void StartShowListener()
    {
        _showThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, _stopEvent };
            while (true)
            {
                var index = WaitHandle.WaitAny(handles);
                if (index == 1)
                    break;
                try { _invoker.BeginInvoke(ShowMain); } catch { break; }
            }
        })
        {
            IsBackground = true,
            Name = "ZnakScanBridge.ShowWindow",
        };
        _showThread.Start();
    }

    private void ShowStartupNotifications()
    {
        var cfg = _app.Config.Current;

        if (!_app.Server.IsRunning)
        {
            _tray.ShowBalloonTip(8000, "ZnakScan Bridge",
                "Сервер не запущен. Откройте окно Bridge и проверьте журнал.",
                ToolTipIcon.Error);
            return;
        }

        if (!_app.Server.LanMode)
        {
            _tray.ShowBalloonTip(8000, "Телефон не подключится",
                "Разрешите доступ по локальной сети в окне Bridge (один раз, нужны права администратора).",
                ToolTipIcon.Warning);
        }
        else if (cfg.PairedDevices.Count == 0)
        {
            _tray.ShowBalloonTip(6000, "Сопрягите телефон",
                "Откройте «Показать QR» и отсканируйте код камерой телефона.",
                ToolTipIcon.Info);
        }

        var pending = _app.Tasks.GetTasks(PackageStatus.Pending);
        if (pending.Count > 0)
        {
            _tray.ShowBalloonTip(6000, "В очереди задания",
                $"Ожидают обработки: {pending.Count}. Откройте окно Bridge, чтобы увидеть список.",
                ToolTipIcon.Info);
        }
    }

    private void OnPackagesChanged(PackageChange change)
    {
        if (_exiting)
            return;
        try
        {
            _invoker.BeginInvoke(() =>
            {
                UpdateTray();
                if (change.FirstScan || change.AddedPending.Count == 0)
                    return;
                ShowNewPackageToast(change);
            });
        }
        catch { /* shutting down */ }
    }

    private void OnServerStateChanged()
    {
        if (_exiting)
            return;
        try { _invoker.BeginInvoke(UpdateTray); } catch { /* shutting down */ }
    }

    private void ShowNewPackageToast(PackageChange change)
    {
        var pending = _app.Tasks.GetTasks(PackageStatus.Pending);
        var latest = pending.OrderByDescending(t => t.CreatedAt).FirstOrDefault();
        var title = change.AddedPending.Count > 1
            ? $"Новых заданий: {change.AddedPending.Count}"
            : "Новое задание для телефона";
        var detail = latest is null
            ? $"Всего в очереди: {change.PendingCount}"
            : $"{latest.File} · {latest.Size:N0} Б · всего в очереди: {change.PendingCount}";
        var hint = "Нажмите, чтобы открыть Bridge. Текущее сканирование не прерывается.";

        if (_toast is { IsDisposed: false })
        {
            try { _toast.Close(); } catch { /* ignore */ }
        }

        _toast = new ToastForm(title, detail, hint, ShowMain);
        _toast.FormClosed += (_, _) => _toast = null;
        _toast.Show();
    }

    private void UpdateTray()
    {
        if (_exiting)
            return;

        try
        {
            var cfg = _app.Config.Current;
            var tasks = _app.Tasks.GetTasks();
            var pendingCount = tasks.Count(t => t.Status == PackageStatus.Pending && !t.ResultReceived);
            var claimedCount = tasks.Count(t => t.Status == PackageStatus.Claimed);
            var primary = LanAddresses.GetLanAddresses().FirstOrDefault()?.Address;

            string text;
            if (!_app.Server.IsRunning)
                text = "ZnakScan Bridge · сервер остановлен";
            else if (_app.Server.LanMode)
                text = $"ZnakScan Bridge · {primary ?? "LAN"}:{cfg.Port} · ждут {pendingCount}";
            else
                text = $"ZnakScan Bridge · localhost:{cfg.Port} · ждут {pendingCount}";

            if (text.Length > 63)
                text = text[..63];
            _tray.Text = text;

            if (_menu.Visible)
                BuildMenu();
        }
        catch { /* tray must not throw */ }
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var cfg = _app.Config.Current;
        var tasks = _app.Tasks.GetTasks();
        var pendingCount = tasks.Count(t => t.Status == PackageStatus.Pending && !t.ResultReceived);
        var claimedCount = tasks.Count(t => t.Status == PackageStatus.Claimed);
        var primary = LanAddresses.GetLanAddresses().FirstOrDefault()?.Address;

        var status = new ToolStripMenuItem
        {
            Text = !_app.Server.IsRunning
                ? "● Сервер остановлен"
                : _app.Server.LanMode
                    ? $"● Работает · {primary ?? "LAN"}:{cfg.Port} · LAN"
                    : $"● Работает · localhost:{cfg.Port} · только этот ПК",
            Enabled = false,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
        };
        _menu.Items.Add(status);

        var queue = new ToolStripMenuItem
        {
            Text = $"Ожидают: {pendingCount} · в работе: {claimedCount}",
            Enabled = false,
        };
        _menu.Items.Add(queue);
        _menu.Items.Add(new ToolStripSeparator());

        var open = new ToolStripMenuItem("Открыть окно", null, (_, _) => ShowMain());
        _menu.Items.Add(open);

        var qr = new ToolStripMenuItem("Показать QR", null, (_, _) => ShowQr());
        _menu.Items.Add(qr);

        var folders = new ToolStripMenuItem("Открыть папки");
        folders.DropDownItems.Add(new ToolStripMenuItem("In — входящие", null, (_, _) => OpenFolder(cfg.InDir)));
        folders.DropDownItems.Add(new ToolStripMenuItem("Out — результаты", null, (_, _) => OpenFolder(cfg.OutDir)));
        folders.DropDownItems.Add(new ToolStripMenuItem("Processed — обработанные", null, (_, _) => OpenFolder(cfg.ProcessedDir)));
        folders.DropDownItems.Add(new ToolStripSeparator());
        folders.DropDownItems.Add(new ToolStripMenuItem("Все папки", null, (_, _) =>
        {
            OpenFolder(cfg.InDir);
            OpenFolder(cfg.OutDir);
            OpenFolder(cfg.ProcessedDir);
        }));
        _menu.Items.Add(folders);

        var change = new ToolStripMenuItem("Сменить папку");
        change.DropDownItems.Add(new ToolStripMenuItem("In…", null, (_, _) => ChangeFolder("In")));
        change.DropDownItems.Add(new ToolStripMenuItem("Out…", null, (_, _) => ChangeFolder("Out")));
        change.DropDownItems.Add(new ToolStripMenuItem("Processed…", null, (_, _) => ChangeFolder("Processed")));
        _menu.Items.Add(change);

        var autostart = new ToolStripMenuItem("Автозапуск Windows")
        {
            Checked = cfg.Autostart,
            CheckOnClick = false,
        };
        autostart.Click += (_, _) => ToggleAutostart();
        _menu.Items.Add(autostart);

        if (!_app.Server.LanMode)
        {
            _menu.Items.Add(new ToolStripMenuItem("Разрешить доступ по локальной сети…", null, (_, _) =>
            {
                ShowMain();
                _main?.BeginInvoke(new Action(() => _main?.FocusNetworkButton()));
            }));
        }

        _menu.Items.Add(new ToolStripMenuItem("Открыть журнал", null, (_, _) => OpenFolder(_app.Log.Directory)));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitApp()));
    }

    private void ToggleAutostart()
    {
        var enabled = !_app.Config.Current.Autostart;
        try
        {
            Autostart.SetEnabled(enabled);
            _app.Config.Update(c => c.Autostart = enabled);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось изменить автозапуск: {ex.Message}",
                "ZnakScan Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        UpdateTray();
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
        if (dialog.ShowDialog() != DialogResult.OK)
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
        UpdateTray();
    }

    private void ShowMain()
    {
        if (_exiting)
            return;

        if (_main is null || _main.IsDisposed)
        {
            _main = new MainForm(_app);
            _main.FormClosed += (_, _) => _main = null;
        }

        if (!_main.Visible)
            _main.Show();
        if (_main.WindowState == FormWindowState.Minimized)
            _main.WindowState = FormWindowState.Normal;
        _main.Activate();
        _main.BringToFront();
    }

    private void ShowQr()
    {
        ShowMain();
        _main?.ShowQrWindow();
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch { /* ignore */ }
    }

    private void ExitApp()
    {
        if (_exiting)
            return;
        _exiting = true;

        try { _stopEvent.Set(); } catch { /* ignore */ }
        try { if (_toast is { IsDisposed: false }) _toast.Close(); } catch { /* ignore */ }
        try { _main?.CloseForExit(); } catch { /* ignore */ }
        _tray.Visible = false;
        _tray.Dispose();
        _app.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exiting = true;
            try { _stopEvent.Set(); } catch { /* ignore */ }
            _tray.Dispose();
            _invoker.Dispose();
            _stopEvent.Dispose();
        }
        base.Dispose(disposing);
    }
}
