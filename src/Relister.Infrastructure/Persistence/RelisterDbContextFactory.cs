using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Relister.Application.Abstractions;

namespace Relister.Infrastructure.Persistence;

/// <summary>
/// Enables design-time EF Core migrations (dotnet ef migrations add / dotnet ef database update)
/// against SQL Server without booting the full web host.
/// </summary>
public sealed class RelisterDbContextFactory : IDesignTimeDbContextFactory<RelisterDbContext>
{
    public RelisterDbContext CreateDbContext(string[] args)
    {
        var connStr = Environment.GetEnvironmentVariable("RELISTER_DESIGN_CONNECTION_STRING")
            ?? "Server=(localdb)\\MSSQLLocalDB;Database=RelisterDb;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        var options = new DbContextOptionsBuilder<RelisterDbContext>()
            .UseSqlServer(connStr)
            .Options;

        return new RelisterDbContext(options, new DesignTimeTenantContext());
    }

    private sealed class DesignTimeTenantContext : ITenantContext
    {
        public Guid? TenantId => null;
        public Guid? UserId => null;
        public string? Role => null;
        public bool IsAuthenticated => false;
    }
}
