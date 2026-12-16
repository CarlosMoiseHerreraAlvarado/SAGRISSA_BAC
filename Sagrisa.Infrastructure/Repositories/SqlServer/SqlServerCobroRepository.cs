using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Repositorio 100 % nativo sobre dbo.CalenReportCobros, dbo.CalenReportFacturas,
/// dbo.CalenlEvidenciaCobrosFactura y dbo.CorrelativosApp (0 % DDL en Movil).
/// La idempotencia atómica se gestiona mediante IPwaMetadataStore (Azure Table Storage).
/// </summary>
public sealed class SqlServerCobroRepository(
    SagrisaDbContext db,
    IPwaMetadataStore metadataStore) : ICobroRepository
{
    private const string IdemCategory = "cobro";
    public int PendingPollMaxAttempts { get; init; } = 24;
    public int PendingPollDelayMs { get; init; } = 500;
    public Func<CalenReciboCommand, CancellationToken, Task<(string Correlativo, IReadOnlyList<Cobro> Cobros)>>? CustomPersistOverride { get; init; }

    public async Task<IReadOnlyCollection<Cobro>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Cobros.AsNoTracking().OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return [];

        return await LoadNativeCobrosAsync(conn, hasActive, hasHistory, null, null, null, null, null, null, cancellationToken);
    }

    public async Task<PagedResult<Cobro>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, string? codVendedor, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);

        if (!db.Database.IsSqlServer())
        {
            var source = db.Cobros.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(codCliente)) source = source.Where(x => x.CodCliente == codCliente.Trim());
            if (!string.IsNullOrWhiteSpace(codVendedor)) source = source.Where(x => x.CodVendedor == codVendedor.Trim());
            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.CreatedAt).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);
            return new PagedResult<Cobro> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var (items, totalCount) = await LoadNativeCobrosPagedAsync(
            conn,
            hasActive,
            hasHistory,
            codCliente,
            codClientesCsv: null,
            codVendedor,
            correlativo: null,
            offset: (page - 1) * size,
            take: size,
            cancellationToken);

        return new PagedResult<Cobro>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = totalCount
        };
    }

    public async Task<PagedResult<Cobro>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 50, string? codVendedor = null, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);
        if (codClientes is null || codClientes.Count == 0)
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var normalized = codClientes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (normalized.Count == 0)
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        if (!db.Database.IsSqlServer())
        {
            var source = db.Cobros.AsNoTracking().Where(x => normalized.Contains(x.CodCliente));
            if (!string.IsNullOrWhiteSpace(codVendedor)) source = source.Where(x => x.CodVendedor == codVendedor.Trim());
            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.CreatedAt).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);
            return new PagedResult<Cobro> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var csv = string.Join(",", normalized);
        var (items, totalCount) = await LoadNativeCobrosPagedAsync(
            conn,
            hasActive,
            hasHistory,
            codCliente: null,
            codClientesCsv: csv,
            codVendedor,
            correlativo: null,
            offset: (page - 1) * size,
            take: size,
            cancellationToken);

        return new PagedResult<Cobro>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = totalCount
        };
    }

    public async Task<Cobro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return null;

        var corr = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, id, cancellationToken);
        if (string.Equals(corr, "PENDING", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.IsNullOrWhiteSpace(corr))
        {
            var byCorr = await LoadNativeCobrosAsync(conn, hasActive, hasHistory, null, null, null, corr, null, null, cancellationToken);
            var first = byCorr.FirstOrDefault();
            if (first is not null)
            {
                first.Id = id;
                return first;
            }
        }

        if (hasActive)
        {
            var activeOnly = await LoadNativeCobrosAsync(conn, hasActive: true, hasHistory: false, null, null, null, null, null, null, cancellationToken);
            var activeMatch = activeOnly.FirstOrDefault(x => x.Id == id);
            if (activeMatch is not null)
                return activeMatch;
        }

        if (hasHistory)
        {
            var historyOnly = await LoadNativeCobrosAsync(conn, hasActive: false, hasHistory: true, null, null, null, null, null, null, cancellationToken);
            return historyOnly.FirstOrDefault(x => x.Id == id);
        }

        return null;
    }

    public async Task<CalenReciboResult?> ObtenerReciboRegistradoAsync(Guid idempotencyId, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
        {
            var existingMem = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == idempotencyId, cancellationToken);
            if (existingMem is null)
                return null;

            var corrMem = ExtractCorrelativo(existingMem.Referencia) ?? existingMem.Referencia ?? string.Empty;
            var linesMem = string.IsNullOrWhiteSpace(corrMem)
                ? [existingMem]
                : await db.Cobros.AsNoTracking()
                    .Where(x => x.Referencia != null && x.Referencia.StartsWith($"{corrMem}|"))
                    .ToListAsync(cancellationToken);
            return new CalenReciboResult(corrMem, true, linesMem.Count > 0 ? linesMem : [existingMem]);
        }

        var corr = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, idempotencyId, cancellationToken);
        if (string.IsNullOrWhiteSpace(corr) || string.Equals(corr, "PENDING", StringComparison.OrdinalIgnoreCase))
            return null;

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return null;

        var existingLines = await LoadNativeCobrosAsync(conn, hasActive, hasHistory, null, null, null, corr, null, null, cancellationToken);
        if (existingLines.Count == 0)
            return null;

        existingLines[0].Id = idempotencyId;
        return new CalenReciboResult(corr, true, existingLines);
    }

    public async Task<Cobro?> BuscarDuplicadoAsync(Guid? id, Guid facturaId, string? referencia, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
        {
            var refTrim = string.IsNullOrWhiteSpace(referencia) ? null : referencia.Trim();
            if (id.HasValue && refTrim is not null)
                return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.Value || (x.FacturaId == facturaId && x.Referencia == refTrim), cancellationToken);
            if (id.HasValue)
                return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.Value, cancellationToken);
            if (refTrim is not null)
                return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.FacturaId == facturaId && x.Referencia == refTrim, cancellationToken);
            return null;
        }

        if (id.HasValue)
        {
            var registered = await ObtenerReciboRegistradoAsync(id.Value, cancellationToken);
            if (registered is not null && registered.Cobros.Count > 0)
                return registered.Cobros[0];
        }

        if (!string.IsNullOrWhiteSpace(referencia))
        {
            var trimmedRef = referencia.Trim();
            var corr = ExtractCorrelativo(trimmedRef);
            if (corr is not null)
            {
                var conn = await OpenConnectionAsync(cancellationToken);
                var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
                var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
                if (hasActive || hasHistory)
                {
                    var matches = await LoadNativeCobrosAsync(conn, hasActive, hasHistory, null, null, null, corr, null, null, cancellationToken);
                    var match = matches.FirstOrDefault(x => x.FacturaId == facturaId && string.Equals(x.Referencia, trimmedRef, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) return match;
                }
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<Cobro>> ObtenerPorCorrelativoAsync(string correlativo, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(correlativo))
            return [];

        var normalized = correlativo.Trim();
        if (!db.Database.IsSqlServer())
        {
            return await db.Cobros.AsNoTracking()
                .Where(x => x.Referencia != null && x.Referencia.StartsWith(normalized))
                .OrderBy(x => x.NumFactura)
                .ToListAsync(cancellationToken);
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        if (!hasActive && !hasHistory)
            return [];

        return await LoadNativeCobrosAsync(conn, hasActive, hasHistory, null, null, null, normalized, null, null, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, decimal>> ObtenerAbonosEnTransitoPorClienteAsync(string codCliente, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(codCliente))
            return result;

        var trimmedClient = codCliente.Trim();

        if (!db.Database.IsSqlServer())
        {
            var activeMem = await db.Cobros.AsNoTracking()
                .Where(x => x.CodCliente == trimmedClient && x.Status != PaymentStatus.Rejected)
                .ToListAsync(cancellationToken);
            foreach (var c in activeMem)
            {
                if (string.IsNullOrWhiteSpace(c.NumFactura) || c.Monto <= 0m) continue;
                var key = c.NumFactura.Trim();
                result[key] = decimal.Round(result.GetValueOrDefault(key) + c.Monto, 2, MidpointRounding.AwayFromZero);
            }
            return result;
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasCobros = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
        var hasFacturas = await CanSelectAsync(conn, "dbo.CalenReportFacturas", cancellationToken);
        if (!hasCobros || !hasFacturas)
            return result;

        var hasHistorico = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
        var excludeFinalizedInGpSql = hasHistorico
            ? @"
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.CalenReportCobrosHistorico h
      WHERE RTRIM(h.Correlativo) = RTRIM(c.Correlativo)
  )"
            : string.Empty;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
SELECT LTRIM(RTRIM(ISNULL(f.Factura, ''))) AS NumFactura,
       ISNULL(SUM(ISNULL(f.MontoAbono, 0)), 0) AS TotalEnTransito
FROM dbo.CalenReportCobros c
INNER JOIN dbo.CalenReportFacturas f
    ON RTRIM(f.Correlativo) = RTRIM(c.Correlativo)
WHERE LTRIM(RTRIM(ISNULL(c.CodigoCliente, ''))) = @CodCliente
  AND LTRIM(RTRIM(ISNULL(f.Factura, ''))) <> ''
  AND UPPER(LTRIM(RTRIM(ISNULL(c.Estado, 'PENDIENTE')))) NOT IN ('ANULADO', 'RECHAZADO')
  AND UPPER(LTRIM(RTRIM(ISNULL(f.Estado, 'PENDIENTE')))) NOT IN ('ANULADO', 'RECHAZADO')
  AND UPPER(LTRIM(RTRIM(ISNULL(c.Macro, '')))) <> 'SI'{excludeFinalizedInGpSql}
GROUP BY LTRIM(RTRIM(ISNULL(f.Factura, '')));";
        AddParam(cmd, "@CodCliente", trimmedClient);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var fac = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
            var monto = reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(fac) && monto > 0m)
            {
                result[fac] = decimal.Round(monto, 2, MidpointRounding.AwayFromZero);
            }
        }

        return result;
    }

    public async Task<Cobro> CrearAsync(Cobro cobro, CancellationToken cancellationToken = default)
    {
        if (cobro.Id == Guid.Empty) cobro.Id = Guid.NewGuid();
        if (!db.Database.IsSqlServer())
        {
            db.Cobros.Add(cobro);
            await db.SaveChangesAsync(cancellationToken);
            return cobro;
        }

        var existing = await ObtenerPorIdAsync(cobro.Id, cancellationToken);
        if (existing is not null) return existing;

        var cmd = new CalenReciboCommand(
            IdempotencyId: cobro.Id,
            CodCliente: cobro.CodCliente,
            NombreCliente: cobro.CodCliente,
            CodVendedor: cobro.CodVendedor ?? string.Empty,
            MontoTotal: cobro.Monto,
            MontoLetras: cobro.Monto.ToString("0.00", CultureInfo.InvariantCulture),
            Observaciones: cobro.Notas ?? string.Empty,
            Correo: string.Empty,
            Latitud: null,
            Longitud: null,
            FirmaClienteBytes: null,
            FirmaVendedorBytes: null,
            ComprobanteRutaPrincipal: cobro.ComprobanteUrl,
            FirmaDataUrlPrincipal: cobro.FirmaUrl,
            Lineas:
            [
                new CalenFacturaLineaCommand(
                    CobroItem: new GuidCobroPair(cobro.Id, cobro.FacturaId, cobro.Monto, cobro.MetodoPago, cobro.Referencia),
                    NumFactura: cobro.NumFactura,
                    SaldoInicial: cobro.Monto,
                    MontoAbono: cobro.Monto,
                    SaldoFinal: 0m,
                    TipoPagoNombre: cobro.MetodoPago.ToString(),
                    Banco: null,
                    Identificador: "1")
            ],
            Evidencias: []);

        var res = await RegistrarReciboAsync(cmd, cancellationToken);
        return res.Cobros.FirstOrDefault() ?? cobro;
    }

    public async Task<CalenReciboResult> RegistrarReciboAsync(CalenReciboCommand command, CancellationToken cancellationToken = default)
    {
        // 1. Reserva atómica de idempotencia en IPwaMetadataStore (Azure Table Storage o memoria)
        var reserved = await metadataStore.TryReserveIdempotencyAsync(IdemCategory, command.IdempotencyId, "PENDING", cancellationToken);
        if (!reserved)
        {
            // Cerrar ventana de carrera "PENDING": hacer polling corto sin caer jamás a insertar duplicado en SQL.
            var maxPollAttempts = Math.Max(1, PendingPollMaxAttempts);
            var pollDelayMs = Math.Max(5, PendingPollDelayMs);

            for (var attempt = 0; attempt < maxPollAttempts; attempt++)
            {
                var corrExistente = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, command.IdempotencyId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(corrExistente) && !string.Equals(corrExistente, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return await BuildDuplicateResultFromCorrelativoAsync(command, corrExistente, cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(corrExistente))
                {
                    // La petición previa falló antes del commit y liberó la llave; intentamos reservar de forma atómica.
                    reserved = await metadataStore.TryReserveIdempotencyAsync(IdemCategory, command.IdempotencyId, "PENDING", cancellationToken);
                    if (reserved)
                        break;
                }

                if (attempt + 1 < maxPollAttempts)
                    await Task.Delay(pollDelayMs, cancellationToken);
            }

            if (!reserved)
            {
                var corrFinal = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, command.IdempotencyId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(corrFinal) && !string.Equals(corrFinal, "PENDING", StringComparison.OrdinalIgnoreCase))
                    return await BuildDuplicateResultFromCorrelativoAsync(command, corrFinal, cancellationToken);

                throw new CobroEnProcesoException(
                    "Este cobro ya se encuentra en proceso de registro. Espere unos segundos y verifique el historial antes de reintentar.");
            }
        }

        string? committedCorrelativo = null;
        IReadOnlyList<Cobro>? committedCobros = null;

        if (CustomPersistOverride is not null)
        {
            try
            {
                var (corrCustom, createdCustom) = await CustomPersistOverride(command, cancellationToken);
                committedCorrelativo = corrCustom;
                committedCobros = createdCustom;
                await PersistPostCommitMetadataBestEffortAsync(command, corrCustom, cancellationToken);
                return new CalenReciboResult(corrCustom, false, createdCustom);
            }
            catch
            {
                if (reserved && string.IsNullOrEmpty(committedCorrelativo))
                    await metadataStore.ReleaseIdempotencyAsync(IdemCategory, command.IdempotencyId, cancellationToken);
                throw;
            }
        }

        if (!db.Database.IsSqlServer())
        {
            try
            {
                var existingMem = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.IdempotencyId, cancellationToken);
                if (existingMem is not null)
                {
                    var existingCorr = ExtractCorrelativo(existingMem.Referencia) ?? existingMem.Referencia ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(existingCorr))
                        await PersistPostCommitMetadataBestEffortAsync(command, existingCorr, cancellationToken);
                    return new CalenReciboResult(existingCorr, true, [existingMem]);
                }

                await ValidarSaldosDisponiblesInMemoryAsync(command, cancellationToken);

                var corrMem = $"CI{DateTime.UtcNow:yyMMddHHmm}";
                var createdMem = BuildCobrosFromCommand(command, corrMem, DateTime.UtcNow);
                db.Cobros.AddRange(createdMem);
                await db.SaveChangesAsync(cancellationToken);

                committedCorrelativo = corrMem;
                committedCobros = createdMem;
                await PersistPostCommitMetadataBestEffortAsync(command, corrMem, cancellationToken);
                return new CalenReciboResult(corrMem, false, createdMem);
            }
            catch
            {
                if (reserved && string.IsNullOrEmpty(committedCorrelativo))
                    await metadataStore.ReleaseIdempotencyAsync(IdemCategory, command.IdempotencyId, cancellationToken);
                throw;
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                // Si un reintento de ExecutionStrategy ocurre después de CommitAsync, no reinsertar jamás.
                if (!string.IsNullOrEmpty(committedCorrelativo) && committedCobros is not null)
                    return new CalenReciboResult(committedCorrelativo, false, committedCobros);

                var conn = await OpenConnectionAsync(cancellationToken);
                var hasCobros = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
                var hasFacturas = await CanSelectAsync(conn, "dbo.CalenReportFacturas", cancellationToken);
                var hasHistorico = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);

                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                var dbTx = transaction.GetDbTransaction();

                await ValidarSaldosDisponiblesSqlServerAsync(conn, dbTx, command, hasCobros, hasFacturas, hasHistorico, cancellationToken);
                var correlativo = await ObtenerYReservarCorrelativoCobroSqlServerAsync(conn, dbTx, cancellationToken);
                await InsertarTablasCalenSqlServerAsync(conn, dbTx, correlativo, command, cancellationToken);
                await InsertEmailIntentionSqlServerAsync(conn, dbTx, correlativo, command.Pais, command.CorreoDestinoNotificacion, cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                var created = BuildCobrosFromCommand(command, correlativo, DateTime.UtcNow);
                committedCorrelativo = correlativo;
                committedCobros = created;

                // Post-commit: nunca liberar la reserva de idempotencia si CommitAsync ya se ejecutó.
                await PersistPostCommitMetadataBestEffortAsync(command, correlativo, cancellationToken);

                return new CalenReciboResult(correlativo, false, created);
            });
        }
        catch
        {
            if (reserved && string.IsNullOrEmpty(committedCorrelativo))
                await metadataStore.ReleaseIdempotencyAsync(IdemCategory, command.IdempotencyId, cancellationToken);
            throw;
        }
    }

    private async Task<CalenReciboResult> BuildDuplicateResultFromCorrelativoAsync(
        CalenReciboCommand command,
        string corrExistente,
        CancellationToken cancellationToken)
    {
        if (CustomPersistOverride is not null)
        {
            return new CalenReciboResult(corrExistente, true, BuildCobrosFromCommand(command, corrExistente, DateTime.UtcNow));
        }

        if (!db.Database.IsSqlServer())
        {
            var memLines = await db.Cobros.AsNoTracking()
                .Where(x => x.Referencia != null && x.Referencia.StartsWith($"{corrExistente}|"))
                .ToListAsync(cancellationToken);
            if (memLines.Count > 0)
            {
                memLines[0].Id = command.IdempotencyId;
                return new CalenReciboResult(corrExistente, true, memLines);
            }
            return new CalenReciboResult(corrExistente, true, BuildCobrosFromCommand(command, corrExistente, DateTime.UtcNow));
        }

        var connRead = await OpenConnectionAsync(cancellationToken);
        var hasActRead = await CanSelectAsync(connRead, "dbo.CalenReportCobros", cancellationToken);
        var hasHistRead = await CanSelectAsync(connRead, "dbo.CalenReportCobrosHistorico", cancellationToken);
        var existingLines = hasActRead || hasHistRead
            ? await LoadNativeCobrosAsync(connRead, hasActRead, hasHistRead, null, null, null, corrExistente, null, null, cancellationToken)
            : [];
        if (existingLines.Count > 0)
        {
            existingLines[0].Id = command.IdempotencyId;
            return new CalenReciboResult(corrExistente, true, existingLines);
        }

        return new CalenReciboResult(corrExistente, true, BuildCobrosFromCommand(command, corrExistente, DateTime.UtcNow));
    }

    private async Task PersistPostCommitMetadataBestEffortAsync(
        CalenReciboCommand command,
        string correlativo,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, command.IdempotencyId, correlativo, BindingToken(cancellationToken));
                foreach (var linea in command.Lineas)
                {
                    if (linea.CobroItem.CobroId != command.IdempotencyId)
                        await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, linea.CobroItem.CobroId, correlativo, BindingToken(cancellationToken));
                }

                var primaryLineRef = FirstNonEmptyRef(command.Lineas);
                await metadataStore.SaveCobroMetadataAsync(
                    new CobroMetadataRecord(
                        correlativo,
                        command.ComprobanteRutaPrincipal,
                        command.FirmaDataUrlPrincipal,
                        primaryLineRef,
                        DateTime.UtcNow),
                    BindingToken(cancellationToken));
                return;
            }
            catch
            {
                if (attempt == 0)
                {
                    try { await Task.Delay(150, CancellationToken.None); } catch { /* ignore */ }
                }
            }
        }
    }

    private static CancellationToken BindingToken(CancellationToken ct) =>
        ct.IsCancellationRequested ? CancellationToken.None : ct;

    private async Task ValidarSaldosDisponiblesInMemoryAsync(CalenReciboCommand command, CancellationToken cancellationToken)
    {
        var invoiceGroups = command.Lineas
            .Where(l => !string.IsNullOrWhiteSpace(l.NumFactura) && l.TechoSaldoBruto.HasValue)
            .GroupBy(l => l.NumFactura.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (invoiceGroups.Count == 0)
            return;

        var enTransitoMap = await ObtenerAbonosEnTransitoPorClienteAsync(command.CodCliente, cancellationToken);
        foreach (var grp in invoiceGroups)
        {
            var techo = grp.First().TechoSaldoBruto!.Value;
            var abonoSolicitado = decimal.Round(grp.Sum(x => x.MontoAbono), 2, MidpointRounding.AwayFromZero);
            var enTransito = enTransitoMap.TryGetValue(grp.Key, out var pend) ? pend : 0m;
            var disponible = decimal.Round(Math.Max(0m, techo - enTransito), 2, MidpointRounding.AwayFromZero);
            if (abonoSolicitado > disponible + 0.01m)
            {
                throw new CobroSaldoInsuficienteException(
                    $"El abono de la factura '{grp.Key}' (${abonoSolicitado:0.00}) supera su saldo disponible (${disponible:0.00}; existen ${enTransito:0.00} en cobros pendientes de aplicar).");
            }
        }
    }

    private static async Task ValidarSaldosDisponiblesSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        CalenReciboCommand command,
        bool hasCobros,
        bool hasFacturas,
        bool hasHistorico,
        CancellationToken cancellationToken)
    {
        if (!hasCobros || !hasFacturas)
            return;

        var invoiceGroups = command.Lineas
            .Where(l => !string.IsNullOrWhiteSpace(l.NumFactura) && l.TechoSaldoBruto.HasValue)
            .GroupBy(l => l.NumFactura.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (invoiceGroups.Count == 0)
            return;

        var excludeFinalizedInGpSql = hasHistorico
            ? @"
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.CalenReportCobrosHistorico h
      WHERE RTRIM(h.Correlativo) = RTRIM(c.Correlativo)
  )"
            : string.Empty;

        foreach (var grp in invoiceGroups)
        {
            var numFactura = grp.Key;
            var techoBruto = grp.First().TechoSaldoBruto!.Value;
            var abonoSolicitado = decimal.Round(grp.Sum(x => x.MontoAbono), 2, MidpointRounding.AwayFromZero);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = dbTx;
            cmd.CommandText = $@"
SELECT ISNULL(SUM(ISNULL(f.MontoAbono, 0)), 0)
FROM dbo.CalenReportCobros c WITH (UPDLOCK, HOLDLOCK)
INNER JOIN dbo.CalenReportFacturas f WITH (UPDLOCK, HOLDLOCK)
    ON RTRIM(f.Correlativo) = RTRIM(c.Correlativo)
WHERE LTRIM(RTRIM(ISNULL(c.CodigoCliente, ''))) = @CodCliente
  AND LTRIM(RTRIM(ISNULL(f.Factura, ''))) = @Factura
  AND UPPER(LTRIM(RTRIM(ISNULL(c.Estado, 'PENDIENTE')))) NOT IN ('ANULADO', 'RECHAZADO')
  AND UPPER(LTRIM(RTRIM(ISNULL(f.Estado, 'PENDIENTE')))) NOT IN ('ANULADO', 'RECHAZADO')
  AND UPPER(LTRIM(RTRIM(ISNULL(c.Macro, '')))) <> 'SI'{excludeFinalizedInGpSql};";
            AddParam(cmd, "@CodCliente", command.CodCliente.Trim());
            AddParam(cmd, "@Factura", numFactura);

            var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
            var enTransito = scalar is null || scalar == DBNull.Value
                ? 0m
                : decimal.Round(Convert.ToDecimal(scalar, CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero);
            var disponible = decimal.Round(Math.Max(0m, techoBruto - enTransito), 2, MidpointRounding.AwayFromZero);

            if (abonoSolicitado > disponible + 0.01m)
            {
                throw new CobroSaldoInsuficienteException(
                    $"El abono de la factura '{numFactura}' (${abonoSolicitado:0.00}) supera su saldo disponible (${disponible:0.00}; existen ${enTransito:0.00} en cobros pendientes de aplicar).");
            }
        }
    }

    public async Task<Cobro?> AplicarAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
        {
            var cobroMem = await db.Cobros.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (cobroMem is null) return null;
            cobroMem.Status = PaymentStatus.Applied;
            await db.SaveChangesAsync(cancellationToken);
            return cobroMem;
        }

        var cobro = await ObtenerPorIdAsync(id, cancellationToken);
        if (cobro is null) return null;
        if (cobro.Status == PaymentStatus.Applied) return cobro;

        var ok = await ActualizarEstadoAsync(id, PaymentStatus.Applied, cancellationToken);
        if (!ok) return null;
        cobro.Status = PaymentStatus.Applied;
        return cobro;
    }

    public async Task<bool> ActualizarEstadoAsync(Guid id, PaymentStatus status, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
        {
            var cobroMem = await db.Cobros.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (cobroMem is null) return false;
            cobroMem.Status = status;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            return false;

        var corr = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, id, cancellationToken);
        if (string.IsNullOrWhiteSpace(corr))
        {
            var hasAct = await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken);
            var hasHist = await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken);
            if (hasAct || hasHist)
            {
                var match = (await LoadNativeCobrosAsync(conn, hasAct, hasHist, null, null, null, null, null, null, cancellationToken))
                    .FirstOrDefault(x => x.Id == id);
                corr = ExtractCorrelativo(match?.Referencia) ?? match?.Referencia;
            }
        }

        if (string.IsNullOrWhiteSpace(corr)) return false;

        var nativeEstado = status switch
        {
            PaymentStatus.Applied => "APLICADO",
            PaymentStatus.Rejected => "ANULADO",
            _ => "PENDIENTE"
        };

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE dbo.CalenReportCobros SET Estado = @Estado WHERE RTRIM(Correlativo) = @Corr;
DECLARE @cobroRows int = @@ROWCOUNT;
IF OBJECT_ID('dbo.CalenReportFacturas', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.CalenReportFacturas', 'OBJECT', 'UPDATE') = 1
BEGIN
    UPDATE dbo.CalenReportFacturas SET Estado = @Estado WHERE RTRIM(Correlativo) = @Corr;
END
SELECT @cobroRows;";
        AddParam(cmd, "@Estado", nativeEstado);
        AddParam(cmd, "@Corr", corr.Trim());
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        var rows = result is null || result == DBNull.Value ? 0 : Convert.ToInt32(result);
        if (rows > 0 && status == PaymentStatus.Rejected && TryParseCorrelativoNumPedido(corr.Trim(), out var rejectedNumPedido))
        {
            await using var closeCmd = conn.CreateCommand();
            closeCmd.CommandText = @"
IF OBJECT_ID('dbo.BitacoraCorreosEnviadosCobros', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.BitacoraCorreosEnviadosCobros', 'OBJECT', 'UPDATE') = 1
BEGIN
    UPDATE dbo.BitacoraCorreosEnviadosCobros
    SET MensajeError = N'Cobro rechazado', FechaProcesado = GETDATE()
    WHERE NumPedido = @NumPedido AND FechaProcesado IS NULL AND MensajeError IS NULL;
END";
            var pNum = closeCmd.CreateParameter();
            pNum.ParameterName = "@NumPedido";
            pNum.DbType = DbType.Decimal;
            pNum.Value = rejectedNumPedido;
            closeCmd.Parameters.Add(pNum);
            await closeCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        return rows > 0;
    }

    private static async Task InsertEmailIntentionSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        string correlativo,
        string? pais,
        string? correoDestino,
        CancellationToken cancellationToken)
    {
        if (!TryParseCorrelativoNumPedido(correlativo, out var numPedido))
            return;

        var country = string.IsNullOrWhiteSpace(pais) ? null : pais.Trim();
        if (string.IsNullOrWhiteSpace(country))
            return;

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = dbTx;
        cmd.CommandText = @"
IF OBJECT_ID('dbo.BitacoraCorreosEnviadosCobros', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.BitacoraCorreosEnviadosCobros', 'OBJECT', 'INSERT') = 1
   AND NOT EXISTS (
       SELECT 1
       FROM dbo.BitacoraCorreosEnviadosCobros WITH (UPDLOCK, HOLDLOCK)
       WHERE NumPedido = @NumPedido
   )
BEGIN
    INSERT INTO dbo.BitacoraCorreosEnviadosCobros
        (NumPedido, FechaRegistro, FechaProcesado, MensajeError, Pais, CorreoDestino, CorreoEnvia)
    VALUES
        (@NumPedido, GETDATE(), NULL, NULL, @Pais, @CorreoDestino, @CorreoEnvia);
END";
        var pNum = cmd.CreateParameter();
        pNum.ParameterName = "@NumPedido";
        pNum.DbType = DbType.Decimal;
        pNum.Value = numPedido;
        cmd.Parameters.Add(pNum);
        AddParam(cmd, "@Pais", country);
        AddParam(cmd, "@CorreoDestino", string.IsNullOrWhiteSpace(correoDestino) ? null : TruncateOrNull(correoDestino, 250));
        AddParam(cmd, "@CorreoEnvia", "iabot@sagrisa.com");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool TryParseCorrelativoNumPedido(string correlativo, out decimal numPedido)
    {
        numPedido = 0;
        var trimmed = (correlativo ?? string.Empty).Trim();
        var digits = trimmed.StartsWith("CI", StringComparison.OrdinalIgnoreCase)
            ? trimmed[2..]
            : trimmed;
        return digits.Length is >= 1 and <= 18
            && digits.All(char.IsDigit)
            && decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out numPedido);
    }

    private static List<Cobro> BuildCobrosFromCommand(CalenReciboCommand command, string correlativo, DateTime now)
    {
        var created = new List<Cobro>(command.Lineas.Count);
        foreach (var linea in command.Lineas)
        {
            var refCompuesta = string.IsNullOrWhiteSpace(linea.CobroItem.Referencia)
                ? $"{correlativo}|{linea.Identificador}"
                : $"{correlativo}|{linea.Identificador}|{linea.CobroItem.Referencia}";
            if (refCompuesta.Length > 100) refCompuesta = refCompuesta[..100];

            created.Add(new Cobro
            {
                Id = linea.CobroItem.CobroId,
                FacturaId = linea.CobroItem.FacturaId,
                NumFactura = linea.NumFactura,
                CodCliente = command.CodCliente,
                CodVendedor = command.CodVendedor,
                Monto = linea.MontoAbono,
                MetodoPago = linea.CobroItem.MetodoPago,
                Referencia = refCompuesta,
                ComprobanteUrl = command.ComprobanteRutaPrincipal,
                FirmaUrl = command.FirmaDataUrlPrincipal,
                Status = PaymentStatus.Pending,
                Notas = command.Observaciones,
                CreatedAt = now
            });
        }
        return created;
    }

    private async Task<List<Cobro>> LoadNativeCobrosAsync(
        System.Data.Common.DbConnection conn,
        bool hasActive,
        bool hasHistory,
        string? codCliente,
        string? codClientesCsv,
        string? codVendedor,
        string? correlativo,
        int? offset,
        int? take,
        CancellationToken cancellationToken)
    {
        var (items, _) = await LoadNativeCobrosInternalAsync(
            conn, hasActive, hasHistory, codCliente, codClientesCsv, codVendedor, correlativo, offset, take, includeTotal: false, cancellationToken);
        return items;
    }

    private Task<(List<Cobro> Items, int TotalCount)> LoadNativeCobrosPagedAsync(
        System.Data.Common.DbConnection conn,
        bool hasActive,
        bool hasHistory,
        string? codCliente,
        string? codClientesCsv,
        string? codVendedor,
        string? correlativo,
        int offset,
        int take,
        CancellationToken cancellationToken)
        => LoadNativeCobrosInternalAsync(
            conn, hasActive, hasHistory, codCliente, codClientesCsv, codVendedor, correlativo, offset, take, includeTotal: true, cancellationToken);

    private async Task<(List<Cobro> Items, int TotalCount)> LoadNativeCobrosInternalAsync(
        System.Data.Common.DbConnection conn,
        bool hasActive,
        bool hasHistory,
        string? codCliente,
        string? codClientesCsv,
        string? codVendedor,
        string? correlativo,
        int? offset,
        int? take,
        bool includeTotal,
        CancellationToken cancellationToken)
    {
        if (!hasActive && !hasHistory)
            return ([], 0);

        var hasFacturas = hasActive && await CanSelectAsync(conn, "dbo.CalenReportFacturas", cancellationToken);
        var hasFacturasHist = hasHistory && await CanSelectAsync(conn, "dbo.CalenReportFacturasHistorico", cancellationToken);
        var hasEvidencia = await CanSelectAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", cancellationToken)
            && await ColumnExistsAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", "RutaEvidencia", cancellationToken);

        using var cmd = conn.CreateCommand();
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            filters.Add("RTRIM(c.CodigoCliente) = @CodCliente");
            AddParam(cmd, "@CodCliente", codCliente.Trim());
        }
        if (!string.IsNullOrWhiteSpace(codClientesCsv))
        {
            filters.Add("RTRIM(c.CodigoCliente) IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@ClientsCsv, ','))");
            AddParam(cmd, "@ClientsCsv", codClientesCsv);
        }
        if (!string.IsNullOrWhiteSpace(codVendedor))
        {
            filters.Add("RTRIM(c.CodigoVendedor) = @CodVendedor");
            AddParam(cmd, "@CodVendedor", codVendedor.Trim());
        }
        if (!string.IsNullOrWhiteSpace(correlativo))
        {
            filters.Add("RTRIM(c.Correlativo) = @Corr");
            AddParam(cmd, "@Corr", correlativo.Trim());
        }

        string BuildBranchSql(string cobrosTable, string? facturasTable, bool excludeActive)
        {
            var branchFilters = new List<string>(filters);
            if (excludeActive && hasActive)
                branchFilters.Add("NOT EXISTS (SELECT 1 FROM dbo.CalenReportCobros ac WHERE RTRIM(ac.Correlativo) = RTRIM(c.Correlativo))");
            var where = branchFilters.Count > 0 ? $" WHERE {string.Join(" AND ", branchFilters)}" : string.Empty;

            var eviSelect = hasEvidencia ? "ISNULL(ev.RutaEvidencia, '')" : "''";
            var eviApply = hasEvidencia
                ? (!string.IsNullOrWhiteSpace(facturasTable)
                    ? @"
OUTER APPLY (
    SELECT TOP 1 RTRIM(e.RutaEvidencia) AS RutaEvidencia
    FROM dbo.CalenlEvidenciaCobrosFactura e
    WHERE RTRIM(e.Correlativo) = RTRIM(c.Correlativo)
      AND (NULLIF(RTRIM(ISNULL(f.Identificador, '')), '') IS NULL OR RTRIM(e.IdentificadorPago) = RTRIM(f.Identificador))
) ev"
                    : @"
OUTER APPLY (
    SELECT TOP 1 RTRIM(e.RutaEvidencia) AS RutaEvidencia
    FROM dbo.CalenlEvidenciaCobrosFactura e
    WHERE RTRIM(e.Correlativo) = RTRIM(c.Correlativo)
) ev")
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(facturasTable))
            {
                return $@"
SELECT
    RTRIM(ISNULL(c.Correlativo, '')) AS Correlativo,
    RTRIM(ISNULL(c.CodigoCliente, '')) AS CodigoCliente,
    RTRIM(ISNULL(c.CodigoVendedor, '')) AS CodigoVendedor,
    c.Fecha,
    RTRIM(ISNULL(c.Montototal, '0')) AS Montototal,
    RTRIM(ISNULL(c.Estado, 'PENDIENTE')) AS Estado,
    RTRIM(ISNULL(c.Observaciones, '')) AS Observaciones,
    RTRIM(ISNULL(f.Factura, '')) AS Factura,
    ISNULL(f.MontoAbono, 0) AS MontoAbono,
    RTRIM(ISNULL(f.Identificador, '1')) AS Identificador,
    RTRIM(ISNULL(f.Tipo, 'Efectivo')) AS TipoPago,
    ISNULL(f.NCheque, 0) AS NCheque,
    {eviSelect} AS RutaEvidencia,
    CASE
        WHEN DATALENGTH(c.Firma) > 0 THEN 'firmado-cliente'
        WHEN DATALENGTH(c.FirmaVendedor) > 0 THEN 'firmado-vendedor'
        ELSE ''
    END AS FirmaFlag,
    ISNULL(f.NTarjeta, 0) AS NTarjeta
FROM {cobrosTable} c
LEFT JOIN {facturasTable} f ON RTRIM(f.Correlativo) = RTRIM(c.Correlativo){eviApply}{where}";
            }

            return $@"
SELECT
    RTRIM(ISNULL(c.Correlativo, '')) AS Correlativo,
    RTRIM(ISNULL(c.CodigoCliente, '')) AS CodigoCliente,
    RTRIM(ISNULL(c.CodigoVendedor, '')) AS CodigoVendedor,
    c.Fecha,
    RTRIM(ISNULL(c.Montototal, '0')) AS Montototal,
    RTRIM(ISNULL(c.Estado, 'PENDIENTE')) AS Estado,
    RTRIM(ISNULL(c.Observaciones, '')) AS Observaciones,
    '' AS Factura,
    CONVERT(decimal(18,2), 0) AS MontoAbono,
    '1' AS Identificador,
    'Efectivo' AS TipoPago,
    CONVERT(int, 0) AS NCheque,
    {eviSelect} AS RutaEvidencia,
    CASE
        WHEN DATALENGTH(c.Firma) > 0 THEN 'firmado-cliente'
        WHEN DATALENGTH(c.FirmaVendedor) > 0 THEN 'firmado-vendedor'
        ELSE ''
    END AS FirmaFlag,
    CONVERT(int, 0) AS NTarjeta
FROM {cobrosTable} c{eviApply}{where}";
        }

        var branches = new List<string>(2);
        if (hasActive)
            branches.Add(BuildBranchSql("dbo.CalenReportCobros", hasFacturas ? "dbo.CalenReportFacturas" : null, excludeActive: false));
        if (hasHistory)
            branches.Add(BuildBranchSql("dbo.CalenReportCobrosHistorico", hasFacturasHist ? "dbo.CalenReportFacturasHistorico" : null, excludeActive: true));

        var unionSql = string.Join("\nUNION ALL\n", branches);
        var pagingSql = offset.HasValue && take.HasValue
            ? $"\nOFFSET {offset.Value} ROWS FETCH NEXT {take.Value} ROWS ONLY"
            : string.Empty;
        var countCol = includeTotal ? ", COUNT(*) OVER() AS __TotalCount" : string.Empty;

        cmd.CommandText = $@"
WITH Combined AS (
{unionSql}
)
SELECT *{countCol}
FROM Combined
ORDER BY Fecha DESC, Correlativo DESC{pagingSql};";

        var list = new List<Cobro>();
        int? totalCount = null;
        using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var corr = reader.GetString(0);
                var cli = reader.GetString(1);
                var vend = reader.GetString(2);
                var fecha = reader.IsDBNull(3) ? DateTime.UtcNow : reader.GetDateTime(3);
                var totalHeader = decimal.TryParse(reader.GetString(4), NumberStyles.Any, CultureInfo.InvariantCulture, out var th) ? th : 0m;
                var estadoRaw = reader.GetString(5);
                var obs = reader.GetString(6);
                var numFactura = reader.GetString(7);
                var abono = reader.IsDBNull(8) ? 0m : Convert.ToDecimal(reader.GetValue(8));
                var ident = reader.GetString(9);
                var tipoRaw = reader.IsDBNull(10) ? string.Empty : reader.GetString(10);
                var nCheque = reader.IsDBNull(11) ? 0 : Convert.ToInt32(reader.GetValue(11));
                var rutaEvi = reader.IsDBNull(12) ? null : reader.GetString(12);
                var firmaFlag = reader.IsDBNull(13) ? null : reader.GetString(13);
                var nTarjeta = reader.IsDBNull(14) ? 0 : Convert.ToInt32(reader.GetValue(14));
                if (includeTotal && totalCount is null)
                    totalCount = Convert.ToInt32(reader.GetValue(15));

                var monto = abono > 0 ? abono : totalHeader;
                var facturaId = !string.IsNullOrWhiteSpace(numFactura)
                    ? CreateDeterministicGuid($"{numFactura}_{cli}")
                    : Guid.Empty;
                var refParts = new List<string>(3) { corr };
                if (!string.IsNullOrWhiteSpace(ident)) refParts.Add(ident);
                if (nCheque > 0) refParts.Add(nCheque.ToString(CultureInfo.InvariantCulture));
                else if (nTarjeta > 0) refParts.Add(nTarjeta.ToString(CultureInfo.InvariantCulture));
                var referencia = string.Join("|", refParts);

                list.Add(new Cobro
                {
                    Id = CreateDeterministicGuid($"sagrisa-cobro:{corr}:{ident}:{numFactura}"),
                    FacturaId = facturaId,
                    NumFactura = numFactura,
                    CodCliente = cli,
                    CodVendedor = vend,
                    Monto = monto,
                    MetodoPago = MapNativePaymentMethod(tipoRaw),
                    Referencia = referencia,
                    ComprobanteUrl = string.IsNullOrWhiteSpace(rutaEvi) ? null : rutaEvi,
                    FirmaUrl = string.IsNullOrWhiteSpace(firmaFlag) ? null : firmaFlag,
                    Status = MapNativePaymentStatus(estadoRaw),
                    Notas = obs,
                    CreatedAt = fecha
                });
            }
        }

        if (list.Count > 0)
        {
            var corrs = list.Select(x => ExtractCorrelativo(x.Referencia))
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (corrs.Count > 0)
            {
                var metaMap = await metadataStore.GetCobroMetadataMapAsync(corrs, cancellationToken);
                foreach (var c in list)
                {
                    var corr = ExtractCorrelativo(c.Referencia);
                    if (corr is null || !metaMap.TryGetValue(corr, out var meta)) continue;
                    if (string.IsNullOrWhiteSpace(c.ComprobanteUrl) && !string.IsNullOrWhiteSpace(meta.ComprobanteUrl))
                        c.ComprobanteUrl = meta.ComprobanteUrl;
                    if (string.IsNullOrWhiteSpace(c.FirmaUrl) && !string.IsNullOrWhiteSpace(meta.FirmaUrl))
                        c.FirmaUrl = meta.FirmaUrl;
                    if (!string.IsNullOrWhiteSpace(meta.ReferenciaDetalle) &&
                        c.Referencia is not null &&
                        !c.Referencia.Contains(meta.ReferenciaDetalle, StringComparison.OrdinalIgnoreCase))
                    {
                        c.Referencia = $"{c.Referencia}|{meta.ReferenciaDetalle}";
                    }
                }
            }
        }

        var finalTotal = totalCount ?? list.Count;
        if (includeTotal && list.Count == 0 && offset is > 0)
        {
            using var countCmd = conn.CreateCommand();
            foreach (System.Data.Common.DbParameter p in cmd.Parameters)
                AddParam(countCmd, p.ParameterName, p.Value);
            countCmd.CommandText = $"SELECT COUNT_BIG(*) FROM ({unionSql}) AS c;";
            var cObj = await countCmd.ExecuteScalarAsync(cancellationToken);
            finalTotal = cObj is null || cObj == DBNull.Value ? 0 : Convert.ToInt32(cObj);
        }

        return (list, finalTotal);
    }

    private async Task<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);
        return conn;
    }

    private static Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);

    private static Task<bool> CanSelectAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);

    private static Task<bool> ColumnExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        string columnName,
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? tx = null)
        => SqlObjectMetadataCache.ColumnExistsAsync(conn, objectName, columnName, cancellationToken, tx);

    private static PaymentMethod MapNativePaymentMethod(string? tipo) => (tipo ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "cheque" or "check" => PaymentMethod.Cheque,
        "remesa" or "transferencia" or "transfer" or "tarjeta" or "card" => PaymentMethod.Transferencia,
        _ => PaymentMethod.Efectivo
    };

    private static PaymentStatus MapNativePaymentStatus(string? estado) => (estado ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "APLICADO" or "APPLIED" or "PROCESADO" or "PAGADO" or "FINALIZADO" => PaymentStatus.Applied,
        "ANULADO" or "RECHAZADO" or "REJECTED" => PaymentStatus.Rejected,
        _ => PaymentStatus.Pending
    };

    private static Guid CreateDeterministicGuid(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }

    private static async Task<string> ObtenerYReservarCorrelativoCobroSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = dbTx;
        cmd.CommandText = @"
DECLARE @maxExistente int = 0;

IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.CalenReportCobros', 'OBJECT', 'SELECT') = 1
BEGIN
    DECLARE @maxAct int;
    SELECT @maxAct = MAX(TRY_CONVERT(int, SUBSTRING(LTRIM(RTRIM(Correlativo)), 3, 20)))
    FROM dbo.CalenReportCobros WITH (UPDLOCK, HOLDLOCK)
    WHERE Correlativo LIKE 'CI[0-9]%'
      AND LEN(LTRIM(RTRIM(Correlativo))) <= 9;
    IF ISNULL(@maxAct, 0) > @maxExistente SET @maxExistente = @maxAct;
END

IF OBJECT_ID('dbo.CalenReportCobrosHistorico', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.CalenReportCobrosHistorico', 'OBJECT', 'SELECT') = 1
BEGIN
    DECLARE @maxHist int;
    SELECT @maxHist = MAX(TRY_CONVERT(int, SUBSTRING(LTRIM(RTRIM(Correlativo)), 3, 20)))
    FROM dbo.CalenReportCobrosHistorico WITH (UPDLOCK, HOLDLOCK)
    WHERE Correlativo LIKE 'CI[0-9]%'
      AND LEN(LTRIM(RTRIM(Correlativo))) <= 9;
    IF ISNULL(@maxHist, 0) > @maxExistente SET @maxExistente = @maxHist;
END

DECLARE @raw varchar(50) = NULL;
DECLARE @num int = NULL;

IF OBJECT_ID('dbo.CorelativosApp', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.CorelativosApp', 'OBJECT', 'SELECT') = 1
BEGIN
    SELECT @raw = Correlativo
    FROM dbo.CorelativosApp WITH (UPDLOCK, HOLDLOCK)
    WHERE App = 'Planeador';
    SET @num = TRY_CONVERT(int, REPLACE(UPPER(ISNULL(@raw, '')), 'CI', ''));

    IF @num IS NULL OR @num <= @maxExistente
        SET @num = (CASE WHEN @maxExistente > 0 THEN @maxExistente ELSE 3857 END) + 1;

    DECLARE @assigned1 varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num), 6);
    DECLARE @next1 varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num + 1), 6);

    IF HAS_PERMS_BY_NAME('dbo.CorelativosApp', 'OBJECT', 'UPDATE') = 1
    BEGIN
        IF EXISTS (SELECT 1 FROM dbo.CorelativosApp WHERE App = 'Planeador')
            UPDATE dbo.CorelativosApp SET Correlativo = @next1 WHERE App = 'Planeador';
        ELSE IF HAS_PERMS_BY_NAME('dbo.CorelativosApp', 'OBJECT', 'INSERT') = 1
            INSERT INTO dbo.CorelativosApp (Correlativo, App) VALUES (@next1, 'Planeador');
    END

    SELECT @assigned1;
END
ELSE IF @maxExistente > 0
BEGIN
    SELECT 'CI' + RIGHT('000000' + CONVERT(varchar(20), @maxExistente + 1), 6);
END
ELSE
BEGIN
    SELECT 'CI' + FORMAT(GETUTCDATE(), 'yyMMddHHmm');
END";
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        return scalar?.ToString() ?? $"CI{DateTime.UtcNow:yyMMddHHmm}";
    }

    private static async Task InsertarTablasCalenSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        string correlativo,
        CalenReciboCommand command,
        CancellationToken cancellationToken)
    {
        var montoTexto = command.MontoTotal.ToString("0.##", CultureInfo.InvariantCulture);
        if (montoTexto.Length > 10)
        {
            montoTexto = decimal.Round(command.MontoTotal, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            if (montoTexto.Length > 10) montoTexto = montoTexto[..10];
        }

        await using (var cmdCobro = conn.CreateCommand())
        {
            cmdCobro.Transaction = dbTx;
            cmdCobro.CommandText = @"
IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.CalenReportCobros (
        Correlativo, NombreCliente, CodigoCliente, Fecha, Montototal, MontoLetras,
        Estado, Observaciones, CodigoVendedor, Firma, Latitud, Longitud,
        FirmaVendedor, Macro, Correo, CodigoMot
    )
    VALUES (
        @Correlativo, @NombreCliente, @CodigoCliente, CAST(GETUTCDATE() AS date), @MontoTotal, @MontoLetras,
        'Pendiente', @Observaciones, @CodigoVendedor, @Firma, @Latitud, @Longitud,
        @FirmaVendedor, NULL, @Correo, NULL
    );
END";
            AddParam(cmdCobro, "@Correlativo", Truncate(correlativo, 50));
            AddParam(cmdCobro, "@NombreCliente", Truncate(command.NombreCliente, 100));
            AddParam(cmdCobro, "@CodigoCliente", Truncate(command.CodCliente, 50));
            AddParam(cmdCobro, "@MontoTotal", montoTexto);
            AddParam(cmdCobro, "@MontoLetras", Truncate(command.MontoLetras, 500));
            AddParam(cmdCobro, "@Observaciones", TruncateOrNull(command.Observaciones, 500));
            AddParam(cmdCobro, "@CodigoVendedor", Truncate(command.CodVendedor, 50));
            AddBinaryParam(cmdCobro, "@Firma", command.FirmaClienteBytes);
            AddParam(cmdCobro, "@Latitud", TruncateOrNull(command.Latitud, 50));
            AddParam(cmdCobro, "@Longitud", TruncateOrNull(command.Longitud, 50));
            AddBinaryParam(cmdCobro, "@FirmaVendedor", command.FirmaVendedorBytes);
            AddParam(cmdCobro, "@Correo", TruncateOrNull(command.Correo, 150));
            await cmdCobro.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var linea in command.Lineas)
        {
            await using var cmdFac = conn.CreateCommand();
            cmdFac.Transaction = dbTx;
            cmdFac.CommandText = @"
IF OBJECT_ID('dbo.CalenReportFacturas', 'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.CalenReportFacturas (
        Correlativo, Factura, CodigoCliente, SaldoI, MontoAbono, SaldoFactura,
        Banco, Estado, Tipo, Posicion, NCheque, BancoEnvio, Identificador, NTarjeta
    )
    VALUES (
        @Correlativo, @Factura, @CodigoCliente, @SaldoI, @MontoAbono, @SaldoFactura,
        @Banco, 'Pendiente', @Tipo, NULL, @NCheque, NULL, @Identificador, @NTarjeta
    );
END";
            var isCard = string.Equals(linea.TipoPagoNombre, "Tarjeta", StringComparison.OrdinalIgnoreCase);
            var numericRef = TryExtractNumericRef(linea.CobroItem.Referencia);
            var nCheque = !isCard && linea.CobroItem.MetodoPago is PaymentMethod.Cheque or PaymentMethod.Transferencia
                ? numericRef
                : 0;
            var nTarjeta = isCard ? numericRef : 0;
            AddParam(cmdFac, "@Correlativo", Truncate(correlativo, 50));
            AddParam(cmdFac, "@Factura", Truncate(linea.NumFactura, 100));
            AddParam(cmdFac, "@CodigoCliente", Truncate(command.CodCliente, 50));
            AddDecimalParam(cmdFac, "@SaldoI", linea.SaldoInicial);
            AddDecimalParam(cmdFac, "@MontoAbono", linea.MontoAbono);
            AddDecimalParam(cmdFac, "@SaldoFactura", linea.SaldoFinal);
            AddParam(cmdFac, "@Banco", TruncateOrNull(linea.Banco, 25));
            AddParam(cmdFac, "@Tipo", Truncate(linea.TipoPagoNombre, 50));
            AddParam(cmdFac, "@NCheque", nCheque);
            AddParam(cmdFac, "@Identificador", Truncate(linea.Identificador, 100));
            AddParam(cmdFac, "@NTarjeta", nTarjeta);
            await cmdFac.ExecuteNonQueryAsync(cancellationToken);
        }

        if (command.Evidencias.Count > 0 && await SqlObjectMetadataCache.ExistsAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", "U", cancellationToken, dbTx))
        {
            var hasRutaEvidencia = await ColumnExistsAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", "RutaEvidencia", cancellationToken, dbTx);
            foreach (var evi in command.Evidencias)
            {
                await using var cmdEvi = conn.CreateCommand();
                cmdEvi.Transaction = dbTx;
                cmdEvi.CommandText = hasRutaEvidencia
                    ? @"INSERT INTO dbo.CalenlEvidenciaCobrosFactura (Correlativo, RutaEvidencia, IdentificadorPago)
VALUES (@Correlativo, @RutaEvidencia, @IdentificadorPago);"
                    : @"INSERT INTO dbo.CalenlEvidenciaCobrosFactura (Correlativo, IdentificadorPago)
VALUES (@Correlativo, @IdentificadorPago);";
                AddParam(cmdEvi, "@Correlativo", Truncate(correlativo, 50));
                if (hasRutaEvidencia)
                    AddParam(cmdEvi, "@RutaEvidencia", Truncate(evi.RutaEvidencia, 500));
                AddParam(cmdEvi, "@IdentificadorPago", Truncate(evi.IdentificadorPago, 50));
                await cmdEvi.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static void AddDecimalParam(System.Data.Common.DbCommand cmd, string name, decimal value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Decimal;
        p.Value = decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        cmd.Parameters.Add(p);
    }

    private static void AddBinaryParam(System.Data.Common.DbCommand cmd, string name, byte[]? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Binary;
        p.Value = value is { Length: > 0 } ? value : DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static string? TruncateOrNull(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static int TryExtractNumericRef(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 0) return 0;
        if (digits.Length > 9) digits = digits[^9..];
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ? num : 0;
    }

    private static string? FirstNonEmptyRef(IReadOnlyList<CalenFacturaLineaCommand> lineas)
        => lineas
            .Select(l => l.CobroItem.Referencia)
            .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
            ?.Trim();

    private static string? ExtractCorrelativo(string? referencia)
    {
        if (string.IsNullOrWhiteSpace(referencia)) return null;
        var idx = referencia.IndexOf('|');
        return idx > 0 ? referencia[..idx].Trim() : null;
    }
}

