using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerFacturaRepository(
    SagrisaDbContext db,
    ILogger<SqlServerFacturaRepository>? logger = null) : IFacturaRepository
{
    public async Task<IReadOnlyCollection<Factura>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);

        // En Movil virgen (0% DDL), consultamos facturas pendientes + historial reciente (12 meses) sin subconsultas O(N^2)
        var cutoff = DateTime.UtcNow.AddMonths(-12);
        return await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: cutoff,
            maxHistPerCountry: 2000,
            cancellationToken: cancellationToken);
    }

    public async Task<PagedResult<Factura>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);

        if (!db.Database.IsSqlServer())
        {
            var source = db.Facturas.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(codCliente))
                source = source.Where(x => x.CodCliente == codCliente.Trim());

            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.FechaEmision)
                .Skip((page - 1) * size)
                .Take(size)
                .ToListAsync(cancellationToken);

            return new PagedResult<Factura> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var trimmedClient = string.IsNullOrWhiteSpace(codCliente) ? null : codCliente.Trim();
        var all = await QueryNativeFacturasAsync(
            codCliente: trimmedClient,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: trimmedClient is null ? DateTime.UtcNow.AddMonths(-12) : null,
            maxHistPerCountry: trimmedClient is null ? Math.Max(page * size, 500) : null,
            cancellationToken: cancellationToken);

        var items = all.Skip((page - 1) * size).Take(size).ToList();
        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
        };
    }

    public async Task<PagedResult<Factura>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 500, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);
        if (codClientes is null || codClientes.Count == 0)
        {
            return new PagedResult<Factura> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        var normalized = codClientes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
        {
            return new PagedResult<Factura> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        if (!db.Database.IsSqlServer())
        {
            var source = db.Facturas.AsNoTracking().Where(x => normalized.Contains(x.CodCliente));
            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.FechaEmision)
                .Skip((page - 1) * size)
                .Take(size)
                .ToListAsync(cancellationToken);

            return new PagedResult<Factura> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var csv = string.Join(",", normalized);
        var all = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: csv,
            numFactura: null,
            histCutoff: normalized.Count > 25 ? DateTime.UtcNow.AddMonths(-3) : null,
            maxHistPerCountry: normalized.Count > 25 ? Math.Clamp(page * size, 50, 250) : null,
            cancellationToken: cancellationToken);

        var items = all.Skip((page - 1) * size).Take(size).ToList();
        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
        };
    }

    public async Task<Factura?> ObtenerPorNumeroAsync(string numFactura, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numFactura)) return null;
        var trimmed = numFactura.Trim();

        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.NumFactura == trimmed, cancellationToken);

        var list = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: trimmed,
            histCutoff: null,
            maxHistPerCountry: null,
            cancellationToken: cancellationToken);

        return list.FirstOrDefault();
    }

    public async Task<Factura?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        var list = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: DateTime.UtcNow.AddMonths(-24),
            maxHistPerCountry: 3000,
            cancellationToken: cancellationToken);

        return list.FirstOrDefault(x => x.Id == id);
    }

    public async Task<bool> AplicarPagoAsync(Guid facturaId, decimal monto, CancellationToken cancellationToken = default)
    {
        if (db.Database.IsSqlServer())
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(cancellationToken);

            // En Movil virgen (0% DDL), dbo.facturas no existe como tabla escribible; el abono se registra en CalenReportFacturas.
            if (!await ObjectExistsAsync(conn, "dbo.facturas", "U", cancellationToken))
                return true;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var factura = await db.Facturas.FirstOrDefaultAsync(x => x.Id == facturaId, cancellationToken);

            if (factura is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            factura.Saldo = Math.Max(0, factura.Saldo - monto);
            factura.Status = factura.Saldo == 0 ? InvoiceStatus.Paid : InvoiceStatus.Partial;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        });
    }

    public async Task<IReadOnlyCollection<FacturaItemDto>> ObtenerItemsPorFacturaAsync(string numFactura, CancellationToken cancellationToken = default)
    {
        var list = new List<FacturaItemDto>();
        if (!db.Database.IsSqlServer()) return list;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var svDetail = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TSAGFacturasHApp", "dbo.SAGDetalleFacturasSV");
        var gtDetail = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TSAGFacturasHApp_GT", "dbo.SAGDetalleFacturasGT");
        if (svDetail is null && gtDetail is null) return list;

        var parts = new List<string>(2);
        if (svDetail is not null) parts.Add($"SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM {svDetail} WHERE RTRIM(Documento) = @doc");
        if (gtDetail is not null) parts.Add($"SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM {gtDetail} WHERE RTRIM(Documento) = @doc");

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.Join("\nUNION ALL\n", parts);
            var p = cmd.CreateParameter();
            p.ParameterName = "@doc";
            p.Value = numFactura.Trim();
            cmd.Parameters.Add(p);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var nom = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                var qty = reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1));
                var price = reader.IsDBNull(2) ? 0m : Convert.ToDecimal(reader.GetValue(2));
                var total = reader.IsDBNull(3) ? 0m : Convert.ToDecimal(reader.GetValue(3));
                list.Add(new FacturaItemDto(nom, qty, price, total));
            }
        }
        catch (DbException ex)
        {
            logger?.LogWarning(ex, "No fue posible consultar el detalle de factura {NumFactura} desde vistas ERP.", numFactura);
        }
        return list;
    }

    private async Task<List<Factura>> QueryNativeFacturasAsync(
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff,
        int? maxHistPerCountry,
        CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var (includeSv, includeGt) = ResolveCountryScope(codCliente, codClientesCsv, numFactura);

        var hasCxcLocal = await CanSelectAsync(conn, "dbo.SAGSaldosCXCMovilSV", cancellationToken);
        var hasPendSv = includeSv && await CanSelectAsync(conn, "dbo.SAGListadoFacturasSV", cancellationToken);
        var hasPendGt = includeGt && await CanSelectAsync(conn, "dbo.SAGListadoFacturasGT", cancellationToken);
        var saldosTable = includeSv
            ? await ResolveSelectableAsync(conn, cancellationToken, "dbo.SAGSaldosFacturasSV", "dbo.SAGSaldosFacturas")
            : (await CanSelectAsync(conn, "dbo.SAGSaldosFacturas", cancellationToken) ? "dbo.SAGSaldosFacturas" : null);
        var histSvTable = includeSv ? await ResolveSelectableAsync(conn, cancellationToken, "dbo.TSAGFacturasHApp", "dbo.SAGDetalleFacturasSV") : null;
        var histGtTable = includeGt ? await ResolveSelectableAsync(conn, cancellationToken, "dbo.TSAGFacturasHApp_GT", "dbo.SAGDetalleFacturasGT") : null;

        if (!hasCxcLocal && !hasPendSv && !hasPendGt && saldosTable is null && histSvTable is null && histGtTable is null)
            return await db.Facturas.AsNoTracking().OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);

        var cxcWhere = BuildWhereClause("f.CodCliente", "f.FAC", codCliente, codClientesCsv, numFactura, null);
        if (includeSv && !includeGt)
            cxcWhere += " AND RTRIM(LTRIM(ISNULL(f.Pais, 'SV'))) = 'SV'";
        else if (!includeSv && includeGt)
            cxcWhere += " AND RTRIM(LTRIM(ISNULL(f.Pais, 'GT'))) = 'GT'";

        var pendWhere = BuildWhereClause("f.CodigoCliente", "f.Factura", codCliente, codClientesCsv, numFactura, null);
        var histWhere = BuildWhereClause("h.CodCliente", "h.Documento", codCliente, codClientesCsv, numFactura, histCutoff);
        var topClause = maxHistPerCountry.HasValue ? $"TOP ({maxHistPerCountry.Value}) " : string.Empty;

        var viewPendParts = new List<string>(3);
        if (hasPendSv)
            viewPendParts.Add(BuildPendingSelectSql("dbo.SAGListadoFacturasSV", 2, pendWhere));

        if (hasPendGt)
            viewPendParts.Add(BuildPendingSelectSql("dbo.SAGListadoFacturasGT", 3, pendWhere));

        if (saldosTable is not null)
            viewPendParts.Add(BuildPendingSelectSql(saldosTable, 4, $"{pendWhere} AND ISNULL(f.Saldo, 0) > 0"));

        var histParts = new List<string>(2);
        if (histSvTable is not null)
            histParts.Add(BuildHistorySelectSql(histSvTable, 5, "hist_sv", topClause, histWhere, maxHistPerCountry));

        if (histGtTable is not null)
            histParts.Add(BuildHistorySelectSql(histGtTable, 6, "hist_gt", topClause, histWhere, maxHistPerCountry));

        var bestByNum = new Dictionary<string, (int Prio, Factura Item)>(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;

        // 1. Fuente local primaria en Movil (dbo.SAGSaldosCXCMovilSV: cartera abierta SV y GT sin depender de BDs externas)
        if (hasCxcLocal)
        {
            try
            {
                await ExecuteFacturaUnionAsync(
                    conn,
                    [BuildSaldosCxcSelectSql(cxcWhere)],
                    bestByNum,
                    now,
                    codCliente,
                    codClientesCsv,
                    numFactura,
                    null,
                    commandTimeoutSeconds: 20,
                    cancellationToken);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Error al consultar dbo.SAGSaldosCXCMovilSV; se continuará con fuentes alternas.");
            }
        }

        // 2. Vistas cross-database de alertas/saldos (GPSAG, NUTGT, DESARROLLOWEB) aisladas para no tumbar si falta permiso
        if (viewPendParts.Count > 0)
        {
            try
            {
                await ExecuteFacturaUnionAsync(conn, viewPendParts, bestByNum, now, codCliente, codClientesCsv, numFactura, null, commandTimeoutSeconds: 20, cancellationToken);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Vistas cross-DB de facturas pendientes no disponibles; se mantiene cartera de dbo.SAGSaldosCXCMovilSV.");
            }
        }

        // 3. Historial ERP (GPSAG / NUTGT)
        if (histParts.Count > 0)
        {
            try
            {
                await ExecuteFacturaUnionAsync(
                    conn,
                    histParts,
                    bestByNum,
                    now,
                    codCliente,
                    codClientesCsv,
                    numFactura,
                    histCutoff,
                    commandTimeoutSeconds: hasCxcLocal || viewPendParts.Count > 0 ? 18 : 30,
                    cancellationToken);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Historial ERP de facturas no disponible o excedió el tiempo; se priorizan facturas activas.");
            }
        }

        return bestByNum.Values
            .Select(x => x.Item)
            .OrderByDescending(x => x.FechaEmision)
            .ToList();
    }

    private static (bool IncludeSv, bool IncludeGt) ResolveCountryScope(string? codCliente, string? codClientesCsv, string? numFactura)
    {
        if (!string.IsNullOrWhiteSpace(numFactura))
            return (true, true);

        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            var c = codCliente.Trim();
            if (c.StartsWith("SV", StringComparison.OrdinalIgnoreCase)) return (true, false);
            if (c.StartsWith("GT", StringComparison.OrdinalIgnoreCase)) return (false, true);
            return (true, true);
        }

        if (!string.IsNullOrWhiteSpace(codClientesCsv))
        {
            var codes = codClientesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (codes.Length > 0)
            {
                var allSv = codes.All(c => c.StartsWith("SV", StringComparison.OrdinalIgnoreCase));
                if (allSv) return (true, false);
                var allGt = codes.All(c => c.StartsWith("GT", StringComparison.OrdinalIgnoreCase));
                if (allGt) return (false, true);
            }
        }

        return (true, true);
    }

    private static async Task ExecuteFacturaUnionAsync(
        DbConnection conn,
        List<string> parts,
        Dictionary<string, (int Prio, Factura Item)> bestByNum,
        DateTime now,
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = string.Join("\nUNION ALL\n", parts);
        if (!string.IsNullOrWhiteSpace(codCliente)) AddParam(cmd, "@cli", codCliente);
        if (!string.IsNullOrWhiteSpace(codClientesCsv)) AddParam(cmd, "@csv", codClientesCsv);
        if (!string.IsNullOrWhiteSpace(numFactura)) AddParam(cmd, "@num", numFactura);
        if (histCutoff.HasValue) AddParam(cmd, "@cutoff", histCutoff.Value);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var prio = reader.GetInt32(0);
            var id = reader.GetGuid(1);
            var num = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var cli = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            var emision = reader.IsDBNull(4) ? now : reader.GetDateTime(4);
            var vence = reader.IsDBNull(5) ? emision.AddDays(30) : reader.GetDateTime(5);
            var total = reader.IsDBNull(6) ? 0m : reader.GetDecimal(6);
            var saldo = reader.IsDBNull(7) ? 0m : reader.GetDecimal(7);
            var statusVal = reader.IsDBNull(8) ? (short)1 : reader.GetInt16(8);

            if (bestByNum.TryGetValue(num, out var existing) && existing.Prio <= prio)
                continue;

            bestByNum[num] = (prio, new Factura
            {
                Id = id,
                NumFactura = num,
                OrderId = null,
                CodCliente = cli,
                FechaEmision = emision,
                FechaVencimiento = vence,
                TotalFactura = total,
                Saldo = saldo,
                Status = (InvoiceStatus)statusVal,
                PdfUrl = null,
                CreatedAt = now
            });
        }
    }

    private static string BuildWhereClause(
        string clientCol,
        string docCol,
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(codCliente))
            sb.Append($" AND RTRIM(LTRIM({clientCol})) = @cli");
        if (!string.IsNullOrWhiteSpace(codClientesCsv))
            sb.Append($" AND RTRIM(LTRIM({clientCol})) IN (SELECT value FROM STRING_SPLIT(@csv, ','))");
        if (!string.IsNullOrWhiteSpace(numFactura))
            sb.Append($" AND RTRIM(LTRIM({docCol})) = @num");
        if (histCutoff.HasValue)
            sb.Append(" AND h.FechaDoc >= @cutoff");
        return sb.ToString();
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static string BuildSaldosCxcSelectSql(string cxcWhere) => $@"
SELECT
    1 AS prio,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.FAC)) + '_' + RTRIM(LTRIM(f.CodCliente)))) AS id,
    RTRIM(LTRIM(f.FAC))                                                      AS num_factura,
    RTRIM(LTRIM(f.CodCliente))                                               AS cod_cliente,
    CONVERT(datetime2(3), DATEADD(DAY, -30, f.FechaVence))                   AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, CASE WHEN f.FechaVence < GETUTCDATE() THEN 6 ELSE 1 END) AS status
FROM dbo.SAGSaldosCXCMovilSV f
WHERE f.FAC IS NOT NULL AND RTRIM(LTRIM(f.FAC)) <> ''
  AND ISNULL(f.Saldo, 0) > 0{cxcWhere}";

    private static string BuildPendingSelectSql(string tableName, int prio, string pendWhere) => $@"
SELECT
    {prio} AS prio,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.Factura)) + '_' + RTRIM(LTRIM(f.CodigoCliente)))) AS id,
    RTRIM(LTRIM(f.Factura))                                                  AS num_factura,
    RTRIM(LTRIM(f.CodigoCliente))                                            AS cod_cliente,
    CONVERT(datetime2(3), DATEADD(DAY, -30, f.FechaVence))                   AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, 1)                                                     AS status
FROM {tableName} f
WHERE f.Factura IS NOT NULL AND RTRIM(LTRIM(f.Factura)) <> ''{pendWhere}";

    private static string BuildHistorySelectSql(
        string tableName,
        int prio,
        string alias,
        string topClause,
        string histWhere,
        int? maxHistPerCountry)
    {
        var body = $@"
    SELECT {topClause}
        {prio} AS prio,
        CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(h.Documento)) + '_' + RTRIM(LTRIM(h.CodCliente)))) AS id,
        RTRIM(LTRIM(h.Documento))                                                AS num_factura,
        RTRIM(LTRIM(h.CodCliente))                                               AS cod_cliente,
        CONVERT(datetime2(3), MIN(h.FechaDoc))                                   AS fecha_emision,
        CONVERT(datetime2(3), DATEADD(DAY, 30, MIN(h.FechaDoc)))                 AS fecha_vencimiento,
        CONVERT(decimal(18,2), SUM(ISNULL(h.TotalPrecio, 0)))                    AS total_factura,
        CONVERT(decimal(18,2), 0)                                                AS saldo,
        CONVERT(smallint, 4)                                                     AS status
    FROM {tableName} h
    WHERE h.Documento IS NOT NULL AND RTRIM(LTRIM(h.Documento)) <> ''
      AND h.CodCliente IS NOT NULL AND RTRIM(LTRIM(h.CodCliente)) <> ''{histWhere}
    GROUP BY RTRIM(LTRIM(h.Documento)), RTRIM(LTRIM(h.CodCliente))";

        return maxHistPerCountry.HasValue
            ? $"SELECT * FROM (\n{body}\n    ORDER BY MIN(h.FechaDoc) DESC\n) {alias}"
            : body;
    }

    private static async Task<string?> ResolveSelectableAsync(
        DbConnection conn,
        CancellationToken cancellationToken,
        params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (await CanSelectAsync(conn, candidate, cancellationToken))
                return candidate;
        }
        return null;
    }

    private static Task<bool> CanSelectAsync(
        DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);

    private static Task<bool> ObjectExistsAsync(
        DbConnection conn,
        string objectName,
        string? objectType,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.ExistsAsync(conn, objectName, objectType, cancellationToken);
}
