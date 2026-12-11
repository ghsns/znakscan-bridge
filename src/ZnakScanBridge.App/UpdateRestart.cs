namespace ZnakScanBridge.App;

/// <summary>
/// Decides how the freshly installed exe is started after this process exits.
///
/// The running instance still owns the single-instance mutex, so starting the new exe
/// from here is useless: it sees <c>createdNew=false</c>, exits silently and the user
/// is left with no window (the field report «не запускается после обновления»).
/// Therefore every launcher passed in must wait for <c>waitPid</c> to exit; there is
/// deliberately no immediate-start path. When both helpers fail the result is a
/// failure with an explicit message telling the user to start the exe manually.
/// </summary>
internal static class UpdateRestart
{
    /// <summary>A launcher that only starts the exe after <c>waitPid</c> has exited.</summary>
    internal delegate bool DeferredStart(
        string exePath, string? arguments, string? directory, int waitPid,
        TimeSpan timeout, out string? error);

    internal sealed record Result(
        bool Started,
        bool UsedFallback,
        string? PrimaryError,
        string? Error,
        string? UserMessage);

    public static Result Schedule(
        string? exePath,
        string? arguments,
        string? directory,
        int processId,
        TimeSpan timeout,
        bool afterUpdate,
        DeferredStart primary,
        DeferredStart fallback,
        DeferredStart? extra = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new Result(false, false, null, "неизвестен путь к exe",
                ManualMessage(null, null, afterUpdate));
        }

        if (TryDeferred(primary, exePath, arguments, directory, processId, timeout, out var primaryError))
            return new Result(true, false, null, null, null);

        if (TryDeferred(fallback, exePath, arguments, directory, processId, timeout, out var fallbackError))
            return new Result(true, true, primaryError, null, null);

        string? extraError = null;
        if (extra is not null &&
            TryDeferred(extra, exePath, arguments, directory, processId, timeout, out extraError))
            return new Result(true, true, primaryError, null, null);

        var error = "основной помощник: " + (primaryError ?? "неизвестная ошибка") +
                    "; резервный помощник: " + (fallbackError ?? "неизвестная ошибка") +
                    (extra is null ? "" : "; PowerShell: " + (extraError ?? "неизвестная ошибка"));
        return new Result(false, false, primaryError, error,
            ManualMessage(exePath, error, afterUpdate));
    }

    /// <summary>
    /// Runs one deferred launcher and converts any exception into a normal failure:
    /// the process is already exiting, so an invalid path or a broken helper must end
    /// with the manual-start message, never with an unhandled exception.
    /// </summary>
    private static bool TryDeferred(
        DeferredStart launcher, string exePath, string? arguments, string? directory,
        int processId, TimeSpan timeout, out string? error)
    {
        try
        {
            return launcher(exePath, arguments, directory, processId, timeout, out error);
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// «Обновление установлено, закройте это окно и запустите … вручную» — the update
    /// is already applied, so the only honest instruction is a manual start.
    /// </summary>
    internal static string ManualMessage(string? exePath, string? error, bool afterUpdate)
    {
        var target = string.IsNullOrWhiteSpace(exePath) ? "ZnakScanBridge.exe" : exePath;
        var text = afterUpdate
            ? "Обновление установлено, закройте это окно и запустите вручную:\n" + target
            : "Не удалось запустить программу с новыми настройками автоматически.\n" +
              "Закройте это окно и запустите вручную:\n" + target;

        if (!string.IsNullOrWhiteSpace(error))
            text += "\n\nПричина: " + error;
        return text;
    }
}
