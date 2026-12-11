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
    private System.Windows.Forms.Timer? _autoExitTimer;
    private System.Windows.Forms.Timer? _screenshotTimer;

    private MainForm? _main;
    private JournalForm? _journal;
    private bool _exiting;
    private bool _trayNoticeShown;
    private string? _announcedUpdateVersion;
    private string? _balloonTarget;
    /// <summary>Запуск elevated-помощника после закрытия трея и освобождения порта.</summary>
    private Action? _postExitAction;

    /// <summary>Set when the exe was replaced on exit; Program starts the new build afterwards.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>True when the restart follows an installed update (not a portable switch).</summary>
    public bool RestartIsUpdate { get; private set; }

    /// <summary>Command line for the restarted instance (null = keep the current one).</summary>
    public string[]? RestartArguments { get; private set; }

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
            Text = AppInfo.Title,
            Visible = true,
        };
        _menu = new ContextMenuStrip { ShowImageMargin = false };
        _menu.Opening += (_, _) => BuildMenu();
        _tray.ContextMenuStrip = _menu;
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) => OnBalloonClicked();

        _app.PackagesChanged += OnPackagesChanged;
        _app.Operations.Added += OnOperationAdded;
        _app.Server.StateChanged += OnServerStateChanged;
        _app.Relay.StatusChanged += OnRelayStatusChanged;
        _app.UpdateStateChanged += OnUpdateStateChanged;
        _app.RestartRequested += OnRestartRequested;
        _app.Updates.IdleApplyReady += OnIdleApplyReady;

        try
        {
            _app.Start();
        }
        catch (Exception ex)
        {
            _app.Log.Error("Не удалось запустить Bridge", ex);
            MessageBox.Show(
                "Не удалось запустить " + AppInfo.Title + ":\n\n" + Program.DescribeError(ex) +
                "\n\nПодробности: " + Path.Combine(_app.Config.LogDir, "bridge-*.log"),
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        UpdateTray();
        StartShowListener();
        SendToIntegration.Ensure(_app.Config.Current.ExplorerSendTo,
            Environment.ProcessPath ?? Application.ExecutablePath, _app.Log);

        var showOnStart = !cli.Minimized &&
                          (_app.Config.Current.ShowWindowOnStart || app.FirstRun);
        if (showOnStart)
            ShowMain();

        ShowStartupNotifications();
        AnnounceUpdateIfReady();
        NotifyRecentCrash();
        StartAutoExitTimer();
        ShowMenuForScreenshot();
    }

    /// <summary>
    /// ZNAKSCAN_UI_TRAY_MENU=&lt;png path&gt; (or "1" for %TEMP%\znakscan-tray-menu.png)
    /// renders the tray menu into a PNG for docs/UI tests.
    /// </summary>
    private void ShowMenuForScreenshot()
    {
        var raw = Environment.GetEnvironmentVariable("ZNAKSCAN_UI_TRAY_MENU");
        if (string.IsNullOrWhiteSpace(raw))
            return;
        var path = string.Equals(raw, "1", StringComparison.Ordinal)
            ? Path.Combine(Path.GetTempPath(), "znakscan-tray-menu.png")
            : raw;

        var timer = new System.Windows.Forms.Timer { Interval = 1200 };
        _screenshotTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _screenshotTimer = null;
            try
            {
                _menu.AutoClose = false;
                _menu.Show(new Point(320, 240));
                _menu.Refresh();
                UiScreenshot.SaveControl(_menu, path);
                _app.Log.Info($"Tray: screenshot menu saved to {path}, items={_menu.Items.Count}.");
            }
            catch (Exception ex)
            {
                _app.Log.Error("Tray: не удалось сохранить меню для скриншота", ex);
            }
            finally
            {
                try { _menu.Close(); } catch { /* screenshot hook */ }
            }
        };
        timer.Start();
    }

    /// <summary>--run-seconds in GUI mode: exit through the normal path (applies a pending update).</summary>
    private void StartAutoExitTimer()
    {
        if (_cli.RunSeconds is not { } seconds)
            return;

        var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, seconds) * 1000 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _autoExitTimer = null;
            _app.Log.Info($"Автовыход через {seconds} с (--run-seconds).");
            ExitApp();
        };
        _autoExitTimer = timer;
        timer.Start();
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
        if (string.Equals(Environment.GetEnvironmentVariable("ZNAKSCAN_UI_TRAY_MENU"), "1",
                StringComparison.Ordinal))
            return;

        var cfg = _app.Config.Current;

        if (!_app.Server.IsRunning)
        {
            ShowBalloon(AppInfo.Title,
                "Сервер не запущен. Откройте окно программы и проверьте журнал.",
                ToolTipIcon.Error, NotificationKind.Errors);
            return;
        }

        if (!_app.Server.LanMode)
        {
            ShowBalloon("Телефон не подключится",
                "Разрешите доступ по локальной сети в окне программы (один раз, нужны права администратора).",
                ToolTipIcon.Warning, NotificationKind.PhoneConnection);
        }
        else if (cfg.PairedDevices.Count == 0)
        {
            ShowBalloon("Сопрягите телефон",
                "Откройте «Показать QR» и отсканируйте код камерой телефона.",
                ToolTipIcon.Info, NotificationKind.PhoneConnection);
        }

        var pending = _app.Tasks.GetTasks(PackageStatus.Pending);
        if (pending.Count > 0)
        {
            ShowBalloon("В очереди задания",
                $"Ожидают обработки: {pending.Count}. Откройте окно программы, чтобы увидеть список.",
                ToolTipIcon.Info, NotificationKind.NewTasks);
        }
    }

    private void OnUpdateStateChanged()
    {
        if (_exiting)
            return;
        try { _invoker.BeginInvoke(() => { UpdateTray(); AnnounceUpdateIfReady(); }); } catch { /* shutting down */ }
    }

    private void AnnounceUpdateIfReady()
    {
        if (_exiting)
            return;

        var state = _app.Updates.State;
        if (state.Status != UpdateStatus.Ready || string.IsNullOrWhiteSpace(state.Version))
            return;
        if (string.Equals(_announcedUpdateVersion, state.Version, StringComparison.Ordinal))
            return;

        _announcedUpdateVersion = state.Version;
        ShowBalloon($"Доступно обновление {state.Version}",
            $"Установится автоматически, когда не идёт обмен с телефонами (или при закрытии {AppInfo.Title}).",
            ToolTipIcon.Info, NotificationKind.Updates);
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
                ShowNewPackageBalloon(change);
            });
        }
        catch { /* shutting down */ }
    }

    private void OnOperationAdded(OperationEntry entry)
    {
        if (_exiting)
            return;
        try
        {
            _invoker.BeginInvoke(() =>
            {
                switch (entry.Kind)
                {
                    case "pair":
                        ShowBalloon("Телефон подключён",
                            string.IsNullOrWhiteSpace(entry.Device) ? entry.Detail : entry.Device!,
                            ToolTipIcon.Info, NotificationKind.PhoneConnection);
                        break;

                    case "result.save":
                        ShowBalloon("Результат сохранён", entry.Detail, ToolTipIcon.Info,
                            NotificationKind.ResultsAndFiles, entry.Path);
                        break;

                    case "upload":
                        ShowBalloon("Файл с телефона", entry.Detail, ToolTipIcon.Info,
                            NotificationKind.ResultsAndFiles, entry.Path);
                        break;

                    case "relay.result":
                        ShowBalloon("Результат из интернета", entry.Detail, ToolTipIcon.Info,
                            NotificationKind.ResultsAndFiles, entry.Path);
                        break;

                    case "relay.error":
                        ShowBalloon("Интернет-режим", entry.Detail, ToolTipIcon.Warning,
                            NotificationKind.Errors);
                        break;

                    case "task.release":
                        ShowBalloon("Задание освобождено",
                            string.IsNullOrWhiteSpace(entry.Device)
                                ? entry.Detail
                                : $"{entry.Detail} · {entry.Device}",
                            ToolTipIcon.Info, NotificationKind.Queue);
                        break;
                }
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

    private void OnRelayStatusChanged()
    {
        if (_exiting)
            return;
        try { _invoker.BeginInvoke(UpdateTray); } catch { /* shutting down */ }
    }

    private void ShowNewPackageBalloon(PackageChange change)
    {
        var pending = _app.Tasks.GetTasks(PackageStatus.Pending);
        var latest = pending.OrderByDescending(t => t.CreatedAt).FirstOrDefault();
        var title = change.AddedPending.Count > 1
            ? $"Новые задания: {change.AddedPending.Count}"
            : "Новое задание";
        var text = latest?.File ?? $"В очереди: {change.PendingCount}";
        if (change.PendingCount > 1)
            text += $" · в очереди {change.PendingCount}";
        ShowBalloon(title, text, ToolTipIcon.Info, NotificationKind.NewTasks,
            _app.Config.Current.InDir);
    }

    private void OnBalloonClicked()
    {
        var target = _balloonTarget;
        _balloonTarget = null;

        // File notifications open Explorer; no main-window switch, so the focus stays
        // on the selected file. Other notifications keep the old "show window" behavior.
        if (!string.IsNullOrWhiteSpace(target) &&
            ExplorerSelect.TryOpen(target, _app.Config.Current.ProcessedDir))
            return;

        ShowMain();
    }

    private void ShowBalloon(string title, string text, ToolTipIcon icon, NotificationKind kind,
        string? targetPath = null)
    {
        if (_exiting)
            return;
        // User settings switch off popups only: the journal, tray counters and the
        // menu are updated by the callers regardless of this decision.
        if (!_app.Config.Current.Notifications.Allows(kind))
        {
            _app.Log.Info($"Всплывающее уведомление «{title}» пропущено: тип {kind} отключён в настройках.");
            return;
        }
        _balloonTarget = targetPath;
        try
        {
            if (text.Length > 250)
                text = text[..250];
            _tray.ShowBalloonTip(6000, title, text, icon);
        }
        catch { _balloonTarget = null; /* tray must not throw */ }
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
            var relay = _app.Relay.Status;
            var relaySuffix = relay.State switch
            {
                RelayState.Connected => " · relay",
                RelayState.WaitingPhone or RelayState.Starting => " · relay…",
                RelayState.Error => " · relay!",
                _ => "",
            };
            var update = _app.Updates.State;
            var updateSuffix = update.Status is UpdateStatus.Ready or UpdateStatus.Available or UpdateStatus.Downloading
                ? " · обновление"
                : "";

            _tray.Text = BuildTrayText(
                _app.Server.IsRunning,
                _app.Server.LanMode,
                cfg.Port,
                primary,
                pendingCount,
                relaySuffix,
                updateSuffix);

            if (_menu.Visible)
                BuildMenu();
        }
        catch { /* tray must not throw */ }
    }

    /// <summary>
    /// Tray tooltip. Windows shows ~63 characters, so the address (and then the
    /// update hint) is dropped before the program name would be cut.
    /// </summary>
    internal static string BuildTrayText(bool running, bool lanMode, int port, string? primary,
        int pendingCount, string relaySuffix, string updateSuffix)
    {
        string text;
        if (!running)
            text = $"{AppInfo.Title} · порт {port} · остановлен{relaySuffix}{updateSuffix}";
        else if (lanMode)
            text = $"{AppInfo.Title} · порт {port} · {primary ?? "LAN"} · ожидают {pendingCount}{relaySuffix}{updateSuffix}";
        else
            text = $"{AppInfo.Title} · порт {port} · localhost · ожидают {pendingCount}{relaySuffix}{updateSuffix}";

        if (text.Length > 63)
            text = running
                ? $"{AppInfo.Title} · порт {port} · ожидают {pendingCount}{relaySuffix}"
                : $"{AppInfo.Title} · порт {port} · остановлен{relaySuffix}";
        if (text.Length > 63)
            text = text[..63];
        return text;
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var tasks = _app.Tasks.GetTasks();
        var pendingCount = tasks.Count(t => t.Status == PackageStatus.Pending && !t.ResultReceived);
        var claimedCount = tasks.Count(t => t.Status == PackageStatus.Claimed);

        var queue = new ToolStripMenuItem
        {
            Text = $"Ожидают: {pendingCount} · в работе: {claimedCount}",
            Enabled = false,
        };
        _menu.Items.Add(queue);

        var relay = _app.Relay.Status;
        var relayText = relay.State switch
        {
            RelayState.Disabled => "Интернет-режим: выключен",
            RelayState.Starting => "Интернет-режим: подключение…",
            RelayState.WaitingPhone => relay.Sparse
                ? "Интернет-режим: ждёт (экономный режим)"
                : "Интернет-режим: подключён, ждёт телефон",
            RelayState.Connected => relay.Sparse
                ? "Интернет-режим: подключён (экономный режим)"
                : "Интернет-режим: подключён",
            RelayState.Expired => "Интернет-режим: сессия истекла",
            _ => "Интернет-режим: нет связи",
        };
        _menu.Items.Add(new ToolStripMenuItem { Text = relayText, Enabled = false });
        _menu.Items.Add(new ToolStripMenuItem("Открыть окно", null, (_, _) => ShowMain()));
        _menu.Items.Add(new ToolStripMenuItem("Ключ для 1С…", null, (_, _) =>
        {
            ShowMain();
            _main?.ShowScanKeySection();
        }));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitApp()));
    }

    /// <summary>One balloon per launch when the previous run left a crash record.</summary>
    private void NotifyRecentCrash()
    {
        try
        {
            if (Diagnostics.RecentCrash(_app.Config.LogDir, TimeSpan.FromHours(24)) is null)
                return;
            ShowBalloon(
                AppInfo.Title,
                "Прошлый запуск завершился ошибкой. Окно программы → «Настройки» → «Отчёт об ошибке…».",
                ToolTipIcon.Warning, NotificationKind.Errors);
        }
        catch
        {
            // A balloon is a hint, never a reason to fail.
        }
    }

    private void ToggleAutostart()
    {
        var enabled = !_app.Config.Current.Autostart;
        try
        {
            Autostart.SetEnabled(enabled, DataDirectory.StartupArguments(_app.DataLocation));
            _app.Config.Update(c => c.Autostart = enabled);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось изменить автозапуск: {ex.Message}",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        UpdateTray();
    }

    private void ToggleShowOnStart()
    {
        var enabled = !_app.Config.Current.ShowWindowOnStart;
        _app.Config.Update(c => c.ShowWindowOnStart = enabled);
        UpdateTray();
    }

    private void ReleaseTaskFromTray(string id)
    {
        var task = _app.Tasks.GetTaskView(id);
        if (task is null || task.Status != PackageStatus.Claimed || task.ResultReceived)
            return;

        var answer = MessageBox.Show(
            $"Освободить задание «{task.File}»?\n\nЗахват будет снят, и пакет снова появится у телефонов.",
            AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;

        var outcome = _app.Tasks.Release(id);
        switch (outcome.Status)
        {
            case ReleaseStatus.Ok:
                _app.Operations.Add("task.release", task.File, "ПК", true, outcome.PreviousClaim ?? "ПК");
                break;
            case ReleaseStatus.AlreadyPending:
                MessageBox.Show("Задание уже свободно.", AppInfo.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            case ReleaseStatus.ResultReceived:
                MessageBox.Show("По заданию уже получен результат. Завершите обработку (ack).",
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            default:
                MessageBox.Show(outcome.Message ?? "Не удалось освободить задание.",
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
        }
        UpdateTray();
    }

    private void ShowJournal()
    {
        if (_exiting)
            return;

        if (_journal is null || _journal.IsDisposed)
        {
            _journal = new JournalForm(_app);
            _journal.FormClosed += (_, _) => _journal = null;
        }

        if (!_journal.Visible)
            _journal.Show();
        _journal.Activate();
        _journal.BringToFront();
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
            _main.HiddenToTray += OnMainHiddenToTray;
            _main.ExitRequested += OnMainExitRequested;
            _main.ServiceRequested += OnServiceRequested;
            _main.FormClosed += (_, _) =>
            {
                _main = null;
                _app.Updates.ArmIdleApply();
            };
        }

        if (!_main.Visible)
            _main.Show();
        if (_main.WindowState == FormWindowState.Minimized)
            _main.WindowState = FormWindowState.Normal;
        _main.Activate();
        _main.BringToFront();
    }

    private void OnMainHiddenToTray()
    {
        // The window is out of the way again: a pending update may now install
        // even if it was skipped while the user was looking at the window.
        _app.Updates.ArmIdleApply();

        if (_trayNoticeShown || _exiting)
            return;
        _trayNoticeShown = true;
        ShowBalloon(AppInfo.Title,
            "Окно скрыто в область уведомлений. Программа продолжает работать в фоне; " +
            "новые задания появятся в уведомлениях.",
            ToolTipIcon.Info, NotificationKind.SystemHints);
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

    private void OnMainExitRequested() => ExitApp(confirmUnfinished: false);

    /// <summary>
    /// Кнопка «Установить/удалить службу»: сначала закрываем трей (Dispose
    /// освобождает порт 8737 и блокировку папки данных), затем запускаем elevated
    /// помощник. UAC-запрос появляется уже после закрытия окна — так служба не
    /// конфликтует с текущим экземпляром за порт.
    /// </summary>
    private void OnServiceRequested(BridgeServiceAction action)
    {
        if (_exiting)
            return;

        _postExitAction = () =>
        {
            if (ServiceInstaller.LaunchElevated(action, out var error))
                return;

            try
            {
                MessageBox.Show(
                    "Служба не установлена: " + error + ".\n\n" +
                    "Системные настройки не изменены. Запустите МОСТ снова, чтобы вернуться " +
                    "к обычному режиму, и повторите установку при необходимости.",
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { /* сеанс уже завершается */ }
        };

        ExitApp(confirmUnfinished: false);
    }

    private void ExitApp() => ExitApp(confirmUnfinished: true);

    /// <summary>Portable switch / explicit restart: keep the new arguments and exit.</summary>
    private void OnRestartRequested()
    {
        RestartIsUpdate = false;
        RestartArguments = _app.PendingRestartArguments;
        RestartRequested = true;
        ExitApp(confirmUnfinished: true);
        if (!_exiting)
        {
            // The user cancelled the exit dialog: do not restart later.
            RestartRequested = false;
            RestartIsUpdate = false;
            RestartArguments = null;
        }
    }

    /// <summary>
    /// The updater downloaded an update and the phone exchange stayed idle for the
    /// grace period. Install it now when the window is not in the user's face.
    /// </summary>
    private void OnIdleApplyReady(UpdateState state)
    {
        if (_exiting)
            return;
        try
        {
            _invoker.BeginInvoke(new Action(() => ApplyIdleUpdate(state)));
        }
        catch
        {
            // The invoker is gone: the app is already shutting down.
        }
    }

    private void ApplyIdleUpdate(UpdateState state)
    {
        if (_exiting)
            return;
        if (_app.Updates.State.Status != UpdateStatus.Ready)
            return;
        if (_main is { IsDisposed: false, Visible: true })
        {
            // The user is working in the window: the update installs on close,
            // and ArmIdleApply re-arms the check when the window hides again.
            return;
        }

        _app.Log.Info($"Обновления: {state.Version} устанавливаю автоматически — обмен с телефонами не идёт.");
        ExitApp(confirmUnfinished: false);
    }

    private void ExitApp(bool confirmUnfinished)
    {
        if (_exiting)
            return;
        if (confirmUnfinished && _app.HasUnfinishedWork())
        {
            using var dialog = new CloseChoiceForm();
            if (_main is { IsDisposed: false, Visible: true })
                dialog.ShowDialog(_main);
            else
                dialog.ShowDialog();

            // "Свернуть и продолжить" and "Отмена" both keep the app running.
            if (dialog.Choice != CloseChoice.Exit)
                return;
        }

        _exiting = true;

        _app.Log.Info("Выход из приложения.");
        try { _stopEvent.Set(); } catch { /* ignore */ }
        try { if (_journal is { IsDisposed: false }) _journal.Close(); } catch { /* ignore */ }
        try { _main?.CloseForExit(); } catch { /* ignore */ }

        // При установке службы exe не подменяем: установщик сам запустит службу,
        // а обновление применится при её штатной остановке.
        if (_postExitAction is null)
            ApplyPendingUpdateOnExit();

        _tray.Visible = false;
        _tray.Dispose();
        _app.Dispose();
        RunPostExitAction();
        ExitThread();
    }

    /// <summary>Запуск UAC-помощника уже после освобождения порта и папки данных.</summary>
    private void RunPostExitAction()
    {
        var action = _postExitAction;
        _postExitAction = null;
        if (action is null)
            return;

        try
        {
            action();
        }
        catch (Exception ex)
        {
            Program.LogLifecycle("Не удалось запустить elevated-помощник службы", ex);
            try
            {
                MessageBox.Show("Не удалось запустить помощник службы: " + ex.Message,
                    AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { /* сеанс уже завершается */ }
        }
    }

    /// <summary>
    /// Replaces the exe only after the last transfer has finished. Postponed (never
    /// forced) when data is still moving or the file is locked.
    /// </summary>
    private void ApplyPendingUpdateOnExit()
    {
        UpdateApplyResult result;
        try
        {
            result = _app.Updates.TryApplyOnExit();
        }
        catch (Exception ex)
        {
            _app.Log.Error("Обновления: ошибка применения при выходе", ex);
            return;
        }

        switch (result.Status)
        {
            case UpdateApplyStatus.Ok:
                RestartRequested = true;
                RestartIsUpdate = true;
                _app.Log.Info($"Обновление {result.Version} установлено; новая версия будет запущена после выхода.");
                break;

            case UpdateApplyStatus.Deferred:
                _app.Log.Info($"Обновление {result.Version ?? ""}: {result.Message}");
                break;

            case UpdateApplyStatus.Failed:
                try
                {
                    _app.Errors.ReportMessage(
                        $"Не удалось установить обновление {result.Version}: {result.Message}",
                        null, "update", "apply-on-exit");
                    MessageBox.Show(
                        $"Не удалось установить обновление {result.Version}:\n\n{result.Message}\n\n" +
                        "Обновление останется до следующего раза: закройте программу и запустите снова.",
                        AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch { /* exiting anyway */ }
                break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exiting = true;
            try { _stopEvent.Set(); } catch { /* ignore */ }
            try { _autoExitTimer?.Dispose(); } catch { /* ignore */ }
            _app.PackagesChanged -= OnPackagesChanged;
            _app.Operations.Added -= OnOperationAdded;
            _app.Server.StateChanged -= OnServerStateChanged;
            _app.Relay.StatusChanged -= OnRelayStatusChanged;
            _app.UpdateStateChanged -= OnUpdateStateChanged;
            _app.RestartRequested -= OnRestartRequested;
            _app.Updates.IdleApplyReady -= OnIdleApplyReady;
            _tray.Dispose();
            _invoker.Dispose();
            _stopEvent.Dispose();
        }
        base.Dispose(disposing);
    }
}
