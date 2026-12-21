using Microsoft.AspNetCore.Authentication;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R6, FR-021, T026). The recent sign-in marker lives in the Identity cookie's <c>AuthenticationProperties</c>
/// (the cookie's own issue time resets on sliding renewal, so it measures activity, not sign-in). One 10-minute window for every
/// credential change, measured from the sign-in. A missing, unreadable or future-dated marker gates.
/// </summary>
public sealed class RecentSignInTests
{
    private static readonly DateTimeOffset SignedIn = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeClock _clock = new(SignedIn);

    [Fact]
    public void Stamp_WritesTheUtcIso8601TimeUnderTheContractKey()
    {
        var properties = new AuthenticationProperties();

        new RecentSignIn(_clock, RecentSignIn.MaximumWindow).Stamp(properties);

        Assert.Equal("rr.signed_in_utc", RecentSignIn.MarkerKey);
        Assert.Equal("2026-12-09T10:00:00.0000000Z", properties.Items[RecentSignIn.MarkerKey]);
    }

    [Fact]
    public void AMarker_At959Passes_At1001Gates()
    {
        var recent = new RecentSignIn(_clock, RecentSignIn.MaximumWindow);
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);

        _clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.True(recent.IsRecent(properties));

        _clock.Advance(TimeSpan.FromSeconds(2)); // 10:01
        Assert.False(recent.IsRecent(properties));
    }

    [Fact]
    public void TheWindow_IsMeasuredFromTheSignIn_NotFromTheLastRequest()
    {
        var recent = new RecentSignIn(_clock, RecentSignIn.MaximumWindow);
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);

        // Activity never moves the marker: only Stamp does.
        for (var minute = 1; minute <= 10; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            _ = recent.IsRecent(properties);
        }

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(recent.IsRecent(properties));
    }

    [Fact]
    public void StampingAgain_StartsANewWindow()
    {
        var recent = new RecentSignIn(_clock, RecentSignIn.MaximumWindow);
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);
        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(recent.IsRecent(properties));

        recent.Stamp(properties);

        Assert.True(recent.IsRecent(properties));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("yesterday")]
    [InlineData("2026-12-09")]
    [InlineData("12/09/2026 10:00:00")]
    [InlineData("2026-12-09T10:00:00")] // no offset: not an unambiguous UTC time
    public void AMissingOrUnreadableMarker_Gates(string? value)
    {
        var properties = new AuthenticationProperties();
        if (value is not null)
        {
            properties.Items[RecentSignIn.MarkerKey] = value;
        }

        Assert.False(new RecentSignIn(_clock, RecentSignIn.MaximumWindow).IsRecent(properties));
    }

    [Fact]
    public void ANullPropertiesObject_Gates()
    {
        Assert.False(new RecentSignIn(_clock, RecentSignIn.MaximumWindow).IsRecent(null));
    }

    [Fact]
    public void AFutureDatedMarker_Gates()
    {
        var properties = new AuthenticationProperties();
        properties.Items[RecentSignIn.MarkerKey] = SignedIn.AddMinutes(5).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        Assert.False(new RecentSignIn(_clock, RecentSignIn.MaximumWindow).IsRecent(properties));
    }

    [Fact]
    public void AShorterWindow_GatesSooner()
    {
        var recent = new RecentSignIn(_clock, TimeSpan.FromSeconds(5));
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);

        _clock.Advance(TimeSpan.FromSeconds(4));
        Assert.True(recent.IsRecent(properties));

        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(recent.IsRecent(properties));
    }

    [Fact]
    public void TheConstructor_RefusesAWindowAboveTenMinutesOrBelowOneSecond()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecentSignIn(_clock, TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecentSignIn(_clock, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecentSignIn(_clock, TimeSpan.FromSeconds(-1)));
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
