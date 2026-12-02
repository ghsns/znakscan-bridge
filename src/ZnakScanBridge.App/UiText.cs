using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

internal static class UiText
{
    public static string DisplayClaimer(PackageView task)
    {
        if (!string.IsNullOrWhiteSpace(task.ClaimedByName))
            return task.ClaimedByName!;

        var id = task.ClaimedBy;
        if (string.IsNullOrWhiteSpace(id))
            return "телефон";

        if (System.Net.IPAddress.TryParse(id, out _))
            return $"телефон {id}";

        var shortId = id.Length <= 12 ? id : id[..12] + "…";
        return $"телефон {shortId}";
    }

    public static string StatusLabel(PackageView task) => task.Status switch
    {
        PackageStatus.Pending => "ожидает",
        PackageStatus.Claimed when task.ResultReceived => "результат, ждёт ack",
        PackageStatus.Claimed => "в работе",
        PackageStatus.Done => "готово",
        PackageStatus.Missing => "файл пропал",
        _ => task.Status,
    };

    public static string KindLabel(string kind) => kind switch
    {
        "pair" => "Сопряжение",
        "task.claim" => "Взято в работу",
        "task.release" => "Освобождено",
        "upload" => "Файл с телефона",
        "task.ack" => "Обработано",
        "result.save" => "Результат",
        "relay.session" => "Интернет-режим",
        "relay.join" => "Телефон онлайн",
        "relay.license" => "Лицензия телефона",
        "relay.release" => "Телефон освободил",
        "relay.task" => "Отправлено в интернет",
        "relay.result" => "Получено из интернета",
        "relay.error" => "Ошибка интернет-режима",
        "relay.skip" => "Пропущено",
        "task.download" => "Скачано",
        "task.get" => "Выдано",
        "auth" => "Доступ",
        "deny" => "Отклонено",
        "token" => "Токен",
        "network" => "Сеть",
        _ => kind,
    };
}
