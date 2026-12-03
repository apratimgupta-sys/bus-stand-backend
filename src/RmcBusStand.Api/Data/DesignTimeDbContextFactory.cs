using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RmcBusStand.Api.Data;

/// <summary>
/// Used only by dotnet-ef. Generating a migration does not connect to a database, so a
/// placeholder connection string is enough; pass --connection to commands that do connect.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    private const string Placeholder = "Host=localhost;Port=5432;Database=rmc_bus_stand";

    public AppDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        var options = new DbContextOptionsBuilder<AppDbContext>();
        AppDbContext.Configure(options, string.IsNullOrWhiteSpace(connectionString) ? Placeholder : connectionString);
        return new AppDbContext(options.Options);
    }
}
