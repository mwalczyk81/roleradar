using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R4 and R5, FR-002 to FR-005, T047). What happens to the platform's assertion result before a session is created.
/// A passkey sign-in counts only when the assertion succeeded, the device verified the user (whatever the configuration says), the
/// account is not locked out and may sign in. Every refusal carries ONE fixed reason. A rejected assertion for a credential we know
/// counts as a failed attempt (the existing lockout rules); one for an unknown or unreadable credential counts against no account. The
/// platform result carries no user on failure, so the credential id is read from the posted JSON's id field only to look the account up.
/// </summary>
public sealed class PasskeySignInPolicyTests : IDisposable
{
    private static readonly byte[] KnownId = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray();
    private static readonly byte[] UnknownId = Enumerable.Range(101, 32).Select(n => (byte)n).ToArray();

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly IdentityAppDbContext _db;
    private ServiceProvider? _provider;
    private readonly IdentityUser<Guid> _owner = new() { Id = Guid.CreateVersion7(), UserName = "policy.owner@example.test", NormalizedUserName = "POLICY.OWNER@EXAMPLE.TEST", Email = "policy.owner@example.test", NormalizedEmail = "POLICY.OWNER@EXAMPLE.TEST", LockoutEnabled = true };

    public PasskeySignInPolicyTests()
    {
        _connection.Open();
        _db = new IdentityAppDbContext(new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider?.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private (PasskeySignInPolicy Policy, UserManager<IdentityUser<Guid>> Users, PasskeyLastUsedStore LastUsed, IdentityUser<Guid> Owner) Build(bool requireConfirmedEmail = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_db);
        services.AddHttpContextAccessor();
        services.AddAuthentication();
        services.AddIdentityCore<IdentityUser<Guid>>(options =>
            {
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.SignIn.RequireConfirmedEmail = requireConfirmedEmail;
            })
            .AddEntityFrameworkStores<IdentityAppDbContext>()
            .AddSignInManager();
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = provider };
        var users = provider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        users.CreateAsync(_owner).GetAwaiter().GetResult();
        users.AddOrUpdatePasskeyAsync(_owner, Passkey(KnownId, verified: true, signCount: 1)).GetAwaiter().GetResult();
        var lastUsed = new PasskeyLastUsedStore(users, TimeProvider.System);
        var policy = new PasskeySignInPolicy(users, provider.GetRequiredService<SignInManager<IdentityUser<Guid>>>(), lastUsed);
        _provider = provider; // kept alive for the fixture's lifetime
        return (policy, users, lastUsed, _owner);
    }

    [Fact]
    public async Task AVerifiedAssertion_IsAllowed_ResetsTheFailureCount_RecordsLastUsed_AndStoresTheNewSignCount()
    {
        var (policy, users, lastUsed, owner) = Build();
        await users.AccessFailedAsync(owner);
        await users.AccessFailedAsync(owner);

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Success(Passkey(KnownId, verified: true, signCount: 7), owner), JsonFor(KnownId));

        Assert.True(decision.Allowed);
        Assert.Null(decision.Reason);
        Assert.Same(owner, decision.User);
        Assert.Equal(0, await users.GetAccessFailedCountAsync(owner));
        Assert.NotNull(await lastUsed.GetAsync(owner, KnownId));
        Assert.Equal(7u, (await users.GetPasskeyAsync(owner, KnownId))!.SignCount);
    }

    [Fact]
    public async Task WithoutUserVerification_TheAssertionIsRefused_WhateverTheConfiguration_AndCountsAsAFailedAttempt()
    {
        var (policy, users, lastUsed, owner) = Build();

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Success(Passkey(KnownId, verified: false, signCount: 2), owner), JsonFor(KnownId));

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.UserVerificationMissing, decision.Reason);
        Assert.Same(owner, decision.User);
        Assert.Equal(1, await users.GetAccessFailedCountAsync(owner));
        Assert.Null(await lastUsed.GetAsync(owner, KnownId));
    }

    [Fact]
    public async Task ALockedOutAccount_IsRefused_EvenWithAValidAssertion_AndNothingIsRecorded()
    {
        var (policy, users, lastUsed, owner) = Build();
        await users.SetLockoutEndDateAsync(owner, DateTimeOffset.UtcNow.AddMinutes(10));

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Success(Passkey(KnownId, verified: true, signCount: 3), owner), JsonFor(KnownId));

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.LockedOut, decision.Reason);
        Assert.Null(await lastUsed.GetAsync(owner, KnownId));
        Assert.Equal(1u, (await users.GetPasskeyAsync(owner, KnownId))!.SignCount);
    }

    [Fact]
    public async Task AnAccountThatMayNotSignIn_IsRefused_AsNotAllowed()
    {
        var (policy, _, _, owner) = Build(requireConfirmedEmail: true); // the email is not confirmed

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Success(Passkey(KnownId, verified: true, signCount: 3), owner), JsonFor(KnownId));

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.NotAllowed, decision.Reason);
    }

    [Fact]
    public async Task AFailedAssertionForAKnownCredential_IsAssertionInvalid_NamesTheAccount_AndCountsAsAFailedAttempt()
    {
        var (policy, users, _, owner) = Build();

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Fail<IdentityUser<Guid>>(new PasskeyException("bad signature")), JsonFor(KnownId));

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.AssertionInvalid, decision.Reason);
        Assert.Equal(owner.Id, decision.User!.Id);
        Assert.Equal(1, await users.GetAccessFailedCountAsync(owner));
        Assert.False(decision.LockedOutNow);
    }

    [Fact]
    public async Task TheFifthFailure_LocksTheAccount_AndSaysSo()
    {
        var (policy, users, _, owner) = Build();
        for (var i = 0; i < 4; i++)
        {
            await users.AccessFailedAsync(owner);
        }

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Fail<IdentityUser<Guid>>(new PasskeyException("bad")), JsonFor(KnownId));

        Assert.Equal(SecurityEventReasons.AssertionInvalid, decision.Reason);
        Assert.True(decision.LockedOutNow);
        Assert.True(await users.IsLockedOutAsync(owner));
    }

    [Fact]
    public async Task AFailedAssertionForAnUnknownCredential_NamesNoAccount_AndCountsAgainstNoLockout()
    {
        var (policy, users, _, owner) = Build();

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Fail<IdentityUser<Guid>>(new PasskeyException("unknown")), JsonFor(UnknownId));

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.UnknownCredential, decision.Reason);
        Assert.Null(decision.User);
        Assert.Equal(0, await users.GetAccessFailedCountAsync(owner));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"rawId\":\"%%not base64url%%\"}")]
    [InlineData("{\"rawId\":\"\"}")]
    [InlineData("{\"rawId\":42}")]
    public async Task AnUnreadableCredential_IsMalformed_AndCountsAgainstNoAccount(string? json)
    {
        var (policy, users, _, owner) = Build();

        var decision = await policy.EvaluateAsync(PasskeyAssertionResult.Fail<IdentityUser<Guid>>(new PasskeyException("unreadable")), json);

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityEventReasons.Malformed, decision.Reason);
        Assert.Null(decision.User);
        Assert.Equal(0, await users.GetAccessFailedCountAsync(owner));
    }

    private static string JsonFor(byte[] credentialId) =>
        JsonSerializer.Serialize(new { id = WebEncoders.Base64UrlEncode(credentialId), rawId = WebEncoders.Base64UrlEncode(credentialId), type = "public-key" });

    private static UserPasskeyInfo Passkey(byte[] credentialId, bool verified, uint signCount) => new(
        credentialId: credentialId,
        publicKey: [1, 2, 3],
        createdAt: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        signCount: signCount,
        transports: ["internal"],
        isUserVerified: verified,
        isBackupEligible: false,
        isBackedUp: false,
        attestationObject: [9],
        clientDataJson: [8]);
}
