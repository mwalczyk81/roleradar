using Duende.IdentityServer.EntityFramework.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016 (research R11, T005). Rehearses the passkey migration on a copy of an existing-schema database: a temp SQLite
/// file is migrated to the previous migration, seeded with a fictional owner, a used-code row and a grant, copied, and the new
/// migration is applied to the copy only. No Docker, no running stack, never <c>roleradar-identity-data</c>.
/// The context options are built here on purpose, independent of the production setup helper, so this test judges the migration.
/// </summary>
[Trait("Lane", "default")]
public sealed class PasskeyMigrationRehearsalTests
{
    private const string PreviousMigration = "20261110183717_AddUsedAuthenticatorCodes";

    [Fact]
    public async Task AddPasskeys_AppliesToACopyOfAnExistingSchemaDatabase_AndKeepsEveryRow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rrtest_passkey_migration_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var original = Path.Combine(dir, "identity-original.db");
        var copy = Path.Combine(dir, "identity-copy.db");
        var ownerId = Guid.CreateVersion7();

        try
        {
            // 1. An existing-schema database: migrated to the previous migration only, with fictional rows.
            await using (var db = NewContext(original))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);

                db.Users.Add(new IdentityUser<Guid> { Id = ownerId, UserName = "rehearsal.owner@example.test", NormalizedUserName = "REHEARSAL.OWNER@EXAMPLE.TEST", SecurityStamp = "stamp-rehearsal" });
                db.UsedAuthenticatorCodes.Add(new UsedAuthenticatorCode
                {
                    UserId = ownerId,
                    OwnerId = ownerId,
                    CodeHash = new string('a', 64),
                    AcceptedAtUtc = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
                    ExpiresAtUtc = new DateTimeOffset(2026, 12, 1, 9, 5, 0, TimeSpan.Zero),
                });
                db.PersistedGrants.Add(new PersistedGrant
                {
                    Key = "rehearsal-grant-key",
                    Type = "refresh_token",
                    SubjectId = ownerId.ToString("D"),
                    ClientId = "roleradar-web",
                    CreationTime = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
                    Data = "fictional",
                });
                await db.SaveChangesAsync();
            }

            SqliteConnection.ClearAllPools();
            File.Copy(original, copy);

            // 2. The new migration goes onto the copy only.
            await using (var db = NewContext(copy))
            {
                Assert.True(await TableExistsAsync(db, "AspNetUserPasskeys") is false, "Precondition: the copy must not have the passkey table yet.");
                var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
                Assert.True(pending.Count > 0, "Precondition: the copy must have at least one pending migration (AddPasskeys).");

                await db.Database.MigrateAsync();

                Assert.True(await TableExistsAsync(db, "AspNetUserPasskeys"), "The AspNetUserPasskeys table must exist after the migration.");
                Assert.False(db.Database.HasPendingModelChanges(), "The migration must match the version 3 model.");
            }

            // 3. Every existing row is unchanged, the owner loads, and a second Migrate is a no-op.
            SqliteConnection.ClearAllPools();
            await using (var db = NewContext(copy))
            {
                var owner = await db.Users.SingleAsync(u => u.Id == ownerId);
                Assert.Equal("rehearsal.owner@example.test", owner.UserName);
                Assert.Equal("stamp-rehearsal", owner.SecurityStamp);

                var code = await db.UsedAuthenticatorCodes.SingleAsync();
                Assert.Equal(new string('a', 64), code.CodeHash);
                Assert.Equal(ownerId, code.OwnerId);

                var grant = await db.PersistedGrants.SingleAsync();
                Assert.Equal("rehearsal-grant-key", grant.Key);
                Assert.Equal(ownerId.ToString("D"), grant.SubjectId);

                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
                await db.Database.MigrateAsync();
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            }

            // 4. The original file was never migrated.
            SqliteConnection.ClearAllPools();
            await using (var db = NewContext(original))
            {
                Assert.False(await TableExistsAsync(db, "AspNetUserPasskeys"), "The original file must stay at the previous schema.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static IdentityAppDbContext NewContext(string path)
    {
        var applicationServices = new ServiceCollection()
            .AddOptions()
            .Configure<IdentityOptions>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<IdentityAppDbContext>()
            .UseSqlite($"Data Source={path}")
            .UseApplicationServiceProvider(applicationServices)
            .Options;
        return new IdentityAppDbContext(options);
    }

    private static async Task<bool> TableExistsAsync(IdentityAppDbContext db, string table) =>
        await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {0}", table)
            .SingleAsync() == 1;
}
