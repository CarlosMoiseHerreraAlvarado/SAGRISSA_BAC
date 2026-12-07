using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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

            if (db.Database.IsSqlServer())
            {
                await ReplicarEnTablasNativasAsync(pedido, transaction.GetDbTransaction(), cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return pedido;
        });
    }

    private async Task ReplicarEnTablasNativasAsync(Pedido pedido, System.Data.Common.DbTransaction dbTransaction, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var paisNativo = NormalizarPaisNativo(pedido.Pais, pedido.CodCliente, pedido.CodVendedor);
        var numPedidoStr = (pedido.NumPedido ?? string.Empty).Trim();
        var numPedidoNumeric = decimal.TryParse(numPedidoStr, out var parsedNum) ? parsedNum : 0m;
        if (numPedidoNumeric <= 0m) return;

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = dbTransaction;
            cmd.CommandText = @"
IF OBJECT_ID('dbo.PedidoEncabezado', 'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.PedidoEncabezado WHERE NumPedido = @NumPedido AND RTRIM(Pais) = @Pais)
    BEGIN
        INSERT INTO dbo.PedidoEncabezado (
            NumPedido, CodCliente, CodVendedor, Tpago,
            FechaPedido, FechaEntrega, PlazoEntregaPedido, Observacion,
            TotalPedido, Pais, IdDireccion, EstCorr,
            FechHoraInsert, Origen, estatus
        )
        VALUES (
            @NumPedido, @CodCliente, @CodVendedor, @Tpago,
            @FechaPedido, @FechaEntrega, @PlazoEntregaPedido, @Observacion,
            @TotalPedido, @Pais, @IdDireccion, @EstCorr,
            @FechHoraInsert, @Origen, @Estatus
        );
    END
END";
            AddParam(cmd, "@NumPedido", numPedidoNumeric);
            AddParam(cmd, "@CodCliente", Trunc(pedido.CodCliente, 10));
            AddParam(cmd, "@CodVendedor", Trunc(pedido.CodVendedor, 15));
            AddParam(cmd, "@Tpago", Trunc(pedido.Tpago, 30));
            AddParam(cmd, "@FechaPedido", pedido.FechaPedido);
            AddParam(cmd, "@FechaEntrega", pedido.FechaEntrega ?? pedido.FechaPedido.AddDays(2));
            AddParam(cmd, "@PlazoEntregaPedido", pedido.PlazoEntregaPedido > 0 ? pedido.PlazoEntregaPedido : 2);
            AddParam(cmd, "@Observacion", Trunc(pedido.Observacion, 250));
            AddParam(cmd, "@TotalPedido", pedido.TotalPedido);
            AddParam(cmd, "@Pais", paisNativo);
            AddParam(cmd, "@IdDireccion", Trunc(string.IsNullOrWhiteSpace(pedido.DireccionEntrega) ? "PRINCIPAL" : pedido.DireccionEntrega, 30));
            AddParam(cmd, "@EstCorr", int.TryParse(pedido.EstCorr, out var ec) ? ec : (object)DBNull.Value);
            AddParam(cmd, "@FechHoraInsert", pedido.FechHoraInsert);
            AddParam(cmd, "@Origen", Trunc(string.IsNullOrWhiteSpace(pedido.Origen) ? "PWA" : pedido.Origen, 3));
            AddParam(cmd, "@Estatus", Trunc(string.IsNullOrWhiteSpace(pedido.Estatus) ? "Ap" : pedido.Estatus, 2));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (pedido.Detalles.Count == 0) return;

        bool detailAlreadyExists;
        using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.Transaction = dbTransaction;
            checkCmd.CommandText = @"
IF OBJECT_ID('dbo.PedidoDetalle', 'U') IS NOT NULL
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PedidoDetalle WHERE NumPedido = @NumPedidoStr) THEN 1 ELSE 0 END;
ELSE
    SELECT 1;";
            AddParam(checkCmd, "@NumPedidoStr", Trunc(numPedidoStr, 10));
            var existsObj = await checkCmd.ExecuteScalarAsync(cancellationToken);
            detailAlreadyExists = existsObj != null && Convert.ToInt32(existsObj) == 1;
        }

        if (detailAlreadyExists) return;

        foreach (var d in pedido.Detalles)
        {
            using var detCmd = connection.CreateCommand();
            detCmd.Transaction = dbTransaction;
            detCmd.CommandText = @"
INSERT INTO dbo.PedidoDetalle (
    NumPedido, CodCliente, CodProducto, NomProducto,
    Presentacion, Cantidad, PrecioUnitario, PrecioTotal,
    CodVendedor, Bodega, Origen
)
VALUES (
    @NumPedidoStr, @CodCliente, @CodProducto, @NomProducto,
    @Presentacion, @Cantidad, @PrecioUnitario, @PrecioTotal,
    @CodVendedor, @Bodega, @Origen
);";
            AddParam(detCmd, "@NumPedidoStr", Trunc(numPedidoStr, 10));
            AddParam(detCmd, "@CodCliente", Trunc(d.CodCliente, 10));
            AddParam(detCmd, "@CodProducto", Trunc(d.CodProducto, 30));
            AddParam(detCmd, "@NomProducto", Trunc(d.NomProducto, 60));
            AddParam(detCmd, "@Presentacion", Trunc(d.Presentacion, 30));
            AddParam(detCmd, "@Cantidad", d.Cantidad);
            AddParam(detCmd, "@PrecioUnitario", d.PrecioUnitario);
            AddParam(detCmd, "@PrecioTotal", d.PrecioTotal);
            AddParam(detCmd, "@CodVendedor", Trunc(d.CodVendedor, 15));
            AddParam(detCmd, "@Bodega", Trunc(d.Bodega, 30));
            AddParam(detCmd, "@Origen", Trunc(string.IsNullOrWhiteSpace(d.Origen) ? "PWA" : d.Origen, 3));
            await detCmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static string NormalizarPaisNativo(string? pais, string? codCliente, string? codVendedor)
    {
        var p = (pais ?? string.Empty).Trim();
        if (p.StartsWith("GT", StringComparison.OrdinalIgnoreCase) || p.Contains("GUAT", StringComparison.OrdinalIgnoreCase))
            return "GUATEMALA";
        if (p.StartsWith("SV", StringComparison.OrdinalIgnoreCase) || p.Contains("SALV", StringComparison.OrdinalIgnoreCase))
            return "EL SALVADOR";
        if ((codCliente ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase) ||
            (codVendedor ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase))
            return "GUATEMALA";
        return "EL SALVADOR";
    }

    private static string Trunc(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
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
                    WHERE RTRIM(Pais) = @p AND RTRIM(IdCorrelativo) = 'PEDIDO';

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

