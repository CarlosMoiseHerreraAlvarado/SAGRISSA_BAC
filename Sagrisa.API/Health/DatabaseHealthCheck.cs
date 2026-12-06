using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.API.Health;

public sealed class DatabaseHealthCheck(SagrisaDbContext db, IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var provider = configuration["Database:Provider"] ?? "SqlServer";
        var label = string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase)
            ? "PostgreSQL"
            : "SQL Server";

        try
        {
            return await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy($"{label} disponible.")
                : HealthCheckResult.Unhealthy($"No fue posible conectar con {label}.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"{label} no está disponible.", ex);
        }
    }
}
