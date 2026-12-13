using System.Reflection;
using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// The support upload key can be set from the Settings page without editing
/// config.json or using an environment variable. The value is never displayed
/// after saving and is stored through ConfigStore (DPAPI).
/// </summary>
public sealed class SupportReportKeyUiTests
{
    [Fact]
    public void SaveAndDeleteKey_UpdatesConfigPlaceholderAndUploadAvailability()
    {
        Sta.Run(() =>
        {
            var previousEnv = Environment.GetEnvironmentVariable(SupportReportDefaults.KeyEnv);
            Environment.SetEnvironmentVariable(SupportReportDefaults.KeyEnv, null);
            var reportPath = Path.Combine(
                Path.GetTempPath(), "znakscan-key-test-" + Guid.NewGuid().ToString("N") + ".zip");
            File.WriteAllBytes(reportPath, new byte[512]);
            try
            {
                using var env = new TestEnvironment();
                var form = env.Form!;
                var group = UiTree.Descendants(form).OfType<GroupBox>()
                    .Single(g => g.Text.Contains("Отчёты об ошибках", StringComparison.Ordinal));
                var keyBox = UiTree.Descendants(group).OfType<TextBox>()
                    .Single(t => t.AccessibleName == "Ключ отправки отчётов");
                var delete = UiTree.Button(group, "Удалить ключ");
                var save = UiTree.Button(group, "Сохранить ключ");

                Assert.True(keyBox.UseSystemPasswordChar);
                Assert.Equal("", keyBox.Text);
                Assert.Equal("ключ не задан", keyBox.PlaceholderText);
                Assert.False(delete!.Enabled);
                Assert.NotNull(save);

                // Save through the same path as the button.
                keyBox.Text = "support-key-value";
                typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(save, new object[] { EventArgs.Empty });

                var cfg = env.App.Config.Current;
                Assert.Equal("support-key-value", cfg.SupportReportKey);
                Assert.Equal("", keyBox.Text);
                Assert.True(keyBox.UseSystemPasswordChar);
                Assert.Equal("ключ задан", keyBox.PlaceholderText);
                Assert.True(delete.Enabled);
                Assert.DoesNotContain("support-key-value", form.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("support-key-value", keyBox.Text, StringComparison.Ordinal);

                var settings = SupportReportSettings.FromConfig(cfg);
                Assert.True(settings.CanUpload);
                using (var reportForm = new SupportReportForm(reportPath, settings))
                    Assert.True(reportForm.SendButton.Enabled);

                // Delete clears the config and makes upload unavailable again.
                form.DeleteSupportReportKey();
                cfg = env.App.Config.Current;
                Assert.Equal("", cfg.SupportReportKey);
                Assert.Equal("ключ не задан", keyBox.PlaceholderText);
                Assert.False(delete.Enabled);
                Assert.False(SupportReportSettings.FromConfig(cfg).CanUpload);
                using (var reportForm = new SupportReportForm(reportPath, SupportReportSettings.FromConfig(cfg)))
                    Assert.False(reportForm.SendButton.Enabled);
            }
            finally
            {
                Environment.SetEnvironmentVariable(SupportReportDefaults.KeyEnv, previousEnv);
                try { File.Delete(reportPath); } catch { /* temp */ }
            }
        });
    }

    [Fact]
    public void EmptyOrTooLongKey_IsRejectedWithoutChangingConfig()
    {
        Sta.Run(() =>
        {
            var previousEnv = Environment.GetEnvironmentVariable(SupportReportDefaults.KeyEnv);
            Environment.SetEnvironmentVariable(SupportReportDefaults.KeyEnv, null);
            try
            {
                using var env = new TestEnvironment();
                var form = env.Form!;

                Assert.False(form.SaveSupportReportKey("   "));
                Assert.False(form.SaveSupportReportKey(new string('x', 513)));
                Assert.Equal("", env.App.Config.Current.SupportReportKey);
            }
            finally
            {
                Environment.SetEnvironmentVariable(SupportReportDefaults.KeyEnv, previousEnv);
            }
        });
    }
}
