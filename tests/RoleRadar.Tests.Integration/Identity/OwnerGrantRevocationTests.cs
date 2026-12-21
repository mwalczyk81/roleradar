using Duende.IdentityServer.EntityFramework.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016 (research R7 and R8, FR-022, T032). The owner's own session survives their own credential change, so the account flows
/// delete the owner's grants whose session id is null or differs from the current sign-in's session id, and keep the current session's.
/// The recovery command, and the case where the current session id is unknown, delete every grant of the owner. The delete is by table
/// (no Duende service, so the CLI can use it) and joins the caller's transaction.
/// </summary>
[Trait("Lane", "default")]
public sealed class OwnerGrantRevocationTests : IDisposable
{
    private const string SessionA = "SESSION-A-0123456789ABCDEF0123";
    private const string SessionB = "SESSION-B-0123456789ABCDEF0123";

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rrtest_grant_revocation_{Guid.NewGuid():N}.db");
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
        {
            try { File.Delete(_file + suffix); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SparingASession_DeletesTheOwnersOtherSessionsAndGrantsWithNoSession_AndNothingElse()
    {
        await using var db = await SeededAsync();

        var deleted = await new OwnerGrantRevocation(db).RevokeAsync(_owner, SessionA);

        Assert.Equal(2, deleted);
        Assert.Equal(["a-refresh", "other-subject"], await KeysAsync(db));
    }

    [Fact]
    public async Task WithNoCurrentSession_EveryGrantOfTheOwnerIsDeleted_AndOtherSubjectsAreKept()
    {
        await using var db = await SeededAsync();

        var deleted = await new OwnerGrantRevocation(db).RevokeAsync(_owner, exceptSessionId: null);

        Assert.Equal(3, deleted);
        Assert.Equal(["other-subject"], await KeysAsync(db));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankCurrentSession_IsUnknown_AndFailsClosedToDeletingEverything(string blank)
    {
        await using var db = await SeededAsync();

        var deleted = await new OwnerGrantRevocation(db).RevokeAsync(_owner, blank);

        Assert.Equal(3, deleted);
        Assert.Equal(["other-subject"], await KeysAsync(db));
    }

    [Fact]
    public async Task ASessionThatMatchesNothing_DeletesEveryOwnerGrant()
    {
        await using var db = await SeededAsync();

        var deleted = await new OwnerGrantRevocation(db).RevokeAsync(_owner, "SOME-OTHER-SESSION");

        Assert.Equal(3, deleted);
    }

    [Fact]
    public async Task TheDelete_JoinsTheCallersTransaction_SoARollbackKeepsEveryRow()
    {
        await using var db = await SeededAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            Assert.Equal(2, await new OwnerGrantRevocation(db).RevokeAsync(_owner, SessionA));
            await transaction.RollbackAsync();
        }

        Assert.Equal(["a-refresh", "b-refresh", "no-session", "other-subject"], await KeysAsync(db));

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await new OwnerGrantRevocation(db).RevokeAsync(_owner, SessionA);
            await transaction.CommitAsync();
        }

        Assert.Equal(["a-refresh", "other-subject"], await KeysAsync(db));
    }

    private async Task<IdentityAppDbContext> SeededAsync()
    {
        var db = new IdentityAppDbContext(new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite($"Data Source={_file}").Options);
        await db.Database.MigrateAsync();

        db.PersistedGrants.AddRange(
            Grant("a-refresh", _owner, SessionA),
            Grant("b-refresh", _owner, SessionB),
            Grant("no-session", _owner, null),
            Grant("other-subject", _other, SessionA)); // another subject on the same session id: never touched
        await db.SaveChangesAsync();
        return db;
    }

    private static PersistedGrant Grant(string key, Guid subject, string? sessionId) => new()
    {
        Key = key,
        Type = "refresh_token",
        SubjectId = subject.ToString("D"),
        SessionId = sessionId,
        ClientId = "roleradar-web",
        CreationTime = new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc),
        Data = "fictional",
    };

    private static async Task<string[]> KeysAsync(IdentityAppDbContext db) =>
        await db.PersistedGrants.AsNoTracking().OrderBy(g => g.Key).Select(g => g.Key).ToArrayAsync();
}
