using System.Data.Common;
using System.Globalization;
using System.Text;
using Duende.IdentityServer.EntityFramework.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using OtpNet;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md steps 5 to 7, FR-029 to FR-031, T065). The recovery rules without a terminal, over a
/// throwaway in-memory SQLite database. A code that is not the candidate key's changes nothing and opens no transaction. A good code
/// makes every change in one transaction, and a failure anywhere inside it leaves every table as it was.
/// </summary>
public sealed class OwnerRecoveryServiceTests
{
    private const string PasskeyProvider = "RoleRadar.Passkeys";
    private const string NewPassword = "Fictional-Newer-Pw-7#"; // gitleaks:allow

    [Fact]
    public async Task AGoodCodeWithANewPassword_ChangesThePassword_InTheSameOneTransaction()
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();

        var recovered = await seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, CodeOf(candidate.Key), NewPassword);

        Assert.True(recovered);
        Assert.Equal(1, seeded.Faults.TransactionsStarted);
        Assert.Equal(1, seeded.Faults.TransactionsCommitted);
        var user = await seeded.Db.Users.AsNoTracking().SingleAsync();
        Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<IdentityUser<Guid>>().VerifyHashedPassword(user, user.PasswordHash!, NewPassword));
        Assert.Equal([5014], seeded.Log.EventIds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short1!")]
    [InlineData("NoSymbolsHere123")]
    public async Task ANewPasswordThatBreaksTheRules_ChangesNothing_AndOpensNoTransaction(string password)
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();
        var before = await seeded.SnapshotAsync();

        var recovered = await seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, CodeOf(candidate.Key), password);

        Assert.False(recovered);
        Assert.Equal(before, await seeded.SnapshotAsync());
        Assert.Equal(0, seeded.Faults.TransactionsStarted);
        Assert.Empty(seeded.Log.EventIds);
    }

    [Fact]
    public async Task ThePasswordCheck_NamesEveryRuleThatFails_AndAcceptsAGoodOne()
    {
        await using var seeded = await Seeded.CreateAsync();
        var before = await seeded.SnapshotAsync();

        var errors = await seeded.Service.CheckPasswordAsync(seeded.OwnerId, "abc");
        var none = await seeded.Service.CheckPasswordAsync(seeded.OwnerId, NewPassword);

        Assert.Equal(4, errors.Count); // too short, no symbol, no digit, no uppercase
        Assert.Contains(errors, error => error.Contains("at least 8 characters", StringComparison.Ordinal));
        Assert.Empty(none);
        Assert.Equal(before, await seeded.SnapshotAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12345")]
    [InlineData("abcdef")]
    [InlineData("not the candidate's code")]
    public async Task ACodeThatIsNotTheCandidates_ChangesNothing_AndOpensNoTransaction(string? typed)
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();
        var before = await seeded.SnapshotAsync();

        var recovered = await seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, typed);

        Assert.False(recovered);
        Assert.Equal(before, await seeded.SnapshotAsync());
        Assert.Equal(0, seeded.Faults.TransactionsStarted);
        Assert.Empty(seeded.Log.EventIds);
    }

    [Fact]
    public async Task ACodeOfTheOldKey_ChangesNothing()
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();
        var before = await seeded.SnapshotAsync();

        var recovered = await seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, CodeOf(seeded.OldKey));

        Assert.False(recovered);
        Assert.Equal(before, await seeded.SnapshotAsync());
    }

    [Fact]
    public async Task TheCandidate_IsABase32Key_WithALinkThatNamesNoUsername_AndNothingIsWritten()
    {
        await using var seeded = await Seeded.CreateAsync();
        var before = await seeded.SnapshotAsync();

        var candidate = seeded.Service.NewCandidate();

        Assert.Matches("^[A-Z2-7]{16,}$", candidate.Key);
        Assert.NotEqual(seeded.OldKey, candidate.Key);
        Assert.StartsWith("otpauth://totp/", candidate.EnrolmentUri, StringComparison.Ordinal);
        Assert.Contains(candidate.Key, candidate.EnrolmentUri, StringComparison.Ordinal);
        Assert.DoesNotContain(Seeded.Username, candidate.EnrolmentUri, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await seeded.SnapshotAsync());
    }

    [Fact]
    public async Task AGoodCode_MakesEveryChange_InOneTransaction_AndRaisesOneEvent()
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();
        var code = CodeOf(candidate.Key);
        var before = await seeded.Db.Users.AsNoTracking().SingleAsync();

        var recovered = await seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, code);

        Assert.True(recovered);
        Assert.Equal(1, seeded.Faults.TransactionsStarted);
        Assert.Equal(1, seeded.Faults.TransactionsCommitted);
        var db = seeded.Db;
        var user = await db.Users.AsNoTracking().SingleAsync();
        var tokens = await db.UserTokens.AsNoTracking().ToListAsync();
        Assert.Equal(candidate.Key, Assert.Single(tokens, t => t.Name == "AuthenticatorKey").Value);
        Assert.DoesNotContain(tokens, t => t.LoginProvider == PasskeyProvider); // last-used times and the "prompt offered" flag
        Assert.Empty(await db.Set<IdentityUserPasskey<Guid>>().AsNoTracking().ToListAsync());
        var used = Assert.Single(await db.UsedAuthenticatorCodes.AsNoTracking().ToListAsync());
        Assert.Equal(seeded.OwnerId, used.UserId);
        Assert.False(await new AuthenticatorCodeGuard(db, TimeProvider.System).TryRecordAsync(seeded.OwnerId, candidate.Key, code), "The confirming code is already used.");
        Assert.NotEqual(before.SecurityStamp, user.SecurityStamp);
        Assert.Equal(0, user.AccessFailedCount);
        Assert.Null(user.LockoutEnd);
        Assert.True(user.TwoFactorEnabled);
        Assert.Equal(before.PasswordHash, user.PasswordHash);
        Assert.Equal("another-subject", Assert.Single(await db.PersistedGrants.AsNoTracking().ToListAsync()).SubjectId);
        Assert.Equal([5014], seeded.Log.EventIds);
    }

    [Theory]
    [InlineData("UPDATE \"AspNetUserTokens\"")]
    [InlineData("INSERT INTO \"UsedAuthenticatorCodes\"")]
    [InlineData("DELETE FROM \"AspNetUserPasskeys\"")]
    [InlineData("DELETE FROM \"AspNetUserTokens\"")]
    [InlineData("DELETE FROM \"PersistedGrants\"")]
    [InlineData("UPDATE \"AspNetUsers\"")]
    [InlineData("commit")]
    public async Task AFailureAnywhereInsideTheTransaction_LeavesEveryTableAsItWas(string failAt)
    {
        await using var seeded = await Seeded.CreateAsync();
        var candidate = seeded.Service.NewCandidate();
        var before = await seeded.SnapshotAsync();
        seeded.Faults.FailAt = failAt;

        var failure = await Record.ExceptionAsync(() => seeded.Service.RecoverAsync(seeded.OwnerId, candidate.Key, CodeOf(candidate.Key), NewPassword));

        Assert.NotNull(failure);
        Assert.True(seeded.Faults.Fired, $"The injected failure at '{failAt}' never happened, so this row proves nothing.");
        seeded.Faults.FailAt = null;
        Assert.Equal(before, await seeded.SnapshotAsync());
        Assert.Empty(seeded.Log.EventIds);
    }

    private static string CodeOf(string base32Key) => new Totp(Base32Encoding.ToBytes(base32Key)).ComputeTotp(DateTime.UtcNow);

    private sealed class Seeded : IAsyncDisposable
    {
        public const string Username = "fictional-owner";

        private readonly SqliteConnection _connection;

        private Seeded(SqliteConnection connection, IdentityAppDbContext db, FaultInterceptor faults)
        {
            _connection = connection;
            Db = db;
            Faults = faults;
            Log = new CapturingLogger();
            Service = new OwnerRecoveryService(db, TimeProvider.System, Log);
        }

        public IdentityAppDbContext Db { get; }

        public FaultInterceptor Faults { get; }

        public CapturingLogger Log { get; }

        public OwnerRecoveryService Service { get; }

        public Guid OwnerId { get; private set; }

        public string OldKey { get; private set; } = string.Empty;

        /// <summary>A locked-out owner with two passkeys, their last-used and prompt rows, a used code and two sessions' grants.</summary>
        public static async Task<Seeded> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var faults = new FaultInterceptor();
            var db = new IdentityAppDbContext(new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite(connection).AddInterceptors(faults).Options);
            await db.Database.MigrateAsync();
            var seeded = new Seeded(connection, db, faults);

            var owner = await OwnerProvisioningService.Create(db).ProvisionOwnerAsync(Username, "Fictional-Password-1!"); // gitleaks:allow
            seeded.OwnerId = owner.UserId;
            seeded.OldKey = owner.AuthenticatorKey;

            var user = await db.Users.SingleAsync();
            user.TwoFactorEnabled = true;
            user.AccessFailedCount = 3;
            user.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(10);
            for (byte number = 1; number <= 2; number++)
            {
                db.Set<IdentityUserPasskey<Guid>>().Add(new IdentityUserPasskey<Guid>
                {
                    UserId = owner.UserId,
                    CredentialId = [number, 9, 9, 9],
                    Data = new IdentityPasskeyData
                    {
                        Name = $"Fictional key {number}",
                        PublicKey = [1, 2, 3],
                        CreatedAt = DateTimeOffset.UtcNow,
                        Transports = ["internal"],
                        IsUserVerified = true,
                        AttestationObject = [4],
                        ClientDataJson = [5],
                    },
                });
                db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = owner.UserId, LoginProvider = PasskeyProvider, Name = $"LastUsed:{number}", Value = "2026-12-01T09:00:00.0000000Z" });
            }

            db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = owner.UserId, LoginProvider = PasskeyProvider, Name = "PromptOffered", Value = "true" });
            foreach (var (key, subject, session) in new[] { ("g1", owner.Subject, "session-a"), ("g2", owner.Subject, "session-b"), ("g3", "another-subject", "session-c") })
            {
                db.PersistedGrants.Add(new PersistedGrant
                {
                    Key = key,
                    Type = "refresh_token",
                    SubjectId = subject,
                    SessionId = session,
                    ClientId = "roleradar-web",
                    CreationTime = DateTime.UtcNow,
                    Data = "{}",
                });
            }

            await db.SaveChangesAsync();
            Assert.True(await new AuthenticatorCodeGuard(db, TimeProvider.System).TryRecordAsync(owner.UserId, owner.AuthenticatorKey, "000111"));
            db.ChangeTracker.Clear();
            faults.Reset();
            return seeded;
        }

        /// <summary>Every row of every table, as one string.</summary>
        public async Task<string> SnapshotAsync()
        {
            var tables = new List<string>();
            await using (var list = _connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
                await using var reader = await list.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            var text = new StringBuilder();
            foreach (var table in tables)
            {
                await using var rows = _connection.CreateCommand();
#pragma warning disable CA2100 // The table name comes from sqlite_master of this test's own database.
                rows.CommandText = $"SELECT * FROM \"{table}\"";
#pragma warning restore CA2100
                await using var reader = await rows.ExecuteReaderAsync();
                var lines = new List<string>();
                while (await reader.ReadAsync())
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    lines.Add(string.Join('|', values.Select(v => v is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(v, CultureInfo.InvariantCulture))));
                }

                text.Append(table).Append(':').AppendJoin(';', lines.Order(StringComparer.Ordinal)).Append('\n');
            }

            return text.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>Counts transactions and throws at the first command (or at the commit) that matches <see cref="FailAt"/>.</summary>
    private sealed class FaultInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public string? FailAt { get; set; }

        public bool Fired { get; private set; }

        public int TransactionsStarted { get; private set; }

        public int TransactionsCommitted { get; private set; }

        public void Reset()
        {
            TransactionsStarted = 0;
            TransactionsCommitted = 0;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfMatches(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfMatches(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            TransactionsStarted++;
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            ThrowIfMatches("commit");
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            TransactionsCommitted++;
            return Task.CompletedTask;
        }

        private void ThrowIfMatches(string text)
        {
            if (FailAt is not null && text.Contains(FailAt, StringComparison.Ordinal))
            {
                Fired = true;
                throw new InvalidOperationException("Injected failure.");
            }
        }
    }

    private sealed class CapturingLogger : ILogger<OwnerRecoveryService>
    {
        public List<int> EventIds { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => EventIds.Add(eventId.Id);
    }
}
