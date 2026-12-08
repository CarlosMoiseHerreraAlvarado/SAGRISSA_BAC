using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Auditoría estructurada (0 % DDL en Movil): registra eventos operativos en los logs
/// estructurados de la API / Azure Application Insights sin crear tablas en Movil y sin loguear PII.
/// </summary>
public sealed class SqlServerAuditEventRepository(ILogger<SqlServerAuditEventRepository> logger) : IAuditEventRepository
{
    public Task RegistrarAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "AuditEvent Action={Action} EntityType={EntityType} EntityId={EntityId} ActorId={ActorId}",
            auditEvent.Action,
            auditEvent.EntityType,
            auditEvent.EntityId,
            auditEvent.ActorId);
        return Task.CompletedTask;
    }
}
