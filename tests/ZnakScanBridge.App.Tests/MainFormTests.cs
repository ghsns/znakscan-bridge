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
            Assert.NotNull(UiTree.Button(form, "Очистить"));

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
            var settings = tabs.TabPages[4];
            var buttons = UiTree.Descendants(settings).OfType<Button>().ToArray();

            Assert.Contains(buttons, b => b.Text == "Проверить обновления");
            Assert.Contains(buttons, b => b.Text == "Отчёт об ошибке…");
            Assert.Contains(buttons, b => b.Text == "Установить как службу…");
            Assert.Contains(buttons, b => b.Text == "Удалить службу…");
            Assert.Contains(buttons, b => b.Text == "Очистить");
        });
    }

    [Fact]
    public void FolderRows_UseCompactIconButtons()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            foreach (var which in new[] { "In", "Out", "Processed" })
            {
                var open = UiTree.ButtonByAccessibleName(form, $"Открыть папку {which}");
                var change = UiTree.ButtonByAccessibleName(form, $"Сменить папку {which}");

                Assert.NotNull(open);
                Assert.NotNull(change);
                Assert.Equal("", open!.Text);
                Assert.Equal("", change!.Text);
                Assert.NotNull(open.Image);
                Assert.NotNull(change.Image);
                Assert.True(open.Width <= open.Height + 6, $"{which}: open={open.Size}");
                Assert.True(change.Width <= change.Height + 6, $"{which}: change={change.Size}");
            }

            // The old wide captions are gone.
            Assert.Null(UiTree.Button(form, "Сменить…"));
        });
    }

    [Fact]
    public void ArchiveClear_IsOnRetentionRow_AndServiceButtonsShareOneRow()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            var clear = UiTree.Button(form, "Очистить");
            Assert.NotNull(clear);
            var retentionRow = Assert.IsType<FlowLayoutPanel>(clear!.Parent);
            Assert.Contains(retentionRow.Controls.OfType<NumericUpDown>(), _ => true);
            Assert.Contains(retentionRow.Controls.OfType<Label>(),
                l => l.Text == "Удалять файлы старше");

            var updates = UiTree.Button(form, "Проверить обновления");
            var report = UiTree.Button(form, "Отчёт об ошибке…");
            var install = UiTree.Button(form, "Установить как службу…");
            var uninstall = UiTree.Button(form, "Удалить службу…");
            Assert.NotNull(updates);
            Assert.NotNull(report);
            Assert.NotNull(install);
            Assert.NotNull(uninstall);
            Assert.Same(updates!.Parent, report!.Parent);
            Assert.Same(updates.Parent, install!.Parent);
            Assert.Same(updates.Parent, uninstall!.Parent);
            Assert.NotNull(updates.Image);
            Assert.NotNull(report.Image);
            Assert.NotNull(install.Image);
            Assert.NotNull(uninstall.Image);
        });
    }

    [Fact]
    public void Settings_CheckboxRow_HasNoExtraFlowBreak()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            var autostart = UiTree.Descendants(form).OfType<CheckBox>()
                .Single(c => c.Text == "Автозапуск Windows");
            var show = UiTree.Descendants(form).OfType<CheckBox>()
                .Single(c => c.Text == "Показывать окно при запуске");
            var minimize = UiTree.Descendants(form).OfType<CheckBox>()
                .Single(c => c.Text == "Сворачивать в трей при закрытии");

            Assert.Same(autostart.Parent, show.Parent);
            Assert.Same(autostart.Parent, minimize.Parent);
            var row = Assert.IsType<FlowLayoutPanel>(autostart.Parent);
            Assert.False(row.GetFlowBreak(show));
            Assert.True(row.GetFlowBreak(minimize));
        });
    }

    [Fact]
    public void Version_IsOnlyInHeader()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
            var settings = tabs.TabPages[4];

            Assert.DoesNotContain(UiTree.Texts(settings),
                t => t.StartsWith("Версия ", StringComparison.Ordinal));
            Assert.Contains(UiTree.Texts(form),
                t => t == "Версия " + AppInfo.Version);
        });
    }

    [Fact]
    public void OperationsButtons_AreLeftAlignedInOrder()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            var bottom = UiTree.Descendants(form).OfType<FlowLayoutPanel>()
                .Single(p => p.Controls.OfType<Button>().Any(b => b.Text == "Открыть Processed") &&
                             p.Controls.OfType<Button>().Any(b => b.Text == "Обновить") &&
                             p.Controls.OfType<Button>().Any(b => b.Text == "Журнал"));

            Assert.Equal(FlowDirection.LeftToRight, bottom.FlowDirection);
            var texts = bottom.Controls.OfType<Button>().Select(b => b.Text).ToArray();
            Assert.Equal(new[] { "Открыть Processed", "Обновить", "Журнал" }, texts);
        });
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.25")]
    [InlineData("1.5")]
    [InlineData("2.0")]
    public void FolderIconButtons_MatchTextBoxHeight_AtEveryDpi(string scale)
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

                foreach (var which in new[] { "In", "Out", "Processed" })
                {
                    var open = UiTree.ButtonByAccessibleName(form, $"Открыть папку {which}");
                    var change = UiTree.ButtonByAccessibleName(form, $"Сменить папку {which}");
                    Assert.NotNull(open);
                    Assert.NotNull(change);

                    var panel = Assert.IsType<FlowLayoutPanel>(open!.Parent);
                    var table = Assert.IsType<TableLayoutPanel>(panel.Parent);
                    var row = table.GetRow(panel);
                    var box = Assert.IsType<TextBox>(table.GetControlFromPosition(1, row));

                    Assert.Equal(box.Height, open.Height);
                    Assert.Equal(box.Height, open.Width);
                    Assert.Equal(box.Height, change!.Height);
                    Assert.Equal(box.Height, change.Width);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("ZNAKSCAN_UI_SCALE", previous);
            }
        });
    }

    [Fact]
    public void UpdateBanner_HasInstallNowLink()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var link = UiTree.Descendants(env.Form!).OfType<LinkLabel>()
                .Single(l => l.Text == "Установить сейчас");

            // Nothing downloaded yet: the link stays hidden, the banner too.
            Assert.False(link.Visible);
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
