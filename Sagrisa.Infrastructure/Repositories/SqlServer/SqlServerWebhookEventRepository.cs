using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Persistencia de webhooks 0 % DDL en Movil: delegada a IPwaMetadataStore (Azure Table Storage).
/// </summary>
public sealed class SqlServerWebhookEventRepository(IPwaMetadataStore metadataStore) : IWebhookEventRepository
{
    public Task<WebhookEvent> IniciarAsync(string source, string eventKey, string eventType, string payload, CancellationToken cancellationToken = default)
        => metadataStore.StartWebhookAsync(source, eventKey, eventType, payload, cancellationToken);

    public Task MarcarProcesadoAsync(Guid id, CancellationToken cancellationToken = default)
        => metadataStore.CompleteWebhookAsync(id, cancellationToken);

    public Task MarcarFallidoAsync(Guid id, string error, CancellationToken cancellationToken = default)
        => metadataStore.FailWebhookAsync(id, error, cancellationToken);
}
