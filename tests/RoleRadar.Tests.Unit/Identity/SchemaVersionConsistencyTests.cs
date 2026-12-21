using System.Reflection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RoleRadar.Cli.Demo;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (research R11, T004). The platform passkey table needs Identity schema version 3, and since EF 9 a model that
/// differs from the migration snapshot makes <c>Migrate</c> throw. The context is built in five places that do not share
/// Identity options: the Identity host, <see cref="OwnerProvisioningService.Create"/>, the CLI composition (create-owner,
/// recover-owner), the demo CLI, and the design-time factory. Each one must see the same model, and each failure names its root.
/// A temp SQLite file per root; nothing here touches a running stack or a real identity database.
/// </summary>
public sealed class SchemaVersionConsistencyTests
{
    [Fact]
    public async Task IdentityHost_SeesTheVersion3Model()
    {
        var dir = NewTempDir();
        try
        {
            await using var app = RoleRadar.Identity.Program.CreateApp(
                ["--urls", "http://127.0.0.1:0"],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:IdentityConnection"] = $"Data Source={Path.Combine(dir, "identity.db")}",
                    ["Clients:Web:Secret"] = "web-secret-test-123456789012345",
                    ["Clients:Headless:Secret"] = "headless-secret-test-123456789012345",
                    ["Clients:Web:RedirectUri"] = "https://localhost:5003/auth/callback",
                    ["Clients:Web:PostLogoutRedirectUri"] = "https://localhost:5003/auth/logout",
                }));

            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            AssertStoreChoice("Identity host (AddIdentity in Program.cs)", app.Services);
            await AssertVersion3Async("Identity host (AddIdentity in Program.cs)", db, migrate: false);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public async Task CliComposition_SeesTheVersion3Model()
    {
        var dir = NewTempDir();
        try
        {
            await using var provider = BuildCliProvider(Path.Combine(dir, "identity.db"));
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            AssertStoreChoice("CLI composition (RoleRadar.Cli Program.BuildServiceProvider)", provider);
            await AssertVersion3Async("CLI composition (RoleRadar.Cli Program.BuildServiceProvider)", db, migrate: true);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public async Task OwnerProvisioningCreate_UsesVersion3Stores()
    {
        var dir = NewTempDir();
        try
        {
            await using var provider = BuildCliProvider(Path.Combine(dir, "identity.db"));
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            await db.Database.MigrateAsync();

            var service = OwnerProvisioningService.Create(db);
            var users = (UserManager<IdentityUser<Guid>>)typeof(OwnerProvisioningService)
                .GetField("_users", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)!;

            Assert.True(
                users.Options.Stores.SchemaVersion == IdentitySchemaVersions.Version3,
                "Root 'OwnerProvisioningService.Create (private AddIdentityCore)' must set Stores.SchemaVersion to Version3 through IdentityStoreSetup.");
            Assert.True(users.SupportsUserPasskey, "Root 'OwnerProvisioningService.Create' must have a store that supports passkeys.");
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public async Task DemoAccountManager_WorksOnTheVersion3Model()
    {
        var dir = NewTempDir();
        try
        {
            await using var provider = BuildCliProvider(Path.Combine(dir, "identity.db"));
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            await db.Database.MigrateAsync();

            AssertStoreChoice("Demo CLI (DemoAccountManager over the CLI context)", provider);
            var outcome = await new DemoAccountManager(db).EnsureAccountAsync();

            Assert.Equal(DemoAccountEnsureOutcome.Created, outcome);
            await AssertVersion3Async("Demo CLI (DemoAccountManager over the CLI context)", db, migrate: false);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void DesignTimeFactory_SeesTheVersion3Model()
    {
        // No database is opened: the model is built from the factory's own options and compared with the snapshot.
        using var db = new IdentityAppDbContextFactory().CreateDbContext([]);


        Assert.True(
            db.Model.FindEntityType(typeof(IdentityUserPasskey<Guid>)) is not null,
            "Root 'IdentityAppDbContextFactory (design time)' must build the version 3 model, with the passkey entity.");
        Assert.False(
            db.Database.HasPendingModelChanges(),
            "Root 'IdentityAppDbContextFactory (design time)' builds a model that differs from the migration snapshot.");
    }

    [Fact]
    public async Task AContextBuiltByHand_WithNoIdentityOptions_StillGetsTheVersion3Model()
    {
        // Existing tests, and any future caller, build the context with plain UseSqlite and no application services. Since EF 9 a model
        // that differs from the migration snapshot makes Migrate throw, so the context must not depend on its caller for the choice.
        var dir = NewTempDir();
        try
        {
            var options = new DbContextOptionsBuilder<IdentityAppDbContext>().UseSqlite($"Data Source={Path.Combine(dir, "identity.db")}").Options;
            await using var db = new IdentityAppDbContext(options);

            await AssertVersion3Async("IdentityAppDbContext built by hand (new IdentityAppDbContext(options))", db, migrate: true);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    private static ServiceProvider BuildCliProvider(string databasePath) =>
        RoleRadar.Cli.Program.BuildServiceProvider(services =>
        {
            // The CLI reads ROLERADAR_IDENTITY_DB; a test must not set process-wide environment, so point the context at a temp
            // file by adding a later options configuration. The Identity options that decide the model stay the CLI's own.
            services.AddDbContext<IdentityAppDbContext>(options => options.UseSqlite($"Data Source={databasePath}"));
        });

    /// <summary>
    /// What the root itself decided: the schema version in the <see cref="IdentityOptions"/> its service provider resolves, which is
    /// what the context reads when AddDbContext hands it that provider. EF builds the model once per process and caches it, and the
    /// context also falls back to version 3 by itself, so neither would show a root that forgot; this assertion does.
    /// </summary>
    private static void AssertStoreChoice(string root, IServiceProvider rootServices)
    {
        var version = rootServices.GetService<IOptions<IdentityOptions>>()?.Value.Stores.SchemaVersion;

        Assert.True(
            version == IdentitySchemaVersions.Version3,
            $"Root '{root}': its services must select Identity schema version 3 (IdentityStoreSetup), but they select {version}.");
    }

    private static async Task AssertVersion3Async(string root, IdentityAppDbContext db, bool migrate)
    {
        if (migrate)
        {
            await db.Database.MigrateAsync();
        }

        var tableCount = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'AspNetUserPasskeys'")
            .SingleAsync();

        Assert.True(tableCount == 1, $"Root '{root}': the AspNetUserPasskeys table does not exist after Migrate.");
        Assert.False(db.Database.HasPendingModelChanges(), $"Root '{root}': the model differs from the migration snapshot (pending model changes).");
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rrtest_schema_v3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDir(string dir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
