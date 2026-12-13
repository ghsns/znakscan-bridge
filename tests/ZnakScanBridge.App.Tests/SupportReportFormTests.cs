using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

public sealed class SupportReportFormTests
{
    [Fact]
    public void WithoutKey_SendIsDisabled_AndMailIsOffered()
    {
        Sta.Run(() =>
        {
            var path = NewReport();
            try
            {
                using var form = new SupportReportForm(
                    path, new SupportReportSettings(SupportReportDefaults.Endpoint, ""));

                Assert.False(form.SendButton.Enabled);
                Assert.Contains("Ключ отправки не настроен", form.Hint.Text);
                Assert.True(form.MailButton.Enabled);
                Assert.True(form.ShowFileButton.Enabled);
                Assert.Equal(SupportReportDefaults.MaxCommentLength, form.CommentBox.MaxLength);
                Assert.Contains(path, form.ReportInfo.Text, StringComparison.Ordinal);

                Assert.Equal("Отправить разработчику", form.SendButton.Text);
                Assert.NotNull(UiTree.Button(form, "Открыть почту"));
                Assert.NotNull(UiTree.Button(form, "Показать файл"));
                Assert.NotNull(UiTree.Button(form, "Отмена"));
                Assert.Same(form.SendButton, form.AcceptButton);
                Assert.Same(form.CancelActionButton, form.CancelButton);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void WithKey_SendIsAvailable_AndRetentionIsExplained()
    {
        Sta.Run(() =>
        {
            var path = NewReport();
            try
            {
                using var form = new SupportReportForm(
                    path, new SupportReportSettings(SupportReportDefaults.Endpoint, "support-key"));

                Assert.True(form.SendButton.Enabled);
                Assert.Contains("1 день", form.Hint.Text);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ActionButtons_FitInsideTheDialog()
    {
        Sta.Run(() =>
        {
            var path = NewReport();
            try
            {
                using var form = new SupportReportForm(
                    path, new SupportReportSettings(SupportReportDefaults.Endpoint, "support-key"));
                _ = form.Handle;
                form.PerformLayout();

                var panel = UiTree.Descendants(form).OfType<TableLayoutPanel>()
                    .Single(p => p.Controls.Contains(form.SendButton));
                Assert.True(panel.Width >= panel.PreferredSize.Width,
                    $"buttons={panel.PreferredSize.Width}, panel={panel.Width}");
                foreach (var button in new[]
                         {
                             form.ShowFileButton, form.MailButton, form.SendButton, form.CancelActionButton,
                         })
                {
                    Assert.True(button.Left >= 0 && button.Right <= form.ClientSize.Width,
                        $"{button.Text}: left={button.Left}, right={button.Right}, client={form.ClientSize.Width}");
                }
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    private static string NewReport()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "znakscan-support-test-" + Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(path, new byte[2048]);
        return path;
    }
}
