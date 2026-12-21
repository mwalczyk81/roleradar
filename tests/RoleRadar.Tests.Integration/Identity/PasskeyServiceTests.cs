using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016 (research R12, FR-019, FR-023, FR-025, T028). Add, rename and remove each run in ONE exclusive transaction that takes the
/// write lock before it counts, so the cap of 10 and the last-working-method guard hold under concurrent requests. Two contexts on one
/// temp SQLite file stand for two simultaneous requests. Passkeys are fictional <see cref="UserPasskeyInfo"/> values; nothing here
/// touches a running stack.
/// </summary>
[Trait("Lane", "default")]
public sealed class PasskeyServiceTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rrtest_passkey_service_{Guid.NewGuid():N}.db");
    private readonly List<IDisposable> _disposables = [];
    private readonly IdentityUser<Guid> _owner = new() { Id = Guid.CreateVersion7(), UserName = "service.owner@example.test", NormalizedUserName = "SERVICE.OWNER@EXAMPLE.TEST" };

    public PasskeyServiceTests()
    {
        using var setup = NewScope(loadOwner: false);
        setup.Db.Database.Migrate();
        setup.Users.CreateAsync(_owner).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
        {
            try { File.Delete(_file + suffix); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Add_StoresThePasskeyWithATrimmedName_AndListsItWithNoLastUsedTime()
    {
        using var scope = NewScope();

        var outcome = await scope.Service.AddAsync(scope.Owner, Fixture(1), "  My laptop  ");

        Assert.Equal(PasskeyAddOutcome.Added, outcome);
        var listing = Assert.Single(await scope.Service.ListAsync(scope.Owner));
        Assert.Equal("My laptop", listing.Name);
        Assert.Equal(Fixture(1).CredentialId, listing.CredentialId);
        Assert.Null(listing.LastUsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\nname")]
    public async Task Add_WithAnInvalidName_StoresNothing(string name)
    {
        using var scope = NewScope();

        Assert.Equal(PasskeyAddOutcome.InvalidName, await scope.Service.AddAsync(scope.Owner, Fixture(1), name));
        Assert.Empty(await scope.Service.ListAsync(scope.Owner));
    }

    [Fact]
    public async Task TheEleventhPasskey_IsRefused_AndTenRowsStay()
    {
        using var scope = NewScope();
        await SeedAsync(scope, 10);

        Assert.Equal(PasskeyAddOutcome.LimitReached, await scope.Service.AddAsync(scope.Owner, Fixture(11), "Eleventh"));
        Assert.Equal(10, (await scope.Service.ListAsync(scope.Owner)).Count);
    }

    [Fact]
    public async Task ARepeatedCredentialId_IsRefusedAsDeviceRefused_AndTheOriginalIsNotOverwritten()
    {
        using var scope = NewScope();
        await scope.Service.AddAsync(scope.Owner, Fixture(1), "Original");

        var outcome = await scope.Service.AddAsync(scope.Owner, Fixture(1), "Duplicate");

        Assert.Equal(PasskeyAddOutcome.DeviceRefused, outcome);
        var listing = Assert.Single(await scope.Service.ListAsync(scope.Owner));
        Assert.Equal("Original", listing.Name);
    }

    [Fact]
    public async Task TwoParallelAddsAtNinePasskeys_GiveExactlyOneSuccess_AndTenRows()
    {
        // Several rounds: a missing lock can pass one round by luck, not all of them.
        for (var round = 0; round < 6; round++)
        {
            using var reset = NewScope();
            await ClearAsync(reset);
            await SeedAsync(reset, 9);

            using var first = NewScope();
            using var second = NewScope();
            var outcomes = await Task.WhenAll(
                Attempt(() => first.Service.AddAsync(first.Owner, Fixture(100 + round * 2), "Racer one")),
                Attempt(() => second.Service.AddAsync(second.Owner, Fixture(101 + round * 2), "Racer two")));

            // By name: the winner is Added and the loser RETURNS LimitReached. A thrown busy error would show as "threw ...".
            Assert.Equal(["Added", "LimitReached"], outcomes.Order(StringComparer.Ordinal).ToArray());
            using var check = NewScope();
            Assert.Equal(10, (await check.Service.ListAsync(check.Owner)).Count);
        }
    }

    [Fact]
    public async Task TwoParallelRemovalsOfTheLastTwoPasskeys_WithNoAuthenticator_CannotBothSucceed()
    {
        for (var round = 0; round < 6; round++)
        {
            using var reset = NewScope();
            await ClearAsync(reset);
            await SeedAsync(reset, 2);
            await RemoveAuthenticatorKeyAsync(reset);

            using var first = NewScope();
            using var second = NewScope();
            var outcomes = await Task.WhenAll(
                Attempt(() => first.Service.RemoveAsync(first.Owner, Fixture(1).CredentialId)),
                Attempt(() => second.Service.RemoveAsync(second.Owner, Fixture(2).CredentialId)));

            Assert.Equal(["Done", "LastMethod"], outcomes.Order(StringComparer.Ordinal).ToArray());
            using var check = NewScope();
            Assert.Single(await check.Service.ListAsync(check.Owner));
        }
    }

    [Fact]
    public async Task RemovingTheOnlyPasskey_IsRefused_WhenNoAuthenticatorIsEnrolled_AndNothingChanges()
    {
        using var scope = NewScope();
        await SeedAsync(scope, 1);
        await RemoveAuthenticatorKeyAsync(scope);

        Assert.Equal(PasskeyChangeOutcome.LastMethod, await scope.Service.RemoveAsync(scope.Owner, Fixture(1).CredentialId));
        Assert.Single(await scope.Service.ListAsync(scope.Owner));
    }

    [Fact]
    public async Task RemovingTheOnlyPasskey_IsAllowed_WhileAnAuthenticatorIsEnrolled()
    {
        using var scope = NewScope();
        await SeedAsync(scope, 1);
        await scope.Users.ResetAuthenticatorKeyAsync(scope.Owner);

        Assert.Equal(PasskeyChangeOutcome.Done, await scope.Service.RemoveAsync(scope.Owner, Fixture(1).CredentialId));
        Assert.Empty(await scope.Service.ListAsync(scope.Owner));
    }

    [Fact]
    public async Task Remove_AlsoDeletesTheLastUsedToken_AndAnUnknownIdIsNotFound()
    {
        using var scope = NewScope();
        await SeedAsync(scope, 2);
        await scope.LastUsed.RecordAsync(scope.Owner, Fixture(1).CredentialId);
        Assert.Equal(1, await scope.Db.UserTokens.CountAsync(t => t.LoginProvider == "RoleRadar.Passkeys"));

        Assert.Equal(PasskeyChangeOutcome.Done, await scope.Service.RemoveAsync(scope.Owner, Fixture(1).CredentialId));
        Assert.Equal(0, await scope.Db.UserTokens.CountAsync(t => t.LoginProvider == "RoleRadar.Passkeys"));
        Assert.Equal(PasskeyChangeOutcome.NotFound, await scope.Service.RemoveAsync(scope.Owner, Fixture(99).CredentialId));
    }

    [Fact]
    public async Task Rename_ChangesOnlyTheName()
    {
        using var scope = NewScope();
        await scope.Service.AddAsync(scope.Owner, Fixture(1), "Before");

        Assert.Equal(PasskeyChangeOutcome.Done, await scope.Service.RenameAsync(scope.Owner, Fixture(1).CredentialId, "  After  "));

        var listing = Assert.Single(await scope.Service.ListAsync(scope.Owner));
        Assert.Equal("After", listing.Name);
        Assert.Equal(Fixture(1).CredentialId, listing.CredentialId);
    }

    [Fact]
    public async Task Rename_RefusesAnInvalidName_AndAnUnknownPasskey()
    {
        using var scope = NewScope();
        await scope.Service.AddAsync(scope.Owner, Fixture(1), "Keep");

        Assert.Equal(PasskeyChangeOutcome.InvalidName, await scope.Service.RenameAsync(scope.Owner, Fixture(1).CredentialId, new string('x', 41)));
        Assert.Equal(PasskeyChangeOutcome.NotFound, await scope.Service.RenameAsync(scope.Owner, Fixture(99).CredentialId, "Nope"));
        Assert.Equal("Keep", Assert.Single(await scope.Service.ListAsync(scope.Owner)).Name);
    }

    [Fact]
    public async Task TheWriteLock_IsTakenBeforeTheFirstRead()
    {
        // Pause the first call inside its transaction at the moment it is about to run its first read. A second connection that tries to
        // write then, with a one second busy timeout, must be refused: the first call already holds the write lock. Without that, two
        // deferred transactions could both read and the second would fail with SQLITE_BUSY at its first write.
        var gate = new PauseAtFirstPasskeyRead();
        using var first = NewScope(interceptor: gate);
        var add = Task.Run(() => first.Service.AddAsync(first.Owner, Fixture(1), "Holds the lock"));
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        using var second = NewScope(busyTimeoutSeconds: 1);
        var refused = await Assert.ThrowsAsync<SqliteException>(
            () => second.Db.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET AccessFailedCount = AccessFailedCount"));
        Assert.Equal(5, refused.SqliteErrorCode); // SQLITE_BUSY

        gate.Release.SetResult();
        Assert.Equal(PasskeyAddOutcome.Added, await add);
    }

    private static async Task<string> Attempt<T>(Func<Task<T>> call)
    {
        try
        {
            return (await Task.Run(call)) switch { { } outcome => outcome.ToString()!, _ => "null" };
        }
        catch (SqliteException error)
        {
            return $"threw SqliteException {error.SqliteErrorCode}";
        }
    }

    private sealed class PauseAtFirstPasskeyRead : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _armed = 1;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("AspNetUserPasskeys", StringComparison.Ordinal) && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Reached.SetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    private static UserPasskeyInfo Fixture(int number)
    {
        var id = new byte[32];
        BitConverter.GetBytes(number).CopyTo(id, 0);
        id[31] = 0x5A;
        return new UserPasskeyInfo(
            credentialId: id,
            publicKey: [1, 2, 3, 4],
            createdAt: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
            signCount: 0,
            transports: ["internal"],
            isUserVerified: true,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [9, 9],
            clientDataJson: [8, 8]);
    }

    private async Task SeedAsync(Scope scope, int count)
    {
        for (var number = 1; number <= count; number++)
        {
            var added = await scope.Users.AddOrUpdatePasskeyAsync(scope.Owner, Fixture(number));
            Assert.True(added.Succeeded);
        }
    }

    private async Task ClearAsync(Scope scope)
    {
        await scope.Db.Database.ExecuteSqlRawAsync("DELETE FROM AspNetUserPasskeys");
        await scope.Db.Database.ExecuteSqlRawAsync("DELETE FROM AspNetUserTokens");
    }

    private async Task RemoveAuthenticatorKeyAsync(Scope scope) =>
        await scope.Db.Database.ExecuteSqlRawAsync("DELETE FROM AspNetUserTokens WHERE Name = 'AuthenticatorKey'");

    private Scope NewScope(bool loadOwner = true, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null, int? busyTimeoutSeconds = null)
    {
        var connectionString = busyTimeoutSeconds is { } seconds ? $"Data Source={_file};Default Timeout={seconds}" : $"Data Source={_file}";
        var options = new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite(connectionString);
        if (interceptor is not null)
        {
            options.AddInterceptors(interceptor);
        }

        var db = new IdentityAppDbContext(options.Options);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddIdentityCore<IdentityUser<Guid>>().AddEntityFrameworkStores<IdentityAppDbContext>();
        var provider = services.BuildServiceProvider();
        var users = provider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        var lastUsed = new PasskeyLastUsedStore(users, TimeProvider.System);
        // The owner is loaded through this scope's own context, as a page does with the signed-in user; sharing one detached
        // instance across contexts would make EF refuse to track it twice.
        var owner = loadOwner ? users.FindByIdAsync(_owner.Id.ToString("D")).GetAwaiter().GetResult() : null;
        var scope = new Scope(db, provider, users, lastUsed, new PasskeyService(db, users, lastUsed), owner);
        _disposables.Add(scope);
        return scope;
    }

    private sealed class Scope(IdentityAppDbContext db, ServiceProvider provider, UserManager<IdentityUser<Guid>> users, PasskeyLastUsedStore lastUsed, PasskeyService service, IdentityUser<Guid>? owner) : IDisposable
    {
        public IdentityUser<Guid> Owner { get; } = owner ?? new IdentityUser<Guid>();

        public IdentityAppDbContext Db { get; } = db;

        public UserManager<IdentityUser<Guid>> Users { get; } = users;

        public PasskeyLastUsedStore LastUsed { get; } = lastUsed;

        public PasskeyService Service { get; } = service;

        public void Dispose()
        {
            provider.Dispose();
            Db.Dispose();
        }
    }
}
