using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (data-model.md "Note on date last used", research R15, T024). The platform keeps no last-used time, so it is stored in a
/// user token: provider <c>RoleRadar.Passkeys</c>, name <c>LastUsed:</c> plus the base64url SHA-256 of the credential id (the raw id
/// never reaches a name), value an ISO 8601 UTC time. Deleted with the passkey. No schema change.
/// </summary>
public sealed class LastUsedStoreTests : IDisposable
{
    private static readonly byte[] CredentialId = Convert.FromHexString("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");
    private static readonly byte[] OtherCredentialId = Convert.FromHexString("ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100");

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly IdentityAppDbContext _db;
    private readonly ServiceProvider _provider;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 9, 10, 30, 0, TimeSpan.Zero));
    private readonly IdentityUser<Guid> _owner = new() { Id = Guid.CreateVersion7(), UserName = "last.used.owner@example.test", NormalizedUserName = "LAST.USED.OWNER@EXAMPLE.TEST" };

    public LastUsedStoreTests()
    {
        _connection.Open();
        _db = new IdentityAppDbContext(new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_db);
        services.AddIdentityCore<IdentityUser<Guid>>().AddEntityFrameworkStores<IdentityAppDbContext>();
        _provider = services.BuildServiceProvider();
        _provider.GetRequiredService<UserManager<IdentityUser<Guid>>>().CreateAsync(_owner).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Record_WritesOneUserToken_WithTheContractNameAndAnIsoUtcValue()
    {
        await NewStore().RecordAsync(_owner, CredentialId);

        var token = await _db.UserTokens.AsNoTracking().SingleAsync(t => t.UserId == _owner.Id && t.LoginProvider == "RoleRadar.Passkeys");
        var expectedName = "LastUsed:" + WebEncoders.Base64UrlEncode(SHA256.HashData(CredentialId));
        Assert.Equal(expectedName, token.Name);
        Assert.Equal(expectedName, PasskeyLastUsedStore.TokenName(CredentialId));
        Assert.EndsWith("Z", token.Value, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow(), DateTimeOffset.Parse(token.Value!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal));
    }

    [Fact]
    public async Task TheRawCredentialId_NeverAppearsInTheTokenNameOrValue()
    {
        await NewStore().RecordAsync(_owner, CredentialId);

        var token = await _db.UserTokens.AsNoTracking().SingleAsync(t => t.LoginProvider == "RoleRadar.Passkeys");
        foreach (var form in new[] { Convert.ToBase64String(CredentialId), WebEncoders.Base64UrlEncode(CredentialId), Convert.ToHexString(CredentialId), Convert.ToHexStringLower(CredentialId) })
        {
            Assert.DoesNotContain(form, token.Name, StringComparison.Ordinal);
            Assert.DoesNotContain(form, token.Value!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Get_ReturnsTheRecordedTime_AndNullWhenThePasskeyWasNeverUsed()
    {
        var store = NewStore();
        Assert.Null(await store.GetAsync(_owner, CredentialId));

        await store.RecordAsync(_owner, CredentialId);

        Assert.Equal(_clock.GetUtcNow(), await store.GetAsync(_owner, CredentialId));
        Assert.Null(await store.GetAsync(_owner, OtherCredentialId));
    }

    [Fact]
    public async Task RecordingAgain_UpdatesTheSameToken_NotAddsAnother()
    {
        var store = NewStore();
        await store.RecordAsync(_owner, CredentialId);
        _clock.Advance(TimeSpan.FromHours(3));
        await store.RecordAsync(_owner, CredentialId);

        Assert.Equal(1, await _db.UserTokens.CountAsync(t => t.LoginProvider == "RoleRadar.Passkeys"));
        Assert.Equal(_clock.GetUtcNow(), await store.GetAsync(_owner, CredentialId));
    }

    [Fact]
    public async Task Remove_DeletesOnlyThatPasskeysToken()
    {
        var store = NewStore();
        await store.RecordAsync(_owner, CredentialId);
        await store.RecordAsync(_owner, OtherCredentialId);

        await store.RemoveAsync(_owner, CredentialId);

        Assert.Null(await store.GetAsync(_owner, CredentialId));
        Assert.NotNull(await store.GetAsync(_owner, OtherCredentialId));
        Assert.Equal(1, await _db.UserTokens.CountAsync(t => t.LoginProvider == "RoleRadar.Passkeys"));
    }

    [Fact]
    public async Task RemovingATokenThatDoesNotExist_IsHarmless()
    {
        await NewStore().RemoveAsync(_owner, CredentialId);

        Assert.Equal(0, await _db.UserTokens.CountAsync(t => t.LoginProvider == "RoleRadar.Passkeys"));
    }

    private PasskeyLastUsedStore NewStore() =>
        new(_provider.GetRequiredService<UserManager<IdentityUser<Guid>>>(), _clock);

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
