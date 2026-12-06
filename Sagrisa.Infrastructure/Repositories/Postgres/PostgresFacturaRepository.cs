using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.Postgres;

public sealed class PostgresFacturaRepository(SagrisaDbContext db) : IFacturaRepository
{
    public async Task<IReadOnlyCollection<Factura>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
        => await db.Facturas.AsNoTracking().OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);

    public async Task<PagedResult<Factura>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, CancellationToken cancellationToken = default)
    {
        var source = db.Facturas.AsNoTracking();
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

        var source = db.Facturas.AsNoTracking().Where(x => normalized.Contains(x.CodCliente));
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

    public Task<Factura?> ObtenerPorNumeroAsync(string numFactura, CancellationToken cancellationToken = default)
        => db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.NumFactura == numFactura.Trim(), cancellationToken);

    public Task<Factura?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        => db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<bool> AplicarPagoAsync(Guid facturaId, decimal monto, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            Factura? factura;
            if (db.Database.IsSqlServer())
            {
                factura = await db.Facturas.FirstOrDefaultAsync(x => x.Id == facturaId, cancellationToken);
            }
            else
            {
                factura = await db.Facturas
                    .FromSqlInterpolated($"select * from sagrisa.facturas where id = {facturaId} for update")
                    .SingleOrDefaultAsync(cancellationToken);
            }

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
        await using var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT Producto, Cantidad, PrecioU, TotalPrecio
FROM dbo.TSAGFacturasHApp
WHERE Documento = @doc
UNION ALL
SELECT Producto, Cantidad, PrecioU, TotalPrecio
FROM dbo.TSAGFacturasHApp_GT
WHERE Documento = @doc;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@doc";
        p.Value = numFactura.Trim();
        cmd.Parameters.Add(p);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var nom = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var qty = reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1));
            var price = reader.IsDBNull(2) ? 0m : Convert.ToDecimal(reader.GetValue(2));
            var total = reader.IsDBNull(3) ? 0m : Convert.ToDecimal(reader.GetValue(3));
            list.Add(new FacturaItemDto(nom, qty, price, total));
        }
        return list;
    }
}
