using System.Reflection;
using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// «Внешние программы: очередь сканов» on the Settings page: the loopback address
/// and the X-Scan-Key block that used to be reachable only through --show-scan-key.
/// </summary>
public sealed class ScanKeyUiTests
{
    [Theory]
    [InlineData(8737, "http://127.0.0.1:8737")]
    [InlineData(18737, "http://127.0.0.1:18737")]
    public void Address_IsLoopbackWithPort(int port, string expected)
    {
        Assert.Equal(expected, ScanKeyUi.Address(port));
    }

    [Fact]
    public void Masked_DoesNotContainTheKey()
    {
        const string key = "sk_9f3a71c2e4b8d5061fa2";

        var masked = ScanKeyUi.Masked(key);

        Assert.NotEmpty(masked);
        Assert.DoesNotContain(key, masked, StringComparison.Ordinal);
        // Even short fragments of the secret must not survive in the mask.
        for (var i = 0; i + 4 <= key.Length; i++)
            Assert.DoesNotContain(key.Substring(i, 4), masked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Masked_EmptyKey_IsPlaceholder(string? key)
    {
        Assert.Equal(ScanKeyUi.EmptyKey, ScanKeyUi.Masked(key));
        Assert.Equal("Ключ не создан", ScanKeyUi.EmptyKey);
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.25")]
    [InlineData("1.5")]
    [InlineData("2.0")]
    public void ScanKeyIconButtons_MatchFieldHeight_AtEveryDpi(string scale)
    {
        Sta.Run(() =>
        {
            var previous = Environment.GetEnvironmentVariable("ZNAKSCAN_UI_SCALE");
            Environment.SetEnvironmentVariable("ZNAKSCAN_UI_SCALE", scale);
            try
            {
                using var env = new TestEnvironment(withForm: false);
                using var form = new MainForm(env.App);
                _ = form.Handle;
                form.PerformLayout();

                var group = UiTree.Descendants(form).OfType<GroupBox>()
                    .Single(g => g.Text.Contains("Внешние программы: очередь сканов", StringComparison.Ordinal));
                var key = UiTree.Descendants(group).OfType<TextBox>().Single();
                var toggle = UiTree.ButtonByAccessibleName(group, "Показать ключ");
                var copy = UiTree.ButtonByAccessibleName(group, "Копировать ключ");

                Assert.NotNull(toggle);
                Assert.NotNull(copy);
                Assert.Equal(key.Height, toggle!.Height);
                Assert.Equal(key.Height, toggle.Width);
                Assert.Equal(key.Height, copy!.Height);
                Assert.Equal(key.Height, copy.Width);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ZNAKSCAN_UI_SCALE", previous);
            }
        });
    }

    [Fact]
    public void SettingsPage_HasExternalProgramsBlock_WithAddressAndHiddenKey()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
            var settings = tabs.TabPages[4];
            Assert.Equal("Настройки", settings.Text);

            var group = UiTree.Descendants(settings).OfType<GroupBox>()
                .Single(g => g.Text.Contains("Внешние программы: очередь сканов", StringComparison.Ordinal));

            var labels = UiTree.Descendants(group).OfType<Label>().ToArray();
            Assert.Contains(labels, l =>
                l.Text == "Адрес API: " + ScanKeyUi.Address(env.App.Config.Current.Port));
            Assert.Contains(labels, l =>
                l.Text.StartsWith("Файл настроек: ", StringComparison.Ordinal));
            Assert.Contains(labels, l =>
                l.Text.Contains("во внешнюю программу", StringComparison.Ordinal));
            Assert.Contains(labels, l =>
                l.Text.Contains("Ключ не показывается в журнале", StringComparison.Ordinal));
            Assert.DoesNotContain(labels, l => l.Text.Contains("1С", StringComparison.Ordinal));

            var key = UiTree.Descendants(group).OfType<TextBox>().Single();
            Assert.True(key.ReadOnly);
            Assert.True(key.UseSystemPasswordChar, "ключ должен быть скрыт по умолчанию");
            Assert.Equal(env.App.Config.Current.ScanApiKey, key.Text);

            // Eye and copy are compact icon buttons with accessible names/tooltips,
            // not «Показать»/«Копировать ключ» text buttons.
            var toggle = UiTree.ButtonByAccessibleName(group, "Показать ключ");
            Assert.NotNull(toggle);
            Assert.Equal("", toggle!.Text);
            Assert.NotNull(toggle.Image);

            // PerformClick needs a visible form; invoke the protected handler directly.
            typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(toggle, new object[] { EventArgs.Empty });
            Assert.False(key.UseSystemPasswordChar);
            Assert.Equal("Скрыть ключ", toggle.AccessibleName);

            var copy = UiTree.ButtonByAccessibleName(group, "Копировать ключ");
            Assert.NotNull(copy);
            Assert.Equal("", copy!.Text);
            Assert.NotNull(copy.Image);

            Assert.NotNull(UiTree.Button(group, "Записать файл настроек"));
            Assert.Null(UiTree.Button(group, "Записать файл для 1С"));
        });
    }
}
