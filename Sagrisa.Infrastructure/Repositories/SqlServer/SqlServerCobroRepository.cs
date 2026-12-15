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

    public async Task<IReadOnlyCollection<Cobro>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Cobros.AsNoTracking().OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            return [];

        return await LoadNativeCobrosAsync(conn, null, null, null, null, cancellationToken);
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
        if (!await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var all = await LoadNativeCobrosAsync(conn, codCliente, codVendedor, null, null, cancellationToken);
        return new PagedResult<Cobro>
        {
            Items = all.Skip((page - 1) * size).Take(size).ToList(),
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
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
        if (!await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var all = (await LoadNativeCobrosAsync(conn, null, codVendedor, null, null, cancellationToken))
            .Where(x => normalized.Contains(x.CodCliente))
            .ToList();

        return new PagedResult<Cobro>
        {
            Items = all.Skip((page - 1) * size).Take(size).ToList(),
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
        };
    }

    public async Task<Cobro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            return null;

        var corr = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, id, cancellationToken);
        if (!string.IsNullOrWhiteSpace(corr))
        {
            var byCorr = await LoadNativeCobrosAsync(conn, null, null, corr, null, cancellationToken);
            var first = byCorr.FirstOrDefault();
            if (first is not null)
            {
                first.Id = id;
                return first;
            }
        }

        var all = await LoadNativeCobrosAsync(conn, null, null, null, null, cancellationToken);
        return all.FirstOrDefault(x => x.Id == id);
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
            var found = await ObtenerPorIdAsync(id.Value, cancellationToken);
            if (found is not null) return found;
        }

        if (!string.IsNullOrWhiteSpace(referencia))
        {
            var corr = ExtractCorrelativo(referencia) ?? referencia.Trim();
            var conn = await OpenConnectionAsync(cancellationToken);
            if (await ObjectExistsAsync(conn, "dbo.CalenReportCobros", cancellationToken))
            {
                var matches = await LoadNativeCobrosAsync(conn, null, null, corr, null, cancellationToken);
                var match = matches.FirstOrDefault(x => x.FacturaId == facturaId && string.Equals(x.Referencia, referencia.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
        }

        return null;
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
        if (!db.Database.IsSqlServer())
        {
            var existingMem = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.IdempotencyId, cancellationToken);
            if (existingMem is not null)
                return new CalenReciboResult(ExtractCorrelativo(existingMem.Referencia) ?? existingMem.Referencia ?? string.Empty, true, [existingMem]);

            var corrMem = $"CI{DateTime.UtcNow:yyMMddHHmm}";
            var createdMem = BuildCobrosFromCommand(command, corrMem, DateTime.UtcNow);
            db.Cobros.AddRange(createdMem);
            await db.SaveChangesAsync(cancellationToken);
            return new CalenReciboResult(corrMem, false, createdMem);
        }

        // 1. Reserva atómica de idempotencia en IPwaMetadataStore (Azure Table Storage)
        var reserved = await metadataStore.TryReserveIdempotencyAsync(IdemCategory, command.IdempotencyId, "PENDING", cancellationToken);
        if (!reserved)
        {
            var corrExistente = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, command.IdempotencyId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(corrExistente) && !string.Equals(corrExistente, "PENDING", StringComparison.Ordinal))
            {
                var connRead = await OpenConnectionAsync(cancellationToken);
                var existingLines = await ObjectExistsAsync(connRead, "dbo.CalenReportCobros", cancellationToken)
                    ? await LoadNativeCobrosAsync(connRead, null, null, corrExistente, null, cancellationToken)
                    : [];
                if (existingLines.Count > 0)
                {
                    existingLines[0].Id = command.IdempotencyId;
                    return new CalenReciboResult(corrExistente, true, existingLines);
                }
                return new CalenReciboResult(corrExistente, true, BuildCobrosFromCommand(command, corrExistente, DateTime.UtcNow));
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                var conn = await OpenConnectionAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                var dbTx = transaction.GetDbTransaction();

                var correlativo = await ObtenerYReservarCorrelativoCobroSqlServerAsync(conn, dbTx, cancellationToken);
                await InsertarTablasCalenSqlServerAsync(conn, dbTx, correlativo, command, cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, command.IdempotencyId, correlativo, cancellationToken);
                foreach (var linea in command.Lineas)
                {
                    if (linea.CobroItem.CobroId != command.IdempotencyId)
                        await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, linea.CobroItem.CobroId, correlativo, cancellationToken);
                }

                var primaryLineRef = FirstNonEmptyRef(command.Lineas);
                await metadataStore.SaveCobroMetadataAsync(
                    new CobroMetadataRecord(
                        correlativo,
                        command.ComprobanteRutaPrincipal,
                        command.FirmaDataUrlPrincipal,
                        primaryLineRef,
                        DateTime.UtcNow),
                    cancellationToken);

                var created = BuildCobrosFromCommand(command, correlativo, DateTime.UtcNow);
                return new CalenReciboResult(correlativo, false, created);
            });
        }
        catch
        {
            if (reserved)
                await metadataStore.ReleaseIdempotencyAsync(IdemCategory, command.IdempotencyId, cancellationToken);
            throw;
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
            var match = (await LoadNativeCobrosAsync(conn, null, null, null, null, cancellationToken))
                .FirstOrDefault(x => x.Id == id);
            corr = ExtractCorrelativo(match?.Referencia) ?? match?.Referencia;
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
        return rows > 0;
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
        string? codCliente,
        string? codVendedor,
        string? correlativo,
        int? top,
        CancellationToken cancellationToken)
    {
        var hasFacturas = await CanSelectAsync(conn, "dbo.CalenReportFacturas", cancellationToken);
        var hasEvidencia = await CanSelectAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", cancellationToken)
            && await ColumnExistsAsync(conn, "dbo.CalenlEvidenciaCobrosFactura", "RutaEvidencia", cancellationToken);
        var filters = new List<string>();
        using var cmd = conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            filters.Add("RTRIM(c.CodigoCliente) = @CodCliente");
            AddParam(cmd, "@CodCliente", codCliente.Trim());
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

        var where = filters.Count > 0 ? $" WHERE {string.Join(" AND ", filters)}" : string.Empty;
        var topClause = top.HasValue ? $"TOP ({top.Value}) " : string.Empty;
        var eviSelect = hasEvidencia ? "ISNULL(ev.RutaEvidencia, '')" : "''";
        var eviApply = hasEvidencia
            ? (hasFacturas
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

        cmd.CommandText = hasFacturas
            ? $@"
SELECT {topClause}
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
FROM dbo.CalenReportCobros c
LEFT JOIN dbo.CalenReportFacturas f ON RTRIM(f.Correlativo) = RTRIM(c.Correlativo){eviApply}{where}
ORDER BY c.Fecha DESC, c.Correlativo DESC;"
            : $@"
SELECT {topClause}
    RTRIM(ISNULL(c.Correlativo, '')) AS Correlativo,
    RTRIM(ISNULL(c.CodigoCliente, '')) AS CodigoCliente,
    RTRIM(ISNULL(c.CodigoVendedor, '')) AS CodigoVendedor,
    c.Fecha,
    RTRIM(ISNULL(c.Montototal, '0')) AS Montototal,
    RTRIM(ISNULL(c.Estado, 'PENDIENTE')) AS Estado,
    RTRIM(ISNULL(c.Observaciones, '')) AS Observaciones,
    '' AS Factura,
    CONVERT(decimal(18,2), 0) AS Abono,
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
FROM dbo.CalenReportCobros c{eviApply}{where}
ORDER BY c.Fecha DESC, c.Correlativo DESC;";

        var list = new List<Cobro>();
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

        return list;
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
        "APLICADO" or "APPLIED" or "PROCESADO" or "PAGADO" => PaymentStatus.Applied,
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
IF OBJECT_ID('dbo.CorrelativosApp', 'U') IS NOT NULL
BEGIN
    DECLARE @raw varchar(50);
    SELECT @raw = Correlativo
    FROM dbo.CorrelativosApp WITH (UPDLOCK, HOLDLOCK)
    WHERE App = 'Planeador';

    DECLARE @num int = TRY_CONVERT(int, REPLACE(UPPER(ISNULL(@raw, '')), 'CI', ''));

    IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
    BEGIN
        DECLARE @maxExistente int;
        SELECT @maxExistente = MAX(TRY_CONVERT(int, SUBSTRING(LTRIM(RTRIM(Correlativo)), 3, 20)))
        FROM dbo.CalenReportCobros WITH (UPDLOCK, HOLDLOCK)
        WHERE Correlativo LIKE 'CI[0-9]%'
          AND LEN(LTRIM(RTRIM(Correlativo))) <= 9;

        IF @num IS NULL OR (@maxExistente IS NOT NULL AND @num <= @maxExistente)
            SET @num = ISNULL(@maxExistente, 3857) + 1;
    END
    ELSE IF @num IS NULL OR @num <= 0
    BEGIN
        SET @num = 1;
    END

    DECLARE @assigned varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num), 6);
    DECLARE @nextFormatted varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num + 1), 6);

    IF EXISTS (SELECT 1 FROM dbo.CorrelativosApp WHERE App = 'Planeador')
        UPDATE dbo.CorrelativosApp SET Correlativo = @nextFormatted WHERE App = 'Planeador';
    ELSE
        INSERT INTO dbo.CorrelativosApp (Correlativo, App) VALUES (@nextFormatted, 'Planeador');

    SELECT @assigned;
END
ELSE IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
BEGIN
    DECLARE @maxCobro int;
    SELECT @maxCobro = MAX(TRY_CONVERT(int, SUBSTRING(LTRIM(RTRIM(Correlativo)), 3, 20)))
    FROM dbo.CalenReportCobros WITH (UPDLOCK, HOLDLOCK)
    WHERE Correlativo LIKE 'CI[0-9]%'
      AND LEN(LTRIM(RTRIM(Correlativo))) <= 9;

    DECLARE @nextCobro int = ISNULL(@maxCobro, 0) + 1;
    SELECT 'CI' + RIGHT('000000' + CONVERT(varchar(20), @nextCobro), 6);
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

