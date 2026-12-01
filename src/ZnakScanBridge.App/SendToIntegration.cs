using System.Runtime.InteropServices;
using System.Text;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Adds «Отправить → ZnakScan» to the Explorer context menu for files. A shortcut
/// in the per-user SendTo folder is used instead of a shell verb: Windows 11 shows
/// it in the short modern menu, not behind «Показать дополнительные параметры».
/// Explorer appends the selected file paths to <c>--send-task</c>.
/// </summary>
internal static class SendToIntegration
{
    public const string ShortcutName = "ZnakScan.lnk";

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "SendTo");

    public static string ShortcutPath => Path.Combine(Folder, ShortcutName);

    public static bool IsInstalled => File.Exists(ShortcutPath);

    /// <summary>True when the shortcut exists and starts this very exe.</summary>
    public static bool PointsTo(string exePath) =>
        string.Equals(ReadTarget(ShortcutPath), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);

    public static bool Install(string exePath, out string? error) =>
        InstallInto(Folder, exePath, out error);

    public static bool Remove(out string? error) => RemoveFrom(Folder, out error);

    internal static bool InstallInto(string folder, string exePath, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(folder);
            var link = CreateLink();
            link.SetPath(exePath);
            link.SetArguments("--send-task");
            link.SetDescription("Отправить задание в ZnakScan");
            link.SetIconLocation(exePath, 0);
            link.SetWorkingDirectory(Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory);
            link.SetShowCmd(1); // SW_SHOWNORMAL
            ((IPersistFile)link).Save(Path.Combine(folder, ShortcutName), true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static bool RemoveFrom(string folder, out string? error)
    {
        error = null;
        try
        {
            var path = Path.Combine(folder, ShortcutName);
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static string? ReadTarget(string shortcutPath)
    {
        try
        {
            var link = Open(shortcutPath);
            var target = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            return target.ToString();
        }
        catch
        {
            return null;
        }
    }

    internal static string? ReadArguments(string shortcutPath)
    {
        try
        {
            var link = Open(shortcutPath);
            var args = new StringBuilder(1024);
            link.GetArguments(args, args.Capacity);
            return args.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps the shortcut in sync with the setting. A moved exe gets a fresh
    /// shortcut instead of a dead one.
    /// </summary>
    public static void Ensure(bool enabled, string exePath, BridgeLog log)
    {
        try
        {
            if (enabled)
            {
                if (PointsTo(exePath))
                    return;
                if (Install(exePath, out var error))
                    log.Info($"Проводник: добавлено «Отправить → ZnakScan» ({ShortcutPath}).");
                else
                    log.Warn($"Проводник: не удалось добавить пункт отправки: {error}");
                return;
            }

            if (!IsInstalled)
                return;

            if (Remove(out var removeError))
                log.Info("Проводник: пункт отправки убран (отключён в настройках).");
            else
                log.Warn($"Проводник: не удалось убрать пункт отправки: {removeError}");
        }
        catch (Exception ex)
        {
            log.Warn($"Проводник: ошибка настройки пункта отправки: {ex.Message}");
        }
    }

    private static IShellLinkW CreateLink() => (IShellLinkW)new ShellLinkCoClass();

    private static IShellLinkW Open(string shortcutPath)
    {
        var link = CreateLink();
        ((IPersistFile)link).Load(shortcutPath, 0); // STGM_READ
        return link;
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch,
            IntPtr pfd, uint fFlags);

        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);

        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath,
            int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);

        [PreserveSig]
        int IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);

        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            [MarshalAs(UnmanagedType.Bool)] bool fRemember);

        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);

        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
