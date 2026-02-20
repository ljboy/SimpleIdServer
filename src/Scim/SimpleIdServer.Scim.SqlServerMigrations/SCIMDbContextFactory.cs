using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Options;
using SimpleIdServer.Scim.Persistence.EF;

namespace SimpleIdServer.Scim.SqlServerMigrations;

public class SCIMDbContextFactory : IDesignTimeDbContextFactory<SCIMDbContext>
{
    public SCIMDbContext CreateDbContext(string[] args)
    {
        // Dummy design-time connection; the bundle's --connection overrides at runtime.
        var cs = "Server=.;Database=DesignTimeDummy;Trusted_Connection=True;TrustServerCertificate=True;";

        var options = new DbContextOptionsBuilder<SCIMDbContext>()
            .UseSqlServer(cs, b => b.MigrationsAssembly("SimpleIdServer.Scim.SqlServerMigrations"))
            .Options;

        return new SCIMDbContext(options, Options.Create(new ScimEfOptions(){DefaultSchema = "scim"}));
    }
}
