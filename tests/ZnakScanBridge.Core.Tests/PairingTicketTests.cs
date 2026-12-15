using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// The QR secret of Bridge 1.2.9: random, single use, five minutes, stored as a
/// SHA-256 hash only. A photo of the QR must not re-pair a revoked phone.
/// </summary>
public sealed class PairingTicketTests
{
    [Fact]
    public void Ticket_IsRandomBase64Url_AndOnlyTheHashIsExposed()
    {
        using var ticket = new PairingTicket(autoRotate: false);
        var value = ticket.Current;

        Assert.StartsWith(PairingTicket.Prefix, value);
        var payload = value[PairingTicket.Prefix.Length..];
        Assert.Equal(32, payload.Length);          // 24 bytes → 32 base64url chars
        Assert.All(payload, c => Assert.True(char.IsLetterOrDigit(c) || c is '-' or '_'));

        Assert.StartsWith(DeviceTokens.HashPrefix, ticket.CurrentHash);
        Assert.DoesNotContain(value, ticket.CurrentHash);
        Assert.Equal(PairingTicket.HashOf(value), ticket.CurrentHash);

        using var other = new PairingTicket(autoRotate: false);
        Assert.NotEqual(value, other.Current);
    }

    [Fact]
    public void Ticket_IsSingleUse_AndRotatesOnSuccess()
    {
        using var ticket = new PairingTicket(autoRotate: false);
        var first = ticket.Current;

        Assert.True(ticket.Redeem(first, out var status));
        Assert.Equal(PairingTicketStatus.Ok, status);
        Assert.NotEqual(first, ticket.Current);

        Assert.False(ticket.Redeem(first, out var again));
        Assert.Equal(PairingTicketStatus.Used, again);

        Assert.True(ticket.Redeem(ticket.Current, out var fresh));
        Assert.Equal(PairingTicketStatus.Ok, fresh);
    }

    [Fact]
    public void Ticket_ExpiresAfterFiveMinutes()
    {
        var clock = new TestClock();
        using var ticket = new PairingTicket(TimeSpan.FromMinutes(5), clock, autoRotate: false);
        var value = ticket.Current;

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(PairingTicketStatus.Ok, ticket.Inspect(value));
        Assert.True(ticket.Remaining <= TimeSpan.FromMinutes(1));

        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, ticket.Remaining);
        Assert.False(ticket.Redeem(value, out var status));
        Assert.Equal(PairingTicketStatus.Expired, status);
        // A dead QR is replaced so the window shows a working one.
        Assert.NotEqual(value, ticket.Current);
    }

    [Fact]
    public void Ticket_RotationInvalidatesTheOldQr()
    {
        using var ticket = new PairingTicket(autoRotate: false);
        var first = ticket.Current;
        var rotated = 0;
        ticket.Changed += () => rotated++;

        var second = ticket.Rotate();

        Assert.NotEqual(first, second);
        Assert.Equal(1, rotated);
        Assert.False(ticket.Redeem(first, out var status));
        Assert.Equal(PairingTicketStatus.Expired, status);
        Assert.True(ticket.Redeem(second, out _));
    }

    [Fact]
    public void Inspect_DoesNotBurnTheTicket()
    {
        using var ticket = new PairingTicket(autoRotate: false);
        var value = ticket.Current;

        Assert.Equal(PairingTicketStatus.Ok, ticket.Inspect(value));
        Assert.Equal(PairingTicketStatus.Ok, ticket.Inspect(value));
        Assert.True(ticket.Redeem(value, out var status));
        Assert.Equal(PairingTicketStatus.Ok, status);

        Assert.Equal(PairingTicketStatus.Used, ticket.Inspect(value));
        Assert.Equal(PairingTicketStatus.Invalid, ticket.Inspect("pt1_someone-elses-ticket"));
        Assert.Equal(PairingTicketStatus.Invalid, ticket.Inspect(null));
    }

    [Fact]
    public void Revoke_KillsEveryKnownTicket()
    {
        using var ticket = new PairingTicket(autoRotate: false);
        var used = ticket.Current;
        Assert.True(ticket.Redeem(used, out _));
        var unused = ticket.Current;

        ticket.Revoke();

        Assert.Equal(PairingTicketStatus.Expired, ticket.Inspect(unused));
        Assert.NotEqual(unused, ticket.Current);
    }

    [Fact]
    public async Task ConcurrentRedeem_OfTheSameTicket_AcceptsOnlyOne()
    {
        for (var round = 0; round < 100; round++)
        {
            using var ticket = new PairingTicket(autoRotate: false);
            var value = ticket.Current;
            using var barrier = new Barrier(2);
            var results = new bool[2];
            var statuses = new PairingTicketStatus[2];

            var tasks = new[]
            {
                Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    results[0] = ticket.Redeem(value, out statuses[0]);
                }),
                Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    results[1] = ticket.Redeem(value, out statuses[1]);
                }),
            };
            await Task.WhenAll(tasks);

            Assert.Equal(1, results.Count(r => r));
            var loser = results[0] ? 1 : 0;
            Assert.Equal(PairingTicketStatus.Used, statuses[loser]);
            Assert.NotEqual(value, ticket.Current);
        }
    }

    [Fact]
    public void Timer_RotatesWithinLifetime()
    {
        using var ticket = new PairingTicket(TimeSpan.FromMilliseconds(150));
        var first = ticket.Current;
        using var rotated = new ManualResetEventSlim(false);
        ticket.Changed += () => rotated.Set();

        Assert.True(rotated.Wait(TimeSpan.FromSeconds(5)), "pairing ticket did not rotate");
        Assert.NotEqual(first, ticket.Current);
        Assert.Equal(PairingTicketStatus.Expired, ticket.Inspect(first));
    }
}
