using System.Text.RegularExpressions;
using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class MainFormTests
{
    [Fact]
    public void PairingTabs_HaveExpectedTitles()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var tabs = UiTree.Descendants(env.Form!).OfType<TabControl>().Single();
            Assert.Equal("Подключение по локальной сети", tabs.TabPages[0].Text);
            Assert.Equal("Связь через интернет", tabs.TabPages[1].Text);
        });
    }

    [Fact]
    public void RemovedActions_AreGone()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var texts = UiTree.Texts(env.Form!);

            foreach (var removed in new[]
                     {
                         "Показать QR",
                         "Дополнительно (сервер и ключ)",
                         "Дополнительно (порт и токен)",
                         "Новый код",
                         "Новый токен",
                         "Свернуть в трей",
                         "Применить",
                     })
            {
                Assert.DoesNotContain(removed, texts);
            }

            Assert.DoesNotContain(texts, t => t.StartsWith("Дополнительно", StringComparison.Ordinal));
            Assert.DoesNotContain(texts, t => t.StartsWith("▸", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void PairingActions_ArePresent()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            var controls = UiTree.Descendants(form).ToArray();
            var buttons = controls.OfType<Button>().ToArray();

            Assert.Equal(2, buttons.Count(b => b.Text == "Копировать QR"));
            Assert.Equal(2, buttons.Count(b => b.Text == "Скопировать код"));
            Assert.NotNull(UiTree.Button(form, "Перевыпустить код"));
            Assert.NotNull(UiTree.Button(form, "Очистить архив"));

            var minimize = controls.OfType<CheckBox>().Single(c => c.Text == "Сворачивать в трей при закрытии");
            Assert.True(minimize.Checked);

            var reissueHint = controls.OfType<Label>().Single(l =>
                l.Text.Contains("Нужно, если телефон потерян", StringComparison.Ordinal));
            Assert.Contains("старые QR и код перестают работать", reissueHint.Text);
            Assert.Contains("подключите телефоны заново", reissueHint.Text);

            var pairCode = controls.OfType<Label>().Single(l =>
                Regex.IsMatch(l.Text, @"^\d{3} \d{3}$"));
            Assert.NotNull(pairCode);
            Assert.Contains(controls.OfType<Label>(),
                l => l.Text == "Введите этот код на телефоне");
        });
    }

    [Fact]
    public void ProcessedArchive_HasDefaultRetentionAndExplanation()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            var controls = UiTree.Descendants(form).ToArray();

            var retention = controls.OfType<NumericUpDown>().Single();
            Assert.Equal(30, retention.Value);
            Assert.Equal(0, retention.Minimum);
            Assert.Equal(3650, retention.Maximum);

            Assert.Contains(controls.OfType<Label>(),
                l => l.Text.Contains("Processed — архив", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Folders_AreOnSettingsPage()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var tabs = UiTree.Descendants(env.Form!).OfType<TabControl>().Single();
            var settings = tabs.TabPages[4];
            Assert.Equal("Настройки", settings.Text);

            var settingsTexts = UiTree.Texts(settings);
            Assert.Contains("In:", settingsTexts);
            Assert.Contains("Out:", settingsTexts);
            Assert.Contains("Processed:", settingsTexts);

            var connectionTexts = UiTree.Texts(tabs.TabPages[0]);
            Assert.DoesNotContain("In:", connectionTexts);
            Assert.DoesNotContain("Out:", connectionTexts);
            Assert.DoesNotContain("Processed:", connectionTexts);
        });
    }

    [Fact]
    public void Settings_HaveServiceActions()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var tabs = UiTree.Descendants(env.Form!).OfType<TabControl>().Single();
            var controls = UiTree.Descendants(tabs.TabPages[4]).ToArray();

            Assert.Contains(controls.OfType<Button>(), b => b.Text == "Проверить обновления");
            Assert.Contains(controls.OfType<Button>(), b => b.Text == "Отчёт об ошибке…");
            Assert.Contains(controls.OfType<CheckBox>(),
                c => c.Text.StartsWith("«Отправить»", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void WindowMinimumSize_IsCompactButProtected()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            Assert.True(form.MinimumSize.Width >= 900, $"MinimumSize.Width={form.MinimumSize.Width}");
            Assert.True(form.MinimumSize.Height >= 620, $"MinimumSize.Height={form.MinimumSize.Height}");
            Assert.True(form.ClientSize.Width >= 900, $"ClientSize.Width={form.ClientSize.Width}");
            Assert.True(form.ClientSize.Height >= 620, $"ClientSize.Height={form.ClientSize.Height}");
        });
    }
}
