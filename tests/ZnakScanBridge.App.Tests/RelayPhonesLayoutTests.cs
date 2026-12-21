using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

public sealed class RelayPhonesLayoutTests
{
    private static readonly string[] ExpectedHeaders =
        { "Устройство", "Код", "Статус", "Сверка", "Передача", "Трафик" };

    private static RelayPhone[] SamplePhones()
    {
        var connectedAt = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.FromHours(3));
        return new[]
        {
            new RelayPhone(
                new string('a', 32),
                "Телефон 1",
                new RelayStatus(RelayState.Connected, "Подключено", "C80Z9ABC", connectedAt,
                    "result_task_20261221_0930.csv", "out", 2, Sparse: false, Sas: "NSA"),
                connectedAt.AddDays(30),
                new RelayTrafficStats(62, 70_700_000, 60, 60_000_000, 2, 500_000),
                CodeUsed: true),
            new RelayPhone(
                new string('b', 32),
                "Телефон 2",
                new RelayStatus(RelayState.WaitingPhone, "Ожидание", "C80Z9ABD", null,
                    null, null, 0, Sparse: false, Sas: null),
                connectedAt.AddDays(30),
                new RelayTrafficStats(52, 48_500_000, 50, 48_000_000, 1, 300_000),
                CodeUsed: false),
        };
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.25")]
    [InlineData("1.5")]
    [InlineData("2.0")]
    public void RelayPhones_ColumnsFitHeadersAndContent_AndFirstIsDevice(string scale)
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

                var field = typeof(MainForm).GetField("_relayPhones",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var list = Assert.IsType<ListView>(field!.GetValue(form));
                var update = typeof(MainForm).GetMethod("UpdateRelayPhonesList",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                update!.Invoke(form, new object[] { SamplePhones() });

                Assert.Equal(ExpectedHeaders, list.Columns.Cast<ColumnHeader>().Select(c => c.Text));

                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
                var problems = new List<string>();
                for (var column = 0; column < list.Columns.Count; column++)
                {
                    var width = list.Columns[column].Width;
                    var header = list.Columns[column].Text;
                    var headerWidth = TextRenderer.MeasureText(header, list.Font,
                        new Size(int.MaxValue, int.MaxValue), flags).Width;
                    if (width < headerWidth)
                        problems.Add($"scale={scale} header «{header}» needs {headerWidth}, has {width}");
                    foreach (ListViewItem item in list.Items)
                    {
                        var text = item.SubItems[column].Text;
                        var needed = TextRenderer.MeasureText(text, list.Font,
                            new Size(int.MaxValue, int.MaxValue), flags).Width;
                        if (width < needed)
                            problems.Add($"scale={scale} «{header}» cell «{text}» needs {needed}, has {width}");
                    }
                }

                Assert.True(problems.Count == 0,
                    $"list={list.ClientSize.Width} widths=" +
                    string.Join(",", list.Columns.Cast<ColumnHeader>().Select(c => c.Width)) + "\n" +
                    string.Join("\n", problems));
            }
            finally
            {
                Environment.SetEnvironmentVariable("ZNAKSCAN_UI_SCALE", previous);
            }
        });
    }

    [Fact]
    public void SwitchingToInternetTab_DoesNotThrow_WithPopulatedPhones()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment(withForm: false);
            using var form = new MainForm(env.App);
            form.Show();
            Application.DoEvents();

            var field = typeof(MainForm).GetField("_relayPhones",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var list = Assert.IsType<ListView>(field!.GetValue(form));
            var update = typeof(MainForm).GetMethod("UpdateRelayPhonesList",
                BindingFlags.Instance | BindingFlags.NonPublic);
            update!.Invoke(form, new object[] { SamplePhones() });
            Application.DoEvents();

            var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
            var relayPage = tabs.TabPages[1];
            var entered = 0;
            relayPage.Enter += (_, _) => entered++;
            tabs.SelectedIndex = 1;
            Application.DoEvents();
            Assert.True(entered > 0, "relay tab Enter event was not raised");
            Assert.True(list.IsHandleCreated, "relay phones list must have a handle after tab switch");
            Assert.Equal("Устройство", list.Columns[0].Text);

            tabs.SelectedIndex = 0;
            Application.DoEvents();
            tabs.SelectedIndex = 1;
            Application.DoEvents();
            form.Hide();
        });
    }

    /// <summary>
    /// Регрессия 1.3.44: при первом показе вкладки «Связь через интернет» ListView
    /// создаёт handle и в OnHandleCreated рассылает SizeChanged; в этот момент
    /// Items.Count уже равен числу строк, а Items[i] ещё null. Ширины колонок
    /// нельзя измерять по таким строкам — пересчёт должен быть отложен.
    /// </summary>
    [Fact]
    public void SwitchingToInternetTab_WhileServicesRunning_DoesNotCrashOnListViewHandleCreation()
    {
        Sta.Run(() =>
        {
            Exception? uiError = null;
            ThreadExceptionEventHandler handler = (_, e) => uiError = e.Exception;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += handler;
            try
            {
                using var env = new TestEnvironment(withForm: false, enableRelay: true, relayWithPeer: true);
                env.App.Config.Update(c => c.RelayEnabled = false);
                env.App.Start();
                using var form = new MainForm(env.App);
                form.Show();
                Application.DoEvents();

                var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
                var relayPage = tabs.TabPages[1];
                var entered = 0;
                relayPage.Enter += (_, _) => entered++;
                var field = typeof(MainForm).GetField("_relayPhones",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var list = Assert.IsType<ListView>(field!.GetValue(form));
                Assert.True(list.Items.Count > 0, $"expected relay row before tab switch, got {list.Items.Count}");
                tabs.SelectedIndex = 1;
                Application.DoEvents();
                Thread.Sleep(250);
                Application.DoEvents();

                Assert.True(entered > 0, "relay tab Enter event was not raised");
                if (uiError is not null)
                    Assert.Fail(uiError.ToString());
                Assert.True(list.IsHandleCreated);
                Assert.Equal("Устройство", list.Columns[0].Text);
                Assert.True(list.Items.Count > 0, "expected the relay session row before/at tab switch");
                form.Hide();
            }
            finally
            {
                Application.ThreadException -= handler;
            }
        }, 120000);
    }
}
