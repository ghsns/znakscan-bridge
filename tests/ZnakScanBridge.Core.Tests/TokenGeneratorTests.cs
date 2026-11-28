using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class TokenGeneratorTests
{
    [Fact]
    public void Create_IsUrlSafeAndWellFormed()
    {
        for (var i = 0; i < 200; i++)
        {
            var token = TokenGenerator.Create();
            Assert.Equal(43, token.Length);
            Assert.True(TokenGenerator.IsWellFormed(token));
            Assert.DoesNotContain('+', token);
            Assert.DoesNotContain('/', token);
            Assert.DoesNotContain('=', token);
        }
    }

    [Fact]
    public void Create_IsUnique()
    {
        var tokens = Enumerable.Range(0, 1000).Select(_ => TokenGenerator.Create()).ToHashSet();
        Assert.Equal(1000, tokens.Count);
    }

    [Fact]
    public void FixedTimeEquals_AcceptsOnlyExactToken()
    {
        var token = TokenGenerator.Create();
        Assert.True(TokenGenerator.FixedTimeEquals(token, token));
        Assert.False(TokenGenerator.FixedTimeEquals(token, token + "x"));
        Assert.False(TokenGenerator.FixedTimeEquals(token, token[..^1]));
        Assert.False(TokenGenerator.FixedTimeEquals(token, token.ToUpperInvariant()));
        Assert.False(TokenGenerator.FixedTimeEquals(token, null));
        Assert.False(TokenGenerator.FixedTimeEquals(null, token));
        Assert.False(TokenGenerator.FixedTimeEquals("", ""));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has space 123456789012345678901234")]
    [InlineData("has/slash/12345678901234567890")]
    [InlineData("has+plus+12345678901234567890")]
    public void IsWellFormed_RejectsBadTokens(string token)
    {
        Assert.False(TokenGenerator.IsWellFormed(token));
    }
}
