using System.Collections.Concurrent;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Infrastructure.Services;

/// <summary>
/// Implementación en memoria (thread-safe) para Development local y pruebas unitarias cuando
/// PwaStorage:ConnectionString no está configurado. En Staging/Producción se usa AzureTablePwaMetadataStore.
/// </summary>
public sealed class InMemoryPwaMetadataStore : IPwaMetadataStore
{
    private readonly ConcurrentDictionary<string, string> _idempotency = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, OrderMetadataRecord> _orderMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CobroMetadataRecord> _cobroMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Aprobacion> _approvals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WebhookEvent> _webhooks = new(StringComparer.OrdinalIgnoreCase);

    private static string IdemKey(string category, Guid id) => $"{category.Trim().ToLowerInvariant()}:{id:N}";

    public Task<string?> GetIdempotencyReferenceAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default)
        => Task.FromResult(_idempotency.TryGetValue(IdemKey(category, idempotencyId), out var val) ? val : null);

    public Task<bool> TryReserveIdempotencyAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default)
        => Task.FromResult(_idempotency.TryAdd(IdemKey(category, idempotencyId), referenceKey));

    public Task UpdateIdempotencyReferenceAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default)
    {
        _idempotency[IdemKey(category, idempotencyId)] = referenceKey;
        return Task.CompletedTask;
    }

    public Task ReleaseIdempotencyAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default)
    {
        _idempotency.TryRemove(IdemKey(category, idempotencyId), out _);
        return Task.CompletedTask;
    }

    public Task SaveOrderMetadataAsync(OrderMetadataRecord metadata, CancellationToken cancellationToken = default)
    {
        _orderMetadata[metadata.NumPedido.Trim()] = metadata;
        return Task.CompletedTask;
    }

    public Task<OrderMetadataRecord?> GetOrderMetadataAsync(string numPedido, CancellationToken cancellationToken = default)
        => Task.FromResult(_orderMetadata.TryGetValue(numPedido.Trim(), out var meta) ? meta : null);

    public Task SaveCobroMetadataAsync(CobroMetadataRecord metadata, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(metadata.Correlativo))
            _cobroMetadata[metadata.Correlativo.Trim()] = metadata;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, CobroMetadataRecord>> GetCobroMetadataMapAsync(IReadOnlyCollection<string> correlativos, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, CobroMetadataRecord>(StringComparer.OrdinalIgnoreCase);
        if (correlativos is null || correlativos.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, CobroMetadataRecord>>(result);

        foreach (var corr in correlativos)
        {
            if (string.IsNullOrWhiteSpace(corr)) continue;
            var key = corr.Trim();
            if (_cobroMetadata.TryGetValue(key, out var rec))
                result[key] = rec;
        }
        return Task.FromResult<IReadOnlyDictionary<string, CobroMetadataRecord>>(result);
    }

    public Task<Aprobacion> UpsertApprovalAsync(Aprobacion aprobacion, CancellationToken cancellationToken = default)
    {
        if (aprobacion.Id == Guid.Empty) aprobacion.Id = Guid.NewGuid();
        var key = (aprobacion.NumPedido ?? string.Empty).Trim();
        var result = _approvals.GetOrAdd(key, aprobacion);
        return Task.FromResult(result);
    }

    public Task<Aprobacion?> GetApprovalByOrderAsync(string numPedido, CancellationToken cancellationToken = default)
        => Task.FromResult(_approvals.TryGetValue(numPedido.Trim(), out var item) ? item : null);

    public Task<IReadOnlyCollection<Aprobacion>> GetPendingApprovalsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyCollection<Aprobacion> list = _approvals.Values
            .Where(x => x.Estado.Equals("pending", StringComparison.OrdinalIgnoreCase) || x.Estado.Equals("pendiente", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.CreatedAt)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<bool> DecideApprovalAsync(string numPedido, string estado, Guid? decididoPor, string? comentario, CancellationToken cancellationToken = default)
    {
        if (!_approvals.TryGetValue(numPedido.Trim(), out var item)) return Task.FromResult(false);
        if (!item.Estado.Equals("pending", StringComparison.OrdinalIgnoreCase) &&
            !item.Estado.Equals("pendiente", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(false);

        item.Estado = estado;
        item.DecididoPor = decididoPor;
        item.ComentarioDecision = comentario;
        return Task.FromResult(true);
    }

    public Task<WebhookEvent> StartWebhookAsync(string source, string eventKey, string eventType, string payload, CancellationToken cancellationToken = default)
    {
        var key = $"{source}:{eventKey}";
        if (_webhooks.TryGetValue(key, out var existing))
        {
            if (existing.Status == "failed")
            {
                existing.Status = "processing";
                existing.Attempts++;
                existing.LastError = null;
            }
            return Task.FromResult(existing);
        }

        var item = new WebhookEvent
        {
            Id = Guid.NewGuid(),
            Source = source,
            EventKey = eventKey,
            EventType = eventType,
            Payload = payload,
            Status = "processing",
            Attempts = 1
        };
        return Task.FromResult(_webhooks.GetOrAdd(key, item));
    }

    public Task CompleteWebhookAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var item = _webhooks.Values.FirstOrDefault(x => x.Id == id);
        if (item is not null)
        {
            item.Status = "processed";
            item.ProcessedAt = DateTime.UtcNow;
            item.LastError = null;
        }
        return Task.CompletedTask;
    }

    public Task FailWebhookAsync(Guid id, string error, CancellationToken cancellationToken = default)
    {
        var item = _webhooks.Values.FirstOrDefault(x => x.Id == id);
        if (item is not null)
        {
            item.Status = "failed";
            item.LastError = error[..Math.Min(error.Length, 1000)];
        }
        return Task.CompletedTask;
    }
}
