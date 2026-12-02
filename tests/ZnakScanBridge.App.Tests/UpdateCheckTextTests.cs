using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class UpdateCheckTextTests
{
    [Fact]
    public void SameVersion_SaysLatestInstalled()
    {
        Assert.Equal("Установлена последняя версия 1.2.7.",
            UpdateCheckText.ForIdle("1.2.7", "1.2.7"));
    }

    [Fact]
    public void InstalledNewerThanPublished_DoesNotCallItPublished()
    {
        var text = UpdateCheckText.ForIdle("1.2.7", "1.2.6");
        Assert.Contains("версия 1.2.7", text);
        Assert.Contains("новее опубликованной 1.2.6", text);
        Assert.DoesNotContain("последняя версия 1.2.6", text);
    }

    [Fact]
    public void PublishedNewerButNotApplied_ExplainsMismatch()
    {
        var text = UpdateCheckText.ForIdle("1.2.6", "1.2.7");
        Assert.Contains("опубликована версия 1.2.7", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("установлена 1.2.6", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingPublishedVersion_FallsBackToInstalled()
    {
        Assert.Equal("Установлена последняя версия 1.2.7.",
            UpdateCheckText.ForIdle("1.2.7", null));
    }
}
