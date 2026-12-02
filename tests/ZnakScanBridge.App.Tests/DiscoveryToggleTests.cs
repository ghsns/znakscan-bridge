using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class DiscoveryToggleTests
{
    [Fact]
    public void DiscoveryBeacon_FollowsTheSetting_WithoutRestart()
    {
        using var env = new TestEnvironment(withForm: false);

        // Default is on, but the app has not been started here: the beacon is off.
        Assert.True(env.App.Config.Current.LanDiscoveryEnabled);
        Assert.False(env.App.IsDiscoveryRunning);

        env.App.Config.Update(c => c.LanDiscoveryEnabled = true);
        env.App.ApplyDiscoverySetting(env.App.Config.Current);
        Assert.True(env.App.IsDiscoveryRunning);

        env.App.Config.Update(c => c.LanDiscoveryEnabled = false);
        env.App.ApplyDiscoverySetting(env.App.Config.Current);
        Assert.False(env.App.IsDiscoveryRunning);

        // And it can be switched back on without a restart.
        env.App.Config.Update(c => c.LanDiscoveryEnabled = true);
        env.App.ApplyDiscoverySetting(env.App.Config.Current);
        Assert.True(env.App.IsDiscoveryRunning);
    }
}
