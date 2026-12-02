using System.Reflection;
using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class DeleteAfterProcessPromptTests
{
    [Theory]
    [InlineData(true, true, true)]   // «Да» при включении — сохраняем включённым
    [InlineData(true, false, false)] // «Нет» — остаётся выключенным
    [InlineData(false, true, false)] // выключение без диалога
    [InlineData(false, false, false)]
    public void Decide_EnablesOnlyWhenWantedAndConfirmed(bool wanted, bool confirmed, bool expected)
    {
        Assert.Equal(expected, DeleteAfterProcessPrompt.Decide(wanted, confirmed));
    }

    [Fact]
    public void SavedValue_IgnoresCheckboxStateAfterModalDialog()
    {
        const bool wanted = true;               // пользователь включил флажок
        const bool confirmed = true;            // и нажал «Да»
        const bool checkboxAfterDialog = false; // RefreshUi сбросил его, пока диалог был открыт

        var saved = DeleteAfterProcessPrompt.Decide(wanted, confirmed);

        Assert.True(saved, "«Да» должно сохранять удаление, даже если таймер сбросил флажок");
        Assert.NotEqual(checkboxAfterDialog, saved);
    }

    [Fact]
    public void RefreshUi_KeepsUserIntentWhilePromptIsOpen()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;
            _ = form.Handle; // RefreshUi returns early without a window handle
            Assert.True(form.IsHandleCreated);
            var box = UiTree.Descendants(form).OfType<CheckBox>()
                .Single(c => c.Text.StartsWith("Удалять задание после обработки", StringComparison.Ordinal));

            var prompting = Field(form, "_deleteAfterProcessPrompting");
            var updating = Field(form, "_updating");
            var refresh = typeof(MainForm).GetMethod("RefreshUi",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            Assert.False(box.Checked);

            // User ticked the box; the confirmation dialog is open and the config
            // still holds false. _updating suppresses the CheckedChanged handler.
            updating.SetValue(form, true);
            box.Checked = true;
            updating.SetValue(form, false);

            try
            {
                prompting.SetValue(form, true);
                // The 2 s timer fires inside MessageBox's modal message loop.
                refresh.Invoke(form, null);
            }
            finally
            {
                prompting.SetValue(form, false);
            }

            Assert.True(box.Checked, "RefreshUi must not reset the checkbox while the prompt is open");

            // After the dialog closes, a normal refresh shows the saved config value.
            refresh.Invoke(form, null);
            Assert.False(box.Checked);
        });
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
}
