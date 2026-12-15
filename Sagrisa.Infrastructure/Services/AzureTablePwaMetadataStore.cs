using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Configuration;

namespace Sagrisa.Infrastructure.Services;

public sealed class AzureTablePwaMetadataStore : IPwaMetadataStore
{
    private readonly TableClient _table;
    private volatile bool _tableInitialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public AzureTablePwaMetadataStore(IOptions<PwaStorageSettings> options)
    {
        var settings = options.Value;
        var tableName = string.IsNullOrWhiteSpace(settings.TableName) ? "SagrisaPwaMetadata" : settings.TableName.Trim();
        _table = new TableClient(settings.ConnectionString, tableName);
    }

    private async Task EnsureTableAsync(CancellationToken cancellationToken)
    {
        if (_tableInitialized) return;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_tableInitialized) return;
            await _table.CreateIfNotExistsAsync(cancellationToken);
            _tableInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static string IdemPartition(string category) => $"idem-{SanitizeKey(category)}";
    private const string OrderMetaPartition = "order-meta";
    private const string CobroMetaPartition = "cobro-meta";
    private const string ApprovalPartition = "approval";
    private const string WebhookPartition = "webhook";

    public async Task<string?> GetIdempotencyReferenceAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var resp = await _table.GetEntityIfExistsAsync<TableEntity>(IdemPartition(category), idempotencyId.ToString("N"), cancellationToken: cancellationToken);
        return resp.HasValue ? resp.Value!.GetString("ReferenceKey") : null;
    }

    public async Task<bool> TryReserveIdempotencyAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var entity = new TableEntity(IdemPartition(category), idempotencyId.ToString("N"))
        {
            ["ReferenceKey"] = referenceKey,
            ["CreatedAtUtc"] = DateTime.UtcNow
        };

        try
        {
            await _table.AddEntityAsync(entity, cancellationToken);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }
    }

    public async Task UpdateIdempotencyReferenceAsync(string category, Guid idempotencyId, string referenceKey, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var entity = new TableEntity(IdemPartition(category), idempotencyId.ToString("N"))
        {
            ["ReferenceKey"] = referenceKey,
            ["UpdatedAtUtc"] = DateTime.UtcNow
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Merge, cancellationToken);
    }

    public async Task ReleaseIdempotencyAsync(string category, Guid idempotencyId, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        try
        {
            await _table.DeleteEntityAsync(IdemPartition(category), idempotencyId.ToString("N"), ETag.All, cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Ya fue liberada o no existía
        }
    }

    public async Task SaveOrderMetadataAsync(OrderMetadataRecord metadata, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var entity = new TableEntity(OrderMetaPartition, SanitizeKey(metadata.NumPedido))
        {
            ["OrderId"] = metadata.OrderId.ToString("D"),
            ["Latitud"] = metadata.Latitud.HasValue ? (double)metadata.Latitud.Value : null,
            ["Longitud"] = metadata.Longitud.HasValue ? (double)metadata.Longitud.Value : null,
            ["DireccionEntrega"] = metadata.DireccionEntrega ?? string.Empty,
            ["SavedAtUtc"] = metadata.SavedAtUtc
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task<OrderMetadataRecord?> GetOrderMetadataAsync(string numPedido, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var resp = await _table.GetEntityIfExistsAsync<TableEntity>(OrderMetaPartition, SanitizeKey(numPedido), cancellationToken: cancellationToken);
        if (!resp.HasValue || resp.Value is null) return null;
        var e = resp.Value;
        var orderId = Guid.TryParse(e.GetString("OrderId"), out var parsed) ? parsed : Guid.Empty;
        var lat = e.TryGetValue("Latitud", out var latObj) && latObj is double ld ? (decimal?)ld : null;
        var lng = e.TryGetValue("Longitud", out var lngObj) && lngObj is double lgd ? (decimal?)lgd : null;
        return new OrderMetadataRecord(
            numPedido.Trim(),
            orderId,
            lat,
            lng,
            e.GetString("DireccionEntrega"),
            e.GetDateTime("SavedAtUtc") ?? DateTime.UtcNow);
    }

    public async Task SaveCobroMetadataAsync(CobroMetadataRecord metadata, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(metadata.Correlativo)) return;
        await EnsureTableAsync(cancellationToken);
        var entity = new TableEntity(CobroMetaPartition, SanitizeKey(metadata.Correlativo))
        {
            ["Correlativo"] = metadata.Correlativo.Trim(),
            ["ComprobanteUrl"] = metadata.ComprobanteUrl ?? string.Empty,
            ["FirmaUrl"] = metadata.FirmaUrl ?? string.Empty,
            ["ReferenciaDetalle"] = metadata.ReferenciaDetalle ?? string.Empty,
            ["SavedAtUtc"] = metadata.SavedAtUtc
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, CobroMetadataRecord>> GetCobroMetadataMapAsync(IReadOnlyCollection<string> correlativos, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, CobroMetadataRecord>(StringComparer.OrdinalIgnoreCase);
        if (correlativos is null || correlativos.Count == 0)
            return result;

        var wanted = correlativos
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return result;

        await EnsureTableAsync(cancellationToken);

        if (wanted.Count == 1)
        {
            var single = wanted.First();
            var resp = await _table.GetEntityIfExistsAsync<TableEntity>(CobroMetaPartition, SanitizeKey(single), cancellationToken: cancellationToken);
            if (resp.HasValue && resp.Value is not null)
                result[single] = ReadCobroMetaEntity(resp.Value, single);
            return result;
        }

        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == CobroMetaPartition, cancellationToken: cancellationToken))
        {
            var corr = entity.GetString("Correlativo") ?? entity.RowKey;
            if (!wanted.Contains(corr)) continue;
            result[corr] = ReadCobroMetaEntity(entity, corr);
        }

        return result;
    }

    private static CobroMetadataRecord ReadCobroMetaEntity(TableEntity e, string fallbackCorr) => new(
        e.GetString("Correlativo") ?? fallbackCorr,
        string.IsNullOrWhiteSpace(e.GetString("ComprobanteUrl")) ? null : e.GetString("ComprobanteUrl"),
        string.IsNullOrWhiteSpace(e.GetString("FirmaUrl")) ? null : e.GetString("FirmaUrl"),
        string.IsNullOrWhiteSpace(e.GetString("ReferenciaDetalle")) ? null : e.GetString("ReferenciaDetalle"),
        e.GetDateTime("SavedAtUtc") ?? DateTime.UtcNow);

    public async Task<Aprobacion> UpsertApprovalAsync(Aprobacion aprobacion, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var numPedido = (aprobacion.NumPedido ?? string.Empty).Trim();
        var existing = await GetApprovalByOrderAsync(numPedido, cancellationToken);
        if (existing is not null) return existing;

        if (aprobacion.Id == Guid.Empty) aprobacion.Id = Guid.NewGuid();
        var entity = new TableEntity(ApprovalPartition, SanitizeKey(numPedido))
        {
            ["PayloadJson"] = JsonSerializer.Serialize(aprobacion),
            ["Estado"] = aprobacion.Estado
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
        return aprobacion;
    }

    public async Task<Aprobacion?> GetApprovalByOrderAsync(string numPedido, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var resp = await _table.GetEntityIfExistsAsync<TableEntity>(ApprovalPartition, SanitizeKey(numPedido), cancellationToken: cancellationToken);
        if (!resp.HasValue || resp.Value is null) return null;
        var json = resp.Value.GetString("PayloadJson");
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Aprobacion>(json);
    }

    public async Task<IReadOnlyCollection<Aprobacion>> GetPendingApprovalsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var result = new List<Aprobacion>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(
            e => e.PartitionKey == ApprovalPartition,
            cancellationToken: cancellationToken))
        {
            var estado = entity.GetString("Estado") ?? string.Empty;
            if (!estado.Equals("pending", StringComparison.OrdinalIgnoreCase) &&
                !estado.Equals("pendiente", StringComparison.OrdinalIgnoreCase))
                continue;

            var json = entity.GetString("PayloadJson");
            if (!string.IsNullOrWhiteSpace(json))
            {
                var item = JsonSerializer.Deserialize<Aprobacion>(json);
                if (item is not null) result.Add(item);
            }
        }
        return result.OrderByDescending(x => x.CreatedAt).ToList();
    }

    public async Task<bool> DecideApprovalAsync(string numPedido, string estado, Guid? decididoPor, string? comentario, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var item = await GetApprovalByOrderAsync(numPedido, cancellationToken);
        if (item is null) return false;
        if (!item.Estado.Equals("pending", StringComparison.OrdinalIgnoreCase) &&
            !item.Estado.Equals("pendiente", StringComparison.OrdinalIgnoreCase))
            return false;

        item.Estado = estado;
        item.DecididoPor = decididoPor;
        item.ComentarioDecision = comentario;

        var entity = new TableEntity(ApprovalPartition, SanitizeKey(item.NumPedido ?? numPedido))
        {
            ["PayloadJson"] = JsonSerializer.Serialize(item),
            ["Estado"] = item.Estado
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
        return true;
    }

    public async Task<WebhookEvent> StartWebhookAsync(string source, string eventKey, string eventType, string payload, CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var rowKey = SanitizeKey($"{source}_{eventKey}");
        var resp = await _table.GetEntityIfExistsAsync<TableEntity>(WebhookPartition, rowKey, cancellationToken: cancellationToken);
        if (resp.HasValue && resp.Value is not null)
        {
            var existing = JsonSerializer.Deserialize<WebhookEvent>(resp.Value.GetString("PayloadJson") ?? "{}");
            if (existing is not null)
            {
                if (existing.Status == "failed")
                {
                    existing.Status = "processing";
                    existing.Attempts++;
                    existing.LastError = null;
                    await SaveWebhookEntityAsync(rowKey, existing, cancellationToken);
                }
                return existing;
            }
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
        await SaveWebhookEntityAsync(rowKey, item, cancellationToken);
        return item;
    }

    public async Task CompleteWebhookAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await UpdateWebhookByIdAsync(id, item =>
        {
            item.Status = "processed";
            item.ProcessedAt = DateTime.UtcNow;
            item.LastError = null;
        }, cancellationToken);
    }

    public async Task FailWebhookAsync(Guid id, string error, CancellationToken cancellationToken = default)
    {
        await UpdateWebhookByIdAsync(id, item =>
        {
            item.Status = "failed";
            item.LastError = error[..Math.Min(error.Length, 1000)];
        }, cancellationToken);
    }

    private async Task UpdateWebhookByIdAsync(Guid id, Action<WebhookEvent> mutate, CancellationToken cancellationToken)
    {
        await EnsureTableAsync(cancellationToken);
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == WebhookPartition, cancellationToken: cancellationToken))
        {
            if (entity.GetString("WebhookId") != id.ToString("D")) continue;
            var item = JsonSerializer.Deserialize<WebhookEvent>(entity.GetString("PayloadJson") ?? "{}");
            if (item is null) return;
            mutate(item);
            await SaveWebhookEntityAsync(entity.RowKey, item, cancellationToken);
            return;
        }
    }

    private async Task SaveWebhookEntityAsync(string rowKey, WebhookEvent item, CancellationToken cancellationToken)
    {
        var entity = new TableEntity(WebhookPartition, rowKey)
        {
            ["WebhookId"] = item.Id.ToString("D"),
            ["PayloadJson"] = JsonSerializer.Serialize(item)
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
    }

    private static string SanitizeKey(string raw) =>
        string.Concat((raw ?? string.Empty).Trim().Where(c => c is not ('/' or '\\' or '#' or '?')));
}
