using System.Data;
using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerFacturaRepository(SagrisaDbContext db) : IFacturaRepository
{
    public async Task<IReadOnlyCollection<Factura>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<Factura>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(codCliente))
            source = source.Where(x => x.CodCliente == codCliente.Trim());

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderByDescending(x => x.FechaEmision)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = pageNumber,
            PageSize = pageSize,
            TotalCount = total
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

        var source = (await ObtenerQueryAsync(cancellationToken)).Where(x => normalized.Contains(x.CodCliente));
        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderByDescending(x => x.FechaEmision)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(cancellationToken);

        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public async Task<Factura?> ObtenerPorNumeroAsync(string numFactura, CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.FirstOrDefaultAsync(x => x.NumFactura == numFactura.Trim(), cancellationToken);
    }

    public async Task<Factura?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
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

        var hasSv = await ObjectExistsAsync(conn, "dbo.TSAGFacturasHApp", null, cancellationToken);
        var hasGt = await ObjectExistsAsync(conn, "dbo.TSAGFacturasHApp_GT", null, cancellationToken);
        if (!hasSv && !hasGt) return list;

        var parts = new List<string>(2);
        if (hasSv) parts.Add("SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM dbo.TSAGFacturasHApp WHERE RTRIM(Documento) = @doc");
        if (hasGt) parts.Add("SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM dbo.TSAGFacturasHApp_GT WHERE RTRIM(Documento) = @doc");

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
        return list;
    }

    private async Task<IQueryable<Factura>> ObtenerQueryAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
            return db.Facturas.AsNoTracking();

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var hasPendSv = await ObjectExistsAsync(conn, "dbo.SAGListadoFacturasSV", null, cancellationToken);
        var hasPendGt = await ObjectExistsAsync(conn, "dbo.SAGListadoFacturasGT", null, cancellationToken);
        var hasHistSv = await ObjectExistsAsync(conn, "dbo.TSAGFacturasHApp", null, cancellationToken);
        var hasHistGt = await ObjectExistsAsync(conn, "dbo.TSAGFacturasHApp_GT", null, cancellationToken);

        if (!hasPendSv && !hasPendGt && !hasHistSv && !hasHistGt)
            return db.Facturas.AsNoTracking();

        var parts = new List<string>(4);
        if (hasPendSv)
        {
            parts.Add(@"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.Factura)) + '_' + RTRIM(LTRIM(f.CodigoCliente)))) AS id,
    RTRIM(LTRIM(f.Factura))                                                  AS num_factura,
    CONVERT(uniqueidentifier, NULL)                                          AS order_id,
    RTRIM(LTRIM(f.CodigoCliente))                                            AS cod_cliente,
    CONVERT(datetime2(3), DATEADD(DAY, -30, f.FechaVence))                   AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, 1)                                                     AS status,
    CONVERT(nvarchar(500), NULL)                                             AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.SAGListadoFacturasSV f
WHERE f.Factura IS NOT NULL AND RTRIM(LTRIM(f.Factura)) <> ''");
        }

        if (hasPendGt)
        {
            var excludeSv = hasPendSv ? " AND RTRIM(LTRIM(f.Factura)) NOT IN (SELECT RTRIM(LTRIM(Factura)) FROM dbo.SAGListadoFacturasSV WHERE Factura IS NOT NULL)" : string.Empty;
            parts.Add($@"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.Factura)) + '_' + RTRIM(LTRIM(f.CodigoCliente)))) AS id,
    RTRIM(LTRIM(f.Factura))                                                  AS num_factura,
    CONVERT(uniqueidentifier, NULL)                                          AS order_id,
    RTRIM(LTRIM(f.CodigoCliente))                                            AS cod_cliente,
    CONVERT(datetime2(3), DATEADD(DAY, -30, f.FechaVence))                   AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, 1)                                                     AS status,
    CONVERT(nvarchar(500), NULL)                                             AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.SAGListadoFacturasGT f
WHERE f.Factura IS NOT NULL AND RTRIM(LTRIM(f.Factura)) <> ''{excludeSv}");
        }

        if (hasHistSv)
        {
            var excludePending = hasPendSv ? " AND NOT EXISTS (SELECT 1 FROM dbo.SAGListadoFacturasSV p WHERE RTRIM(LTRIM(p.Factura)) = RTRIM(LTRIM(h.Documento)))" : string.Empty;
            parts.Add($@"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(h.Documento)) + '_' + RTRIM(LTRIM(h.CodCliente)))) AS id,
    RTRIM(LTRIM(h.Documento))                                                AS num_factura,
    CONVERT(uniqueidentifier, NULL)                                          AS order_id,
    RTRIM(LTRIM(h.CodCliente))                                               AS cod_cliente,
    CONVERT(datetime2(3), MIN(h.FechaDoc))                                   AS fecha_emision,
    CONVERT(datetime2(3), DATEADD(DAY, 30, MIN(h.FechaDoc)))                 AS fecha_vencimiento,
    CONVERT(decimal(18,2), SUM(ISNULL(h.TotalPrecio, 0)))                    AS total_factura,
    CONVERT(decimal(18,2), 0)                                                AS saldo,
    CONVERT(smallint, 4)                                                     AS status,
    CONVERT(nvarchar(500), NULL)                                             AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.TSAGFacturasHApp h
WHERE h.Documento IS NOT NULL AND RTRIM(LTRIM(h.Documento)) <> ''
  AND h.CodCliente IS NOT NULL AND RTRIM(LTRIM(h.CodCliente)) <> ''{excludePending}
GROUP BY RTRIM(LTRIM(h.Documento)), RTRIM(LTRIM(h.CodCliente))");
        }

        if (hasHistGt)
        {
            var excludePendingGt = hasPendGt ? " AND NOT EXISTS (SELECT 1 FROM dbo.SAGListadoFacturasGT p WHERE RTRIM(LTRIM(p.Factura)) = RTRIM(LTRIM(h.Documento)))" : string.Empty;
            var excludeHistSv = hasHistSv ? " AND NOT EXISTS (SELECT 1 FROM dbo.TSAGFacturasHApp s WHERE RTRIM(LTRIM(s.Documento)) = RTRIM(LTRIM(h.Documento)))" : string.Empty;
            parts.Add($@"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(h.Documento)) + '_' + RTRIM(LTRIM(h.CodCliente)))) AS id,
    RTRIM(LTRIM(h.Documento))                                                AS num_factura,
    CONVERT(uniqueidentifier, NULL)                                          AS order_id,
    RTRIM(LTRIM(h.CodCliente))                                               AS cod_cliente,
    CONVERT(datetime2(3), MIN(h.FechaDoc))                                   AS fecha_emision,
    CONVERT(datetime2(3), DATEADD(DAY, 30, MIN(h.FechaDoc)))                 AS fecha_vencimiento,
    CONVERT(decimal(18,2), SUM(ISNULL(h.TotalPrecio, 0)))                    AS total_factura,
    CONVERT(decimal(18,2), 0)                                                AS saldo,
    CONVERT(smallint, 4)                                                     AS status,
    CONVERT(nvarchar(500), NULL)                                             AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.TSAGFacturasHApp_GT h
WHERE h.Documento IS NOT NULL AND RTRIM(LTRIM(h.Documento)) <> ''
  AND h.CodCliente IS NOT NULL AND RTRIM(LTRIM(h.CodCliente)) <> ''{excludePendingGt}{excludeHistSv}
GROUP BY RTRIM(LTRIM(h.Documento)), RTRIM(LTRIM(h.CodCliente))");
        }

        var sql = string.Join("\nUNION ALL\n", parts);
        return db.Facturas.FromSqlRaw(sql).AsNoTracking();
    }

    private static async Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        string? objectType,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(objectType)
            ? "SELECT CASE WHEN OBJECT_ID(@name) IS NOT NULL THEN 1 ELSE 0 END"
            : "SELECT CASE WHEN OBJECT_ID(@name, @type) IS NOT NULL THEN 1 ELSE 0 END";
        var pName = cmd.CreateParameter();
        pName.ParameterName = "@name";
        pName.Value = objectName;
        cmd.Parameters.Add(pName);
        if (!string.IsNullOrWhiteSpace(objectType))
        {
            var pType = cmd.CreateParameter();
            pType.ParameterName = "@type";
            pType.Value = objectType;
            cmd.Parameters.Add(pType);
        }
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj != null && Convert.ToInt32(obj) == 1;
    }
}
