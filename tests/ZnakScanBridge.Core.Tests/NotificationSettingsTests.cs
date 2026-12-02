using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class NotificationSettingsTests
{
    private static readonly NotificationKind[] AllKinds = Enum.GetValues<NotificationKind>();

    [Fact]
    public void Defaults_EnableEveryBalloon()
    {
        var settings = new NotificationSettings();

        Assert.True(settings.Enabled);
        foreach (var kind in AllKinds)
            Assert.True(settings.Allows(kind), $"kind {kind} should be allowed by default");
    }

    [Fact]
    public void MasterSwitch_DisablesEveryKind()
    {
        var settings = new NotificationSettings { Enabled = false };

        foreach (var kind in AllKinds)
            Assert.False(settings.Allows(kind), $"kind {kind} must be silenced by the master switch");
    }

    [Fact]
    public void EachType_OnlyAffectsItsOwnKind()
    {
        var settings = new NotificationSettings { Updates = false };

        Assert.False(settings.Allows(NotificationKind.Updates));
        foreach (var kind in AllKinds.Where(k => k != NotificationKind.Updates))
            Assert.True(settings.Allows(kind), $"kind {kind} must stay enabled");
    }

    [Fact]
    public void Clone_IsIndependent()
    {
        var original = new NotificationSettings { Queue = false };
        var copy = original.Clone();

        copy.Queue = true;
        copy.Errors = false;

        Assert.False(original.Queue);
        Assert.True(original.Errors);
        Assert.True(copy.Queue);
        Assert.False(copy.Errors);
    }

    [Fact]
    public void OldConfig_WithoutNotifications_EnablesEverything()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var legacy = new
        {
            version = 2,
            inDir = temp.Combine("In"),
            outDir = temp.Combine("Out"),
            processedDir = temp.Combine("Processed"),
            port = 8737,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(legacy, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var cfg = store.Load();

        Assert.NotNull(cfg.Notifications);
        Assert.True(cfg.Notifications.Enabled);
        foreach (var kind in AllKinds)
            Assert.True(cfg.Notifications.Allows(kind));
    }

    [Fact]
    public void DisabledTypes_SurviveReload()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();

        store.Update(c => c.Notifications = new NotificationSettings
        {
            NewTasks = false,
            Updates = false,
        });

        var reloaded = new ConfigStore(store.ConfigPath, temp.Path).Load();

        Assert.True(reloaded.Notifications.Enabled);
        Assert.False(reloaded.Notifications.NewTasks);
        Assert.False(reloaded.Notifications.Updates);
        Assert.True(reloaded.Notifications.ResultsAndFiles);
        Assert.True(reloaded.Notifications.PhoneConnection);
        Assert.True(reloaded.Notifications.Queue);
        Assert.True(reloaded.Notifications.Errors);
        Assert.True(reloaded.Notifications.SystemHints);
    }
}
