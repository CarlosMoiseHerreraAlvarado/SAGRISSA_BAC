using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Services;

public sealed record OrderMetadataRecord(
    string NumPedido,
    Guid OrderId,
    decimal? Latitud,
    decimal? Longitud,
    string? DireccionEntrega,
    DateTime SavedAtUtc);

public sealed record CobroMetadataRecord(
    string Correlativo,
    string? ComprobanteUrl,
    string? FirmaUrl,
    string? ReferenciaDetalle,
    DateTime SavedAtUtc);

public interface IPwaMetadataStore
{
    Task<string?> GetIdempotencyReferenceAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default);
    Task<bool> TryReserveIdempotencyAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default);
    Task UpdateIdempotencyReferenceAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default);
    Task ReleaseIdempotencyAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default);

    Task SaveOrderMetadataAsync(OrderMetadataRecord metadata, CancellationToken cancellationToken = default);
    Task<OrderMetadataRecord?> GetOrderMetadataAsync(string numPedido, CancellationToken cancellationToken = default);

    Task SaveCobroMetadataAsync(CobroMetadataRecord metadata, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
    Task<IReadOnlyDictionary<string, CobroMetadataRecord>> GetCobroMetadataMapAsync(IReadOnlyCollection<string> correlativos, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<string, CobroMetadataRecord>>(new Dictionary<string, CobroMetadataRecord>(StringComparer.OrdinalIgnoreCase));

    Task<Aprobacion> UpsertApprovalAsync(Aprobacion aprobacion, CancellationToken cancellationToken = default);
    Task<Aprobacion?> GetApprovalByOrderAsync(string numPedido, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<Aprobacion>> GetPendingApprovalsAsync(CancellationToken cancellationToken = default);
    Task<bool> DecideApprovalAsync(string numPedido, string estado, Guid? decididoPor, string? comentario, CancellationToken cancellationToken = default);

    Task<WebhookEvent> StartWebhookAsync(string source, string eventKey, string eventType, string payload, CancellationToken cancellationToken = default);
    Task CompleteWebhookAsync(Guid id, CancellationToken cancellationToken = default);
    Task FailWebhookAsync(Guid id, string error, CancellationToken cancellationToken = default);
}
