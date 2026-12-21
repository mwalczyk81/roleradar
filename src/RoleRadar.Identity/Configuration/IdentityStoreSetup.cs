using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace RoleRadar.Identity.Configuration;

/// <summary>
/// Feature 016 (research R11, AGENTS.md "Rules"): the one place that selects the Identity store schema. Passkeys live in the
/// platform table <c>AspNetUserPasskeys</c>, which exists only in schema version 3, and the EF model reads that choice from the
/// <see cref="IdentityOptions"/> of the application service provider the context was built with. Since EF 9, <c>Migrate</c> throws
/// when the model differs from the migration snapshot, so every place that builds <c>IdentityAppDbContext</c> must see the same
/// choice: the Identity host, the CLI composition (create-owner, recover-owner and the demo commands share it), the design-time
/// factory, and <c>OwnerProvisioningService.Create</c>. <c>SchemaVersionConsistencyTests</c> builds the context through each of them.
/// </summary>
public static class IdentityStoreSetup
{
    private static readonly Lazy<IServiceProvider> DesignTimeApplicationServices = new(() =>
        new ServiceCollection()
            .AddOptions()
            .Configure<IdentityOptions>(ConfigureIdentityOptions)
            .BuildServiceProvider());

    /// <summary>Selects schema version 3 (the passkey table). The only place this value is written.</summary>
    public static void ConfigureStores(StoreOptions stores)
    {
        ArgumentNullException.ThrowIfNull(stores);
        stores.SchemaVersion = IdentitySchemaVersions.Version3;
    }

    /// <summary>For <c>AddIdentity</c> and <c>AddIdentityCore</c> option callbacks: <c>options =&gt; IdentityStoreSetup.ConfigureIdentityOptions(options)</c>.</summary>
    public static void ConfigureIdentityOptions(IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ConfigureStores(options.Stores);
    }

    /// <summary>
    /// For a composition that registers the context with <c>AddDbContext</c> but not <c>AddIdentity</c> (the CLI): the context reads
    /// the choice from <see cref="IdentityOptions"/> in the same service collection.
    /// </summary>
    public static IServiceCollection AddIdentityStoreOptions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.Configure<IdentityOptions>(ConfigureIdentityOptions);
    }

    /// <summary>
    /// The context's own safety net, called from <c>IdentityAppDbContext.OnConfiguring</c>. EF builds the model once per process and
    /// caches it, so a context built by hand (plain <c>UseSqlite</c>, no application services) would otherwise fix a version 1 model for
    /// every other context in the process and make <c>Migrate</c> throw against the version 3 snapshot. When the application services
    /// the context was given already select version 3 (the host and the CLI do, through their roots) nothing changes. Otherwise a
    /// provider that holds only the Identity store choice is used. The roots still call <see cref="ConfigureIdentityOptions"/>: it is
    /// the explicit choice, and the host's own <see cref="IdentityOptions"/> must agree with the model.
    /// </summary>
    public static void EnsureStoreChoice(DbContextOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var applicationServices = builder.Options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var version = applicationServices?.GetService<IOptions<IdentityOptions>>()?.Value.Stores.SchemaVersion;
        if (version != IdentitySchemaVersions.Version3)
        {
            builder.UseApplicationServiceProvider(DesignTimeApplicationServices.Value);
        }
    }

    /// <summary>
    /// For a context built by hand, with no service collection of its own (the design-time factory): an application service
    /// provider that holds only the Identity store choice.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> UseIdentityStoreOptions<TContext>(this DbContextOptionsBuilder<TContext> builder)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseApplicationServiceProvider(DesignTimeApplicationServices.Value);
    }
}
