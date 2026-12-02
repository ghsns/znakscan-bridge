using System.Windows.Forms;

namespace ZnakScanBridge.App;

/// <summary>
/// «Отчёт об ошибке»: журналы и конфиг без секретов складываются в zip,
/// Проводник показывает файл, почтовый клиент открывается по желанию.
/// Один сценарий для окна Bridge (Настройки) и для подсказки о сбое.
/// </summary>
internal static class SupportReport
{
    /// <summary>Builds the zip, reveals it in Explorer and offers to open the mail client.</summary>
    public static void Send(AppBootstrap app, IWin32Window? owner = null)
    {
        try
        {
            var path = Diagnostics.BuildReport(
                app.Config.Current,
                app.Config.LogDir,
                app.Config.ConfigPath);
            app.Log.Info("Отчёт об ошибке собран.");
            Diagnostics.Reveal(path);

            var send = MessageBox.Show(
                owner,
                "Отчёт готов:\n\n" + path +
                "\n\nФайл выделен в Проводнике — прикрепите его к письму." +
                "\n\nОткрыть почту?",
                AppInfo.Title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (send == DialogResult.Yes)
                Diagnostics.ComposeMail(path);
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
