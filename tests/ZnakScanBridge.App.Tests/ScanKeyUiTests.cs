using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// «1С: очередь сканов» on the Settings page: the loopback address and the
/// X-Scan-Key block that used to be reachable only through --show-scan-key.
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

    [Fact]
    public void SettingsPage_HasOneCBlock_WithAddressAndHiddenKey()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
            var settings = tabs.TabPages[4];
            Assert.Equal("Настройки", settings.Text);

            var group = UiTree.Descendants(settings).OfType<GroupBox>()
                .Single(g => g.Text.Contains("1С: очередь сканов", StringComparison.Ordinal));

            var labels = UiTree.Descendants(group).OfType<Label>().ToArray();
            Assert.Contains(labels, l =>
                l.Text == "Адрес для 1С: " + ScanKeyUi.Address(env.App.Config.Current.Port));
            Assert.Contains(labels, l =>
                l.Text.Contains("Вставьте адрес и ключ в обработку 1С", StringComparison.Ordinal));
            Assert.Contains(labels, l =>
                l.Text.Contains("Ключ не показывается в журнале", StringComparison.Ordinal));

            var key = UiTree.Descendants(group).OfType<TextBox>().Single();
            Assert.True(key.ReadOnly);
            Assert.True(key.UseSystemPasswordChar, "ключ должен быть скрыт по умолчанию");
            Assert.Equal(env.App.Config.Current.ScanApiKey, key.Text);

            Assert.NotNull(UiTree.Button(group, "Показать"));
            Assert.NotNull(UiTree.Button(group, "Копировать ключ"));
        });
    }
}
