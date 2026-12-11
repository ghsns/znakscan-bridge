using System.Runtime.InteropServices;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Хост службы Windows на голом P/Invoke: StartServiceCtrlDispatcherW,
/// RegisterServiceCtrlHandlerExW и SetServiceStatus. Пакетов NuGet нет, поэтому
/// ServiceBase не используется. Внутри — тот же headless-старт,
/// что и <c>--headless</c>; STOP/SHUTDOWN от SCM останавливают его штатно,
/// а скачанное обновление применяется в <see cref="AppBootstrap.RunService"/>.
/// Ни окна, ни трея, ни MessageBox здесь быть не может.
/// </summary>
internal static class WindowsServiceHost
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;

    private const int ServiceControlStop = 0x00000001;
    private const int ServiceControlInterrogate = 0x00000004;
    private const int ServiceControlShutdown = 0x00000005;
    private const int ErrorInvalidServiceControl = 1052;

    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;

    private const int ErrorFailedServiceControllerConnect = 1063;
    private const uint ErrorServiceSpecificError = 1066;

    /// <summary>SCM ждёт не дольше 30 с; оставляем запас на диспетчер.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(25);
    private const uint StopWaitHint = 25_000;

    private static readonly object StatusGate = new();
    private static readonly object LogGate = new();
    private static readonly ManualResetEvent StopRequestedEvent = new(false);
    private static readonly ManualResetEvent WorkDoneEvent = new(false);

    // Делегаты должны жить весь процесс: SCM держит указатели на них.
    private static ServiceMainDelegate? _serviceMain;
    private static ServiceControlHandlerDelegate? _serviceControlHandler;

    private static IntPtr _statusHandle;
    private static string _configPath = ServiceLayout.DefaultConfigPath;
    private static string _dataDir = ServiceLayout.DefaultDataDirectory;

    /// <summary>
    /// Точка входа процесса с <c>--service</c>. Блокируется в диспетчере SCM,
    /// пока служба не остановится. Возвращает 2, если процесс запущен не из SCM
    /// (например, вручную из консоли) или параметры некорректны.
    /// </summary>
    public static int Run(string[] args)
    {
        if (!ServiceCommandLine.TryParse(args, out var configPath, out var parseError))
        {
            WriteLog(parseError ?? "Служба: некорректные параметры.");
            return 2;
        }

        _configPath = configPath;
        _dataDir = Path.GetDirectoryName(configPath) ?? ServiceLayout.DefaultDataDirectory;
        WriteLog($"Служба: запуск, config={_configPath}");

        _serviceMain = ServiceMain;
        _serviceControlHandler = ServiceControlHandler;

        var table = new ServiceTableEntry[2];
        table[0].lpServiceName = ServiceLayout.ServiceName;
        table[0].lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMain);

        if (!StartServiceCtrlDispatcherW(table))
        {
            var win32 = Marshal.GetLastWin32Error();
            if (win32 == ErrorFailedServiceControllerConnect)
            {
                WriteLog("Служба: процесс запущен не диспетчером служб. " +
                         "Для ручной проверки используйте --headless; --service вызывает только sc.exe/SCM.");
            }
            else
            {
                WriteLog($"Служба: StartServiceCtrlDispatcherW не удался (Win32 {win32}).");
            }
            return 2;
        }

        return 0;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW(
            ServiceLayout.ServiceName, _serviceControlHandler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            WriteLog($"Служба: RegisterServiceCtrlHandlerExW не удался (Win32 {Marshal.GetLastWin32Error()}).");
            return;
        }

        SetStatus(ServiceStartPending, 0, 30_000);
        uint exitCode = 0;

        try
        {
            // Папка могла быть создана вручную (без установщика): закрываем ACL
            // на каждом старте, чтобы «Пользователи» не читали config.json.
            var acl = ServiceLayout.EnsureDataDirectory(_dataDir);
            WriteLog("Служба: " + acl.Message);
            if (!acl.Ok)
                WriteLog("Служба: ACL не применён, продолжаем с текущими правами папки.");

            using var guard = SingleInstanceGuard.Acquire(_dataDir);
            if (!guard.IsAcquired)
            {
                WriteLog($"Служба: папка данных {guard.DataDir} уже занята " +
                         $"({guard.Owner ?? "другим процессом"}).");
                SetStatus(ServiceStopped, 0, 0, exitCode: 1);
                return;
            }

            var cli = CliOptions.ForService(_configPath);
            using var app = new AppBootstrap(cli);

            var workerExit = 1;
            var worker = new Thread(() =>
            {
                try
                {
                    workerExit = app.RunService(
                        () => StopRequestedEvent.WaitOne(0),
                        MarkRunning);
                }
                catch (Exception ex)
                {
                    WriteLog("Служба: ошибка выполнения: " + ex);
                    workerExit = 1;
                }
                finally
                {
                    WorkDoneEvent.Set();
                }
            })
            {
                IsBackground = true,
                Name = "ZnakScanBridge.Service",
            };
            worker.Start();

            var signaled = WaitHandle.WaitAny(new WaitHandle[] { StopRequestedEvent, WorkDoneEvent });
            if (signaled == 0 && !WorkDoneEvent.WaitOne(StopTimeout))
            {
                // Штатная остановка не уложилась в лимит SCM: процесс завершится,
                // SCM увидит STOPPED с кодом ошибки и при необходимости перезапустит.
                WriteLog("Служба: остановка не завершилась за " +
                         $"{StopTimeout.TotalSeconds:0} с, завершаем процесс.");
                workerExit = 1;
            }

            exitCode = (uint)Math.Max(0, workerExit);
        }
        catch (Exception ex)
        {
            WriteLog("Служба: фатальная ошибка: " + ex);
            exitCode = 1;
        }

        SetStatus(ServiceStopped, 0, 0, exitCode: exitCode);
        WriteLog($"Служба: остановлена, код {exitCode}.");
    }

    /// <summary>Сообщает SCM SERVICE_RUNNING после успешного AppBootstrap.Start().</summary>
    private static void MarkRunning()
    {
        // STOP мог прийти во время загрузки config.json: не перетираем STOP_PENDING.
        if (StopRequestedEvent.WaitOne(0))
            return;

        SetStatus(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown, 0);
        WriteLog("Служба: RUNNING.");
    }

    private static int ServiceControlHandler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                StopRequestedEvent.Set();
                SetStatus(ServiceStopPending, 0, StopWaitHint);
                WriteLog(control == ServiceControlShutdown
                    ? "Служба: SHUTDOWN от SCM."
                    : "Служба: STOP от SCM.");
                return 0;

            case ServiceControlInterrogate:
                // SCM спрашивает состояние: SetServiceStatus уже актуален.
                return 0;

            default:
                return ErrorInvalidServiceControl;
        }
    }

    private static void SetStatus(
        uint state, uint acceptedControls, uint waitHint, uint checkpoint = 0, uint exitCode = 0)
    {
        if (_statusHandle == IntPtr.Zero)
            return;

        lock (StatusGate)
        {
            var status = new ServiceStatus
            {
                dwServiceType = ServiceWin32OwnProcess,
                dwCurrentState = state,
                dwControlsAccepted = acceptedControls,
                dwWin32ExitCode = exitCode == 0 ? 0 : ErrorServiceSpecificError,
                dwServiceSpecificExitCode = exitCode,
                dwCheckPoint = checkpoint,
                dwWaitHint = waitHint,
            };

            if (!SetServiceStatus(_statusHandle, ref status))
            {
                WriteLog($"Служба: SetServiceStatus({state}) не удался " +
                         $"(Win32 {Marshal.GetLastWin32Error()}).");
            }
        }
    }

    /// <summary>
    /// Журнал службы: &lt;папка данных&gt;\logs\service.log. Секретов и содержимого
    /// кодов здесь нет; до старта AppBootstrap это единственный журнал.
    /// </summary>
    private static void WriteLog(string message)
    {
        try
        {
            var dir = Path.Combine(_dataDir, "logs");
            Directory.CreateDirectory(dir);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} SERVICE {message}";
            lock (LogGate)
            {
                File.AppendAllText(Path.Combine(dir, "service.log"), line + Environment.NewLine);
            }
        }
        catch
        {
            // Журнал не должен мешать запуску/остановке службы.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpServiceName;

        public IntPtr lpServiceProc;
    }

    private delegate void ServiceMainDelegate(int argc, IntPtr argv);

    private delegate int ServiceControlHandlerDelegate(
        int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW(
        [In] ServiceTableEntry[] serviceStartTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(
        string serviceName, ServiceControlHandlerDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}
