namespace ZnakScanBridge.Core;

public sealed record UpdateInstallResult(bool Ok, bool Restored, string Message, string? BackupPath);

/// <summary>
/// In-place swap of the running exe. Windows allows renaming a running image, so the
/// sequence is: current → "ZnakScanBridge.exe.old", new file → current. The backup is
/// removed on the next start; if the second move fails the backup is moved back.
/// </summary>
public static class UpdateInstaller
{
    public static string BackupPathFor(string exePath) => exePath + UpdateDefaults.BackupSuffix;

    public static UpdateInstallResult Apply(string targetExe, string newExe)
    {
        var backup = BackupPathFor(targetExe);

        if (string.IsNullOrWhiteSpace(targetExe) || string.IsNullOrWhiteSpace(newExe))
            return new UpdateInstallResult(false, false, "Не задан путь к exe.", null);
        if (!File.Exists(newExe))
            return new UpdateInstallResult(false, false, "Скачанный файл обновления не найден.", null);

        try
        {
            if (string.Equals(Path.GetFullPath(targetExe), Path.GetFullPath(newExe), StringComparison.OrdinalIgnoreCase))
                return new UpdateInstallResult(false, false, "Файл обновления совпадает с текущим exe.", null);

            if (!File.Exists(targetExe))
                return new UpdateInstallResult(false, false, $"Текущий exe не найден: {Path.GetFileName(targetExe)}.", null);

            var directory = Path.GetDirectoryName(Path.GetFullPath(targetExe));
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            // A previous backup may survive (e.g. last swap removed the installer
            // before it could clean up). It is no longer needed.
            if (File.Exists(backup))
                File.Delete(backup);

            File.Move(targetExe, backup);

            try
            {
                File.Move(newExe, targetExe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var restored = TryRestore(backup, targetExe);
                return new UpdateInstallResult(
                    false,
                    restored,
                    restored
                        ? $"Не удалось заменить exe: {ex.Message}"
                        : $"Не удалось заменить exe и вернуть прежний файл: {ex.Message}",
                    backup);
            }

            return new UpdateInstallResult(
                true,
                false,
                $"Обновление установлено (прежний файл: {Path.GetFileName(backup)}).",
                backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing was replaced (rename of the current exe failed): keep the
            // pending update so the next start can retry.
            return new UpdateInstallResult(false, false,
                $"Не удалось переименовать {Path.GetFileName(targetExe)}: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Restores the backup over the current exe after an unconfirmed new build.
    /// The running image is renamed aside (Windows allows it) and removed on a
    /// later start when it is no longer locked.
    /// </summary>
    public static UpdateInstallResult RestoreBackup(string targetExe)
    {
        var backup = BackupPathFor(targetExe);
        if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(backup))
            return new UpdateInstallResult(false, false, "Резервная копия прежнего exe не найдена.", null);

        string? parked = null;
        try
        {
            if (File.Exists(targetExe))
            {
                parked = targetExe + ".failed-" + Guid.NewGuid().ToString("N")[..8];
                File.Move(targetExe, parked);
            }

            File.Move(backup, targetExe);
            if (parked is not null)
            {
                try { File.Delete(parked); } catch { /* running image: deleted on next start */ }
            }

            return new UpdateInstallResult(
                true,
                true,
                $"Восстановлен прежний exe {Path.GetFileName(targetExe)}.",
                backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (parked is not null && !File.Exists(targetExe))
            {
                try { File.Move(parked, targetExe); } catch { /* best effort rollback */ }
            }

            return new UpdateInstallResult(false, false,
                $"Не удалось восстановить прежний exe: {ex.Message}", backup);
        }
    }

    /// <summary>
    /// Deletes "*.exe.old" left by a previous update. Returns a log line or null.
    /// The caller must delete it only after the swapped build confirmed a good start.
    /// </summary>
    public static string? CleanupBackup(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return null;

        CleanupFailedImages(exePath);

        var backup = BackupPathFor(exePath);
        try
        {
            if (!File.Exists(backup))
                return null;
            File.Delete(backup);
            return $"Обновление: удалён прежний файл {Path.GetFileName(backup)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Обновление: не удалось удалить {Path.GetFileName(backup)} ({ex.Message}).";
        }
    }

    private static void CleanupFailedImages(string exePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;
            var pattern = Path.GetFileName(exePath) + ".failed-*";
            foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(file); } catch { /* still running or locked */ }
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private static bool TryRestore(string backup, string target)
    {
        try
        {
            if (!File.Exists(backup))
                return File.Exists(target);
            if (File.Exists(target))
                File.Delete(target);
            File.Move(backup, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
