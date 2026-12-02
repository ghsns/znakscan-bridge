using System.Text.RegularExpressions;
using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// «Уведомления» on the Settings page: the master switch and the seven balloon
/// types. Everything is on by default; the choice is saved immediately.
/// </summary>
public sealed class NotificationSettingsUiTests
{
    private static readonly string[] TypeTexts =
    {
        "Новые задания",
        "Результаты и файлы",
        "Подключение телефона",
        "Очередь",
        "Обновления",
        "Ошибки и сбои",
        "Системные подсказки",
    };

    [Fact]
    public void SettingsPage_HasNotificationsBlock_AllOnByDefault()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var group = NotificationsGroup(env.Form!);
            var boxes = UiTree.Descendants(group).OfType<CheckBox>().ToArray();

            Assert.Equal(8, boxes.Length);
            Assert.Contains(boxes, b => b.Text == "Показывать всплывающие уведомления");
            foreach (var text in TypeTexts)
                Assert.Contains(boxes, b => b.Text == text);

            Assert.All(boxes, b => Assert.True(b.Checked, $"«{b.Text}» must be on by default"));
            Assert.All(boxes, b => Assert.True(b.Enabled, $"«{b.Text}» must be active by default"));
        });
    }

    [Fact]
    public void MasterSwitch_GreysOutTypes_AndIsSaved()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var group = NotificationsGroup(env.Form!);
            var boxes = UiTree.Descendants(group).OfType<CheckBox>().ToArray();
            var master = boxes.Single(b => b.Text == "Показывать всплывающие уведомления");

            master.Checked = false;

            foreach (var text in TypeTexts)
                Assert.False(boxes.Single(b => b.Text == text).Enabled, $"«{text}» must be greyed out");
            Assert.False(env.App.Config.Current.Notifications.Enabled);
        });
    }

    [Fact]
    public void UncheckedType_IsSavedImmediately_AndKeepsOthers()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var group = NotificationsGroup(env.Form!);
            var updates = UiTree.Descendants(group).OfType<CheckBox>()
                .Single(b => b.Text == "Обновления");

            updates.Checked = false;

            var saved = env.App.Config.Current.Notifications;
            Assert.False(saved.Updates);
            Assert.True(saved.Enabled);
            Assert.True(saved.NewTasks);
            Assert.True(saved.ResultsAndFiles);
            Assert.True(saved.PhoneConnection);
            Assert.True(saved.Queue);
            Assert.True(saved.Errors);
            Assert.True(saved.SystemHints);
        });
    }

    /// <summary>Every tray balloon call names a kind; no raw ShowBalloonTip is left.</summary>
    [Fact]
    public void TrayBalloons_AreAllTyped()
    {
        var sourcePath = Path.Combine(BridgeRoot(), "src", "ZnakScanBridge.App", "TrayAppContext.cs");
        var source = File.ReadAllText(sourcePath);

        // The only raw call is inside the gated ShowBalloon helper itself.
        Assert.Single(Regex.Matches(source, @"_tray\.ShowBalloonTips?\s*\("));

        var calls = Regex.Matches(source, @"ShowBalloon\s*\((?:[^()]|\([^()]*\))*\)", RegexOptions.Singleline)
            .Select(m => m.Value)
            .Where(call => call.Contains("ToolTipIcon.", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(calls);
        foreach (var call in calls)
            Assert.Contains("NotificationKind.", call, StringComparison.Ordinal);

        foreach (var kind in Enum.GetNames<NotificationKind>())
            Assert.Contains("NotificationKind." + kind, source, StringComparison.Ordinal);
    }

    private static GroupBox NotificationsGroup(Control form)
    {
        var tabs = UiTree.Descendants(form).OfType<TabControl>().Single();
        var settings = tabs.TabPages[4];
        Assert.Equal("Настройки", settings.Text);
        return UiTree.Descendants(settings).OfType<GroupBox>()
            .Single(g => g.Text.Contains("Уведомления", StringComparison.Ordinal));
    }

    private static string BridgeRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "ZnakScanBridge.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
