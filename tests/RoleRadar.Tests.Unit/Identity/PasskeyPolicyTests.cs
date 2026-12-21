using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (data-model.md "Rules that live in our code", FR-017, FR-019, FR-025). The pure rules: the cap, the name rules and
/// the last-working-method guard. No I/O. The "no authenticator" state is built directly here, because in normal use an
/// authenticator is always enrolled (create-owner, re-enrolment and recovery all end with one).
/// </summary>
public sealed class PasskeyPolicyTests
{
    [Fact]
    public void AtMost10PasskeysPerUser_TheEleventhIsRefused()
    {
        Assert.Equal(10, PasskeyPolicy.MaxPasskeys);
        Assert.True(PasskeyPolicy.CanAdd(0));
        Assert.True(PasskeyPolicy.CanAdd(9));
        Assert.False(PasskeyPolicy.CanAdd(10));
        Assert.False(PasskeyPolicy.CanAdd(11));
    }

    [Theory]
    [InlineData("My laptop", "My laptop")]
    [InlineData("  My laptop  ", "My laptop")]
    [InlineData("a", "a")]
    [InlineData("<b>x</b>", "<b>x</b>")] // plain text only: stored as typed, escaped when shown (FR-017)
    [InlineData("Phone 📱", "Phone 📱")]
    public void AValidName_IsTrimmed_AndKeptAsPlainText(string input, string expected)
    {
        Assert.True(PasskeyPolicy.TryNormalizeName(input, out var name));
        Assert.Equal(expected, name);
    }

    [Fact]
    public void ANameOfExactly40Characters_IsAccepted_And41IsNot()
    {
        Assert.True(PasskeyPolicy.TryNormalizeName(new string('n', 40), out _));
        Assert.False(PasskeyPolicy.TryNormalizeName(new string('n', 41), out _));
        Assert.Equal(40, PasskeyPolicy.MaxNameLength);
    }

    [Fact]
    public void TheLimitCountsCharactersNotUtf16Units()
    {
        var fortyEmoji = string.Concat(Enumerable.Repeat("📱", 40));

        Assert.True(PasskeyPolicy.TryNormalizeName(fortyEmoji, out _));
        Assert.False(PasskeyPolicy.TryNormalizeName(fortyEmoji + "📱", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("two\nlines")]
    [InlineData("tab\there")]
    [InlineData("nul\0inside")]
    [InlineData("del\u007finside")]
    [InlineData("c1\u0085control")]
    public void ANameThatIsEmptyOrHasAControlCharacter_IsRejected(string? input)
    {
        Assert.False(PasskeyPolicy.TryNormalizeName(input, out var name));
        Assert.Equal(string.Empty, name);
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(0, true, 1)]
    [InlineData(1, false, 1)]
    [InlineData(1, true, 2)]
    [InlineData(10, true, 11)]
    public void WorkingMethods_IsThePasskeyCountPlusOneWhenAnAuthenticatorKeyExists(int passkeys, bool authenticator, int expected)
    {
        Assert.Equal(expected, PasskeyPolicy.WorkingMethods(passkeys, authenticator));
    }

    [Theory]
    [InlineData(1, true, true)]    // an authenticator remains, so the last passkey may go
    [InlineData(2, false, true)]   // another passkey remains
    [InlineData(3, false, true)]
    [InlineData(1, false, false)]  // the state built directly in tests: the only method would be removed
    [InlineData(0, true, false)]   // nothing to remove
    [InlineData(0, false, false)]
    public void CanRemove_RefusesWhenItWouldLeaveNoWorkingMethod(int passkeys, bool authenticator, bool expected)
    {
        Assert.Equal(expected, PasskeyPolicy.CanRemove(passkeys, authenticator));
    }
}
