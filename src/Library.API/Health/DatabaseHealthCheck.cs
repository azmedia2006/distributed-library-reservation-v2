using Library.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Library.API.Health;

public sealed class DatabaseHealthCheck(LibraryDbContext db) : IHealthCheck
{
    private readonly LibraryDbContext _db = db;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var canConnect = await _db.Database.CanConnectAsync(cancellationToken);
            return canConnect
                ? HealthCheckResult.Healthy("Database connection succeeded.")
                : HealthCheckResult.Unhealthy("Database is unreachable.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Database health check failed.", ex);
        }
    }
}
