using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using RoleRadar.Identity.Configuration;

namespace RoleRadar.Identity.Data;

public class IdentityAppDbContextFactory : IDesignTimeDbContextFactory<IdentityAppDbContext>
{
    public IdentityAppDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<IdentityAppDbContext>();
        optionsBuilder.UseSqlite("Data Source=identity.db");

        // Feature 016 (research R11): `dotnet ef migrations add` must see the same schema version as the running host.
        optionsBuilder.UseIdentityStoreOptions();

        return new IdentityAppDbContext(optionsBuilder.Options);
    }
}
