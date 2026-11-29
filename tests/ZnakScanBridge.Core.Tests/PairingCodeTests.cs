using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class PairingCodeTests
{
    [Fact]
    public void Code_IsSixDigits_AndRotatesInvalidatingTheOldOne()
    {
        using var code = new PairingCode(autoRotate: false);
        var first = code.Current;

        Assert.Matches("^[0-9]{6}$", first);
        Assert.True(code.Matches(first));
        Assert.True(code.Matches($"{first[..3]} {first[3..]}"));
        Assert.True(code.Matches($"{first[..3]}-{first[3..]}"));
        Assert.False(code.Matches(first == "000000" ? "111111" : "000000"));

        var next = code.Rotate();
        Assert.Matches("^[0-9]{6}$", next);
        Assert.True(code.Matches(next));
        Assert.False(code.Matches(first));
    }

    [Fact]
    public void Display_AddsReadableSpace()
    {
        Assert.Equal("123 456", PairingCode.Display("123456"));
        Assert.Equal("1234567", PairingCode.Display("1234567"));
    }

    [Fact]
    public void Timer_RotatesWithinLifetime()
    {
        using var code = new PairingCode(TimeSpan.FromMilliseconds(150));
        var first = code.Current;
        using var rotated = new ManualResetEventSlim(false);
        code.Changed += () => rotated.Set();

        Assert.True(rotated.Wait(TimeSpan.FromSeconds(5)), "pairing code did not rotate");
        Assert.NotEqual(first, code.Current);
        Assert.False(code.Matches(first));
    }
}
