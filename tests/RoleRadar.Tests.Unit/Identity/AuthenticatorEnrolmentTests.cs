using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R13, FR-015, FR-020, T030). Re-enrolment shows a new key and checks its first code BEFORE the stored key is
/// replaced. The platform provider verifies only the stored key, so the candidate is checked with the same provider over a throwaway
/// in-memory store that holds only the candidate. No TOTP maths is written here. Nothing in this class touches a database, so the
/// stored key is untouched in every case by construction.
/// </summary>
public sealed class AuthenticatorEnrolmentTests
{
    private static readonly Guid Owner = Guid.Parse("0199a1b2-0000-7000-8000-000000000001");
    private static readonly Guid Stranger = Guid.Parse("0199a1b2-0000-7000-8000-000000000002");

    private readonly EphemeralDataProtectionProvider _provider = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Begin_GeneratesABase32Key_AndAnOtpAuthUriWithNoQrImage()
    {
        var candidate = NewEnrolment().Begin(Owner, "enrol.owner@example.test");

        Assert.Matches(new Regex("^[A-Z2-7]{32}$"), candidate.Key);
        Assert.StartsWith("otpauth://totp/", candidate.EnrolmentUri, StringComparison.Ordinal);
        Assert.Contains($"secret={candidate.Key}", candidate.EnrolmentUri, StringComparison.Ordinal);
        Assert.Contains("issuer=RoleRadar", candidate.EnrolmentUri, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image", candidate.EnrolmentUri, StringComparison.Ordinal);
    }

    [Fact]
    public void Begin_GivesADifferentKeyEachTime()
    {
        var enrolment = NewEnrolment();

        Assert.NotEqual(enrolment.Begin(Owner, "a@example.test").Key, enrolment.Begin(Owner, "a@example.test").Key);
    }

    [Fact]
    public async Task Confirm_AcceptsAValidCodeOfTheCandidateKey()
    {
        var enrolment = NewEnrolment();
        var candidate = enrolment.Begin(Owner, "enrol.owner@example.test");

        Assert.True(await enrolment.ConfirmAsync(candidate.Key, TotpTestCodes.Current(candidate.Key)));
    }

    [Fact]
    public async Task Confirm_RefusesAWrongEmptyOrMalformedCode()
    {
        var enrolment = NewEnrolment();
        var candidate = enrolment.Begin(Owner, "enrol.owner@example.test");
        var accepted = Enumerable.Range(-2, 5).Select(offset => TotpTestCodes.Current(candidate.Key, offset)).ToHashSet(StringComparer.Ordinal);
        var wrong = Enumerable.Range(0, 1_000_000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(code => !accepted.Contains(code));

        Assert.False(await enrolment.ConfirmAsync(candidate.Key, wrong));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, string.Empty));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, "   "));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, null));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, "abcdef"));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, "12345"));
        Assert.False(await enrolment.ConfirmAsync(candidate.Key, "1234567"));
    }

    [Fact]
    public async Task Confirm_RefusesACodeFromTheOldKey()
    {
        var enrolment = NewEnrolment();
        var candidate = enrolment.Begin(Owner, "enrol.owner@example.test");
        var accepted = Enumerable.Range(-2, 5).Select(offset => TotpTestCodes.Current(candidate.Key, offset)).ToHashSet(StringComparer.Ordinal);

        // A different key whose current code is not also valid for the candidate (a chance clash would make this test lie).
        string oldKey;
        do
        {
            oldKey = enrolment.Begin(Owner, "old@example.test").Key;
        }
        while (accepted.Contains(TotpTestCodes.Current(oldKey)));

        Assert.False(await enrolment.ConfirmAsync(candidate.Key, TotpTestCodes.Current(oldKey)));
    }

    [Fact]
    public void TheCandidateField_IsValidForTenMinutesAndBoundToTheUser()
    {
        var enrolment = NewEnrolment();
        var candidate = enrolment.Begin(Owner, "enrol.owner@example.test");

        _clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.True(enrolment.TryReadCandidate(Owner, candidate.ProtectedField, out var key));
        Assert.Equal(candidate.Key, key);

        _clock.Advance(TimeSpan.FromSeconds(2)); // 10:01
        Assert.False(enrolment.TryReadCandidate(Owner, candidate.ProtectedField, out var expired));
        Assert.Empty(expired);
    }

    [Fact]
    public void ThePlainKey_IsNotInTheProtectedField()
    {
        var candidate = NewEnrolment().Begin(Owner, "enrol.owner@example.test");

        Assert.DoesNotContain(candidate.Key, candidate.ProtectedField, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnotherUsersTamperedOrForeignField_IsRejected()
    {
        var enrolment = NewEnrolment();
        var candidate = enrolment.Begin(Owner, "enrol.owner@example.test");
        var flipped = candidate.ProtectedField[..10] + (candidate.ProtectedField[10] == 'A' ? 'B' : 'A') + candidate.ProtectedField[11..];
        var foreign = WebEncoders.Base64UrlEncode(_provider.CreateProtector("Some.Other.Purpose").Protect(new byte[48]));

        Assert.False(enrolment.TryReadCandidate(Stranger, candidate.ProtectedField, out _));
        Assert.False(enrolment.TryReadCandidate(Owner, flipped, out _));
        Assert.False(enrolment.TryReadCandidate(Owner, foreign, out _));
        Assert.False(enrolment.TryReadCandidate(Owner, null, out _));
        Assert.False(enrolment.TryReadCandidate(Owner, "", out _));
        Assert.False(enrolment.TryReadCandidate(Owner, "garbage !!", out _));
    }

    private AuthenticatorEnrolment NewEnrolment() => new(_provider, _clock);

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
