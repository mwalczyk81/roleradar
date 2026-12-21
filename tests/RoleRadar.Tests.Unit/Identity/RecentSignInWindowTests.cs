using Microsoft.AspNetCore.Authentication;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (contracts/configuration.md, research R6, T026). <c>Identity:Account:RecentSignInWindowSeconds</c> exists only so a
/// browser test of the gate can run in seconds. It is bounded to 1 to 600 seconds and can only shorten the 10-minute window: no
/// input produces an effective window above 10 minutes, and an invalid value stops startup with a clear message.
/// </summary>
public sealed class RecentSignInWindowTests
{
    [Theory]
    [InlineData("1", 1)]
    [InlineData("5", 5)]
    [InlineData("599", 599)]
    [InlineData("600", 600)]
    [InlineData("0600", 600)]
    public void AValueFrom1To600Seconds_IsThatManySeconds(string setting, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), RecentSignIn.ResolveWindow(setting));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoSetting_MeansTheFullTenMinutes(string? setting)
    {
        Assert.Equal(TimeSpan.FromMinutes(10), RecentSignIn.ResolveWindow(setting));
        Assert.Equal(TimeSpan.FromMinutes(10), RecentSignIn.MaximumWindow);
        Assert.Equal("Identity:Account:RecentSignInWindowSeconds", RecentSignIn.WindowSettingName);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("601")]
    [InlineData("3600")]
    [InlineData("86400")]
    [InlineData("2147483647")] // int.MaxValue
    [InlineData("99999999999999999999")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("1e2")]
    [InlineData("+5")]
    [InlineData(" 5")]
    [InlineData("5 ")]
    [InlineData("5s")]
    public void AnInvalidOrTooLargeValue_IsRejected_WithAClearMessage(string setting)
    {
        var error = Assert.Throws<InvalidOperationException>(() => RecentSignIn.ResolveWindow(setting));

        Assert.Contains("Identity:Account:RecentSignInWindowSeconds", error.Message, StringComparison.Ordinal);
        Assert.Contains("1 to 600", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALargerValueNeverLengthensTheWindow()
    {
        // Every input either resolves to at most ten minutes or is rejected: nothing yields a longer window.
        var inputs = new[] { null, "", "1", "600", "601", "3600", "2147483647", "-5", "abc", "1e9", "00000000000000000000000600" };
        foreach (var input in inputs)
        {
            TimeSpan? window = null;
            try
            {
                window = RecentSignIn.ResolveWindow(input);
            }
            catch (InvalidOperationException)
            {
            }

            Assert.True(window is null || window <= RecentSignIn.MaximumWindow, $"'{input}' produced a window above ten minutes: {window}.");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("600")]
    [InlineData("300")]
    [InlineData("1")]
    public void At1001_ARequestIsGated_WhateverTheSetting(string? setting)
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
        var recent = new RecentSignIn(clock, RecentSignIn.ResolveWindow(setting));
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);

        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        Assert.False(recent.IsRecent(properties));
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
