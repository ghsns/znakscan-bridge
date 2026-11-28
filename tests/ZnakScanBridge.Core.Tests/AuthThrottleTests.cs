using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class AuthThrottleTests
{
    [Fact]
    public void BlocksAfterLimit_AndUnblocksAfterWindow()
    {
        var clock = new TestClock();
        var throttle = new AuthThrottle(3, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), clock);

        Assert.False(throttle.IsBlocked("ip"));
        throttle.RegisterFailure("ip");
        throttle.RegisterFailure("ip");
        throttle.RegisterFailure("ip");
        Assert.True(throttle.IsBlocked("ip"));

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.False(throttle.IsBlocked("ip"));
    }

    [Fact]
    public void Reset_ClearsFailures()
    {
        var clock = new TestClock();
        var throttle = new AuthThrottle(2, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), clock);

        throttle.RegisterFailure("a");
        throttle.RegisterFailure("a");
        Assert.True(throttle.IsBlocked("a"));

        throttle.Reset("a");
        Assert.False(throttle.IsBlocked("a"));
    }

    [Fact]
    public void WindowExpiry_ResetsCounter()
    {
        var clock = new TestClock();
        var throttle = new AuthThrottle(2, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), clock);

        throttle.RegisterFailure("b");
        clock.Advance(TimeSpan.FromMinutes(2));
        throttle.RegisterFailure("b");
        Assert.False(throttle.IsBlocked("b"));
    }

    [Fact]
    public void DifferentKeys_AreIndependent()
    {
        var clock = new TestClock();
        var throttle = new AuthThrottle(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), clock);

        throttle.RegisterFailure("a");
        Assert.True(throttle.IsBlocked("a"));
        Assert.False(throttle.IsBlocked("b"));
    }
}
