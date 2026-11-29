using System.Windows.Forms;
using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class CloseChoiceTests
{
    [Fact]
    public void Dialog_HasThreeExplicitChoices()
    {
        Sta.Run(() =>
        {
            using var form = new CloseChoiceForm();
            var buttons = UiTree.Descendants(form).OfType<Button>().ToList();

            Assert.Equal(3, buttons.Count);
            Assert.Equal("Свернуть и продолжить",
                buttons.Single(b => b.DialogResult == DialogResult.Yes).Text);
            Assert.Equal("Выйти",
                buttons.Single(b => b.DialogResult == DialogResult.No).Text);
            Assert.Equal("Отмена",
                buttons.Single(b => b.DialogResult == DialogResult.Cancel).Text);
            Assert.Same(buttons.Single(b => b.DialogResult == DialogResult.Yes), form.AcceptButton);
            Assert.Same(buttons.Single(b => b.DialogResult == DialogResult.Cancel), form.CancelButton);

            form.DialogResult = DialogResult.Yes;
            Assert.Equal(CloseChoice.Minimize, form.Choice);
            form.DialogResult = DialogResult.No;
            Assert.Equal(CloseChoice.Exit, form.Choice);
            form.DialogResult = DialogResult.Cancel;
            Assert.Equal(CloseChoice.Cancel, form.Choice);
        });
    }

    [Fact]
    public void UnfinishedWork_IsDetectedAndCleared()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment(withForm: false);
            var path = Path.Combine(env.InDir, "task001.csv");
            File.WriteAllText(path, "code,value\r\n4600000000000,ok\r\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-5));

            Assert.True(env.App.HasUnfinishedWork(), "pending task was not detected");

            File.Delete(path);
            Assert.False(env.App.HasUnfinishedWork(), "empty queue must not prompt");
        });
    }
}
