using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.API.Health;

public sealed class DatabaseHealthCheck(SagrisaDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy("SQL Server disponible.")
                : HealthCheckResult.Unhealthy("No fue posible conectar con SQL Server.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("SQL Server no está disponible.", ex);
        }
    }
}
