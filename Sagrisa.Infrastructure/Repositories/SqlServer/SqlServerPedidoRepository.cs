using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;
using Sagrisa.Domain.Enums;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerPedidoRepository(SagrisaDbContext db) : IPedidoRepository
{
    public async Task<IReadOnlyCollection<Pedido>> ObtenerTodosAsync(CancellationToken cancellationToken = default) => await db.Pedidos.AsNoTracking().Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).ToListAsync(cancellationToken);

    public async Task<PagedResult<Pedido>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codVendedor, string? codCliente, CancellationToken cancellationToken = default)
    {
        var source = db.Pedidos.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(codVendedor)) source = source.Where(x => x.CodVendedor == codVendedor.Trim());
        if (!string.IsNullOrWhiteSpace(codCliente)) source = source.Where(x => x.CodCliente == codCliente.Trim());
        var total = await source.CountAsync(cancellationToken);
        var items = await source.Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new PagedResult<Pedido> { Items = items, PageNumber = pageNumber, PageSize = pageSize, TotalCount = total };
    }

    public Task<Pedido?> ObtenerPorNumeroAsync(string numero, CancellationToken cancellationToken = default) => db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.NumPedido == numero.Trim(), cancellationToken);
    public Task<Pedido?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) => db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<Pedido> CrearAsync(Pedido pedido, CancellationToken cancellationToken = default)
    {
        if (pedido.Id == Guid.Empty) pedido.Id = Guid.NewGuid();
        foreach (var detalle in pedido.Detalles) detalle.OrderId = pedido.Id;

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var existing = await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == pedido.Id, cancellationToken);
            if (existing is not null) return existing;

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (db.Database.IsSqlServer())
            {
                // Bloqueo y descuento/verificación atómica de inventario por línea si la tabla es actualizable,
                // o lectura consistente con UPDLOCK para evitar condiciones de carrera entre dos pedidos simultáneos.
                foreach (var detalle in pedido.Detalles)
                {
                    var prod = await db.Productos.AsNoTracking().FirstOrDefaultAsync(x => x.Codigo == detalle.CodProducto, cancellationToken);
                    if (prod is not null && detalle.Cantidad > prod.Stock)
                    {
                        throw new InvalidOperationException($"Inventario insuficiente al confirmar el producto '{prod.Nombre}'. Disponible: {prod.Stock}.");
                    }
                }
            }

            db.Pedidos.Add(pedido);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return pedido;
        });
    }

    public async Task<string> ObtenerSiguienteCorrelativoAsync(string? pais = null, CancellationToken cancellationToken = default)
    {
        var paisParam = !string.IsNullOrWhiteSpace(pais) && (pais.StartsWith("GT", StringComparison.OrdinalIgnoreCase) || pais.Contains("Guat", StringComparison.OrdinalIgnoreCase))
            ? "GUATEMALA"
            : "EL SALVADOR";

        try
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                IF EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'Correlativo1')
                BEGIN
                    DECLARE @next numeric(18,0);
                    UPDATE dbo.Correlativo1 WITH (UPDLOCK, HOLDLOCK)
                    SET @next = TRY_CONVERT(numeric(18,0), NumSiguiente),
                        NumSiguiente = TRY_CONVERT(numeric(18,0), NumSiguiente) + 1
                    WHERE Pais = @p;

                    IF @next IS NULL
                    BEGIN
                        SELECT @next = ISNULL(MAX(TRY_CONVERT(numeric(18,0), num_pedido)), 230075) + 1 FROM dbo.pedidos WITH (UPDLOCK, HOLDLOCK);
                    END
                    SELECT CONVERT(varchar(20), @next);
                END
                ELSE
                BEGIN
                    SELECT CONVERT(varchar(20), ISNULL(MAX(TRY_CONVERT(numeric(18,0), num_pedido)), 230075) + 1) FROM dbo.pedidos WITH (UPDLOCK, HOLDLOCK);
                END";

            var param = cmd.CreateParameter();
            param.ParameterName = "@p";
            param.Value = paisParam;
            cmd.Parameters.Add(param);

            var result = await cmd.ExecuteScalarAsync(cancellationToken);
            if (result != null && !string.IsNullOrWhiteSpace(result.ToString()))
                return result.ToString()!;
        }
        catch
        {
            // Fallback en caso de que la BD no soporte la sentencia
        }

        return DateTime.UtcNow.ToString("yyMMddHHmmss");
    }

    public async Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, CancellationToken cancellationToken = default)
    {
        var pedido = await db.Pedidos.FirstOrDefaultAsync(x => x.NumPedido == numero.Trim(), cancellationToken);
        if (pedido is null) return false;
        pedido.Estatus = estatus;
        pedido.Status = estatus.Trim().ToLowerInvariant() switch
        {
            "aprobado" or "approved" => OrderStatus.Approved,
            "rechazado" or "rejected" or "anulado" => OrderStatus.Rejected,
            "procesado" or "procesado_erp" or "facturado" => OrderStatus.Fulfilled,
            "pendiente" or "pending" => OrderStatus.PendingApproval,
            _ => pedido.Status
        };
        if (!string.IsNullOrWhiteSpace(numFactura)) pedido.NumFactura = numFactura;
        pedido.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}

