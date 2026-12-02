using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// Текст результата ручной проверки обновлений. Сервер публикует последнюю
/// <b>выпущенную</b> версию, а на компьютере может стоять более новая сборка
/// (например, тестовая 1.2.7 при опубликованной 1.2.6) — сообщение не должно
/// выдавать опубликованную версию за установленную.
/// </summary>
internal static class UpdateCheckText
{
    public static string ForIdle(string installed, string? published)
    {
        if (string.IsNullOrWhiteSpace(published))
            return $"Установлена последняя версия {installed}.";

        if (!BridgeVersion.TryParse(published, out var publishedVersion) ||
            !BridgeVersion.TryParse(installed, out var installedVersion))
        {
            return $"Установлена версия {installed}.";
        }

        if (installedVersion.IsNewerThan(publishedVersion))
        {
            return $"У вас версия {installed} — она новее опубликованной {published}.\n\n" +
                   "Обновление не требуется.";
        }

        if (publishedVersion.IsNewerThan(installedVersion))
        {
            return $"Опубликована версия {published}, установлена {installed}.\n\n" +
                   "Нажмите «Проверить обновления» ещё раз или перезапустите программу.";
        }

        return $"Установлена последняя версия {installed}.";
    }
}
