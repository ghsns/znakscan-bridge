using System.Windows.Forms;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App;

/// <summary>
/// «Отчёт об ошибке»: журналы и info.txt складываются в замаскированный zip,
/// затем открывается форма с ручной отправкой. Автоматической отправки нет.
/// Один сценарий для окна Bridge (Настройки) и для подсказки о сбое.
/// </summary>
internal static class SupportReport
{
    /// <summary>Builds the zip and shows the review/upload form.</summary>
    public static void Send(AppBootstrap app, IWin32Window? owner = null)
    {
        try
        {
            var path = Diagnostics.BuildReport(
                app.Config.Current,
                app.Config.LogDir,
                app.Config.ConfigPath);
            var size = new FileInfo(path).Length;
            app.Log.Info($"Отчёт об ошибке собран: {path} ({size / 1024.0:0.0} КБ).");

            var settings = SupportReportSettings.FromConfig(app.Config.Current);
            using var uploader = new SupportReportUploader();
            using var form = new SupportReportForm(path, settings, uploader);
            if (owner is not null)
                form.ShowDialog(owner);
            else
                form.ShowDialog();

            if (form.LastResult is { } result)
            {
                app.Log.Info(result.Ok
                    ? $"Отчёт об ошибке отправлен, id {result.Id}."
                    : $"Отчёт об ошибке не отправлен: {result.Error}");
            }
        }
        catch (Exception ex)
        {
            app.Log.Error("Не удалось собрать отчёт об ошибке", ex);
            MessageBox.Show(
                owner,
                "Не удалось собрать отчёт: " + ex.Message,
                AppInfo.Title,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}
