using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SimpleIdServer.IdServer.Store.EF;

namespace SimpleIdServer.IdServer.Startup;

public class DbContextFactory : IDesignTimeDbContextFactory<StoreDbContext>
{
    public StoreDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<StoreDbContext>();
        //mssql specific
        var connectionString =
            "Data Source=localhost;Initial Catalog=IdServer;User Id=sa;Password=mysecretpassword;TrustServerCertificate=True";
        optionsBuilder.UseSqlServer(connectionString, o =>
        {
            o.MigrationsAssembly("SimpleIdServer.IdServer.SqlServerMigrations");
            o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
        });
        return new StoreDbContext(optionsBuilder.Options);
    }
}