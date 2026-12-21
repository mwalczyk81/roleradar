using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R15, T022). The passkey list never shows a credential id. Each row carries an opaque Data Protection handle,
/// purpose <c>RoleRadar.Passkeys.Handle</c>, bound to the user and valid 15 minutes, that the rename and remove forms post back.
/// A wrong, expired, foreign or tampered handle is refused. Time comes from a test clock (the in-repo FakeClock pattern).
/// </summary>
public sealed class PasskeyHandleTests
{
    private static readonly byte[] CredentialId = Convert.FromHexString("9f1c2b7a4d5e60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9");
    private static readonly Guid Owner = Guid.Parse("0199a1b2-0000-7000-8000-000000000001");
    private static readonly Guid Stranger = Guid.Parse("0199a1b2-0000-7000-8000-000000000002");

    private readonly EphemeralDataProtectionProvider _provider = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void AFreshHandle_ReturnsTheCredentialIdToItsOwner_OnTheServerOnly()
    {
        var handles = new PasskeyHandle(_provider, _clock);

        var handle = handles.Protect(Owner, CredentialId);

        Assert.True(handles.TryUnprotect(Owner, handle, out var credentialId));
        Assert.Equal(CredentialId, credentialId);
    }

    [Fact]
    public void TheProtectedText_NeverContainsTheCredentialIdInAnyForm()
    {
        var handle = new PasskeyHandle(_provider, _clock).Protect(Owner, CredentialId);

        foreach (var form in new[]
        {
            Convert.ToBase64String(CredentialId),
            WebEncoders.Base64UrlEncode(CredentialId),
            Convert.ToHexString(CredentialId),
            Convert.ToHexStringLower(CredentialId),
        })
        {
            Assert.DoesNotContain(form, handle, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AHandle_IsValidFor15Minutes()
    {
        var handles = new PasskeyHandle(_provider, _clock);
        var handle = handles.Protect(Owner, CredentialId);

        _clock.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        Assert.True(handles.TryUnprotect(Owner, handle, out _));

        _clock.Advance(TimeSpan.FromSeconds(2)); // 15:01
        Assert.False(handles.TryUnprotect(Owner, handle, out var credentialId));
        Assert.Empty(credentialId);
    }

    [Fact]
    public void AnotherUsersHandle_IsRejected()
    {
        var handles = new PasskeyHandle(_provider, _clock);

        Assert.False(handles.TryUnprotect(Stranger, handles.Protect(Owner, CredentialId), out _));
    }

    [Fact]
    public void ATamperedHandle_IsRejected()
    {
        var handles = new PasskeyHandle(_provider, _clock);
        var handle = handles.Protect(Owner, CredentialId);
        var flipped = handle[..10] + (handle[10] == 'A' ? 'B' : 'A') + handle[11..];

        Assert.False(handles.TryUnprotect(Owner, flipped, out _));
        Assert.False(handles.TryUnprotect(Owner, handle[..^4], out _));
    }

    [Fact]
    public void AValueProtectedForAnotherPurpose_IsRejected()
    {
        var foreign = WebEncoders.Base64UrlEncode(_provider.CreateProtector("Some.Other.Purpose").Protect(RandomNumberGenerator.GetBytes(64)));

        Assert.False(new PasskeyHandle(_provider, _clock).TryUnprotect(Owner, foreign, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]
    public void GarbageOrMissingText_IsRejectedWithoutThrowing(string? garbage)
    {
        Assert.False(new PasskeyHandle(_provider, _clock).TryUnprotect(Owner, garbage, out _));
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
