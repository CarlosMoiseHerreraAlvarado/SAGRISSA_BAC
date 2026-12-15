using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Repositorio 100 % nativo sobre dbo.PedidoEncabezado, dbo.PedidoDetalle y dbo.Correlativo1
/// (0 % DDL en Movil). Idempotencia y metadatos GPS/dirección se persisten en IPwaMetadataStore (Azure Table Storage).
/// </summary>
public sealed class SqlServerPedidoRepository(
    SagrisaDbContext db,
    IPwaMetadataStore metadataStore,
    ILogger<SqlServerPedidoRepository>? logger = null) : IPedidoRepository
{
    private const string IdemCategory = "pedido";

    public async Task<IReadOnlyCollection<Pedido>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).ToListAsync(cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return [];

        var orders = await LoadOrdersAsync(conn, null, null, null, null, null, cancellationToken);
        await AttachDetallesAsync(conn, orders, cancellationToken);
        return orders;
    }

    public async Task<PagedResult<Pedido>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codVendedor, string? codCliente, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);

        if (!db.Database.IsSqlServer())
        {
            var source = db.Pedidos.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(codVendedor)) source = source.Where(x => x.CodVendedor == codVendedor.Trim());
            if (!string.IsNullOrWhiteSpace(codCliente)) source = source.Where(x => x.CodCliente == codCliente.Trim());
            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);
            return new PagedResult<Pedido> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return new PagedResult<Pedido> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var total = await CountOrdersAsync(conn, codVendedor, codCliente, cancellationToken);
        var items = await LoadOrdersAsync(conn, codVendedor, codCliente, null, (page - 1) * size, size, cancellationToken);
        await AttachDetallesAsync(conn, items, cancellationToken);

        return new PagedResult<Pedido>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public async Task<Pedido?> ObtenerPorNumeroAsync(string numero, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numero)) return null;
        var numTrim = numero.Trim();

        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.NumPedido == numTrim, cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return null;

        var list = await LoadOrdersAsync(conn, null, null, numTrim, 0, 1, cancellationToken);
        if (list.Count == 0) return null;

        await AttachDetallesAsync(conn, list, cancellationToken);
        await EnrichOrderMetadataAsync(list[0], cancellationToken);
        return list[0];
    }

    public async Task<Pedido?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        // 1. Revisar mapeo de idempotencia en Azure Table Storage (O(1))
        var numRef = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, id, cancellationToken);
        if (!string.IsNullOrWhiteSpace(numRef))
        {
            var found = await ObtenerPorNumeroAsync(numRef, cancellationToken);
            if (found is not null)
            {
                SyncOrderId(found, id);
                return found;
            }
        }

        // 2. Buscar coincidencia por Guid determinístico entre pedidos activos en PedidoEncabezado
        var all = await ObtenerTodosAsync(cancellationToken);
        var match = all.FirstOrDefault(x => x.Id == id);
        if (match is not null)
            await EnrichOrderMetadataAsync(match, cancellationToken);
        return match;
    }

    public async Task<Pedido> CrearAsync(Pedido pedido, CancellationToken cancellationToken = default)
    {
        if (pedido.Id == Guid.Empty) pedido.Id = Guid.NewGuid();
        foreach (var detalle in pedido.Detalles) detalle.OrderId = pedido.Id;

        if (!db.Database.IsSqlServer())
        {
            var existingInMem = await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == pedido.Id, cancellationToken);
            if (existingInMem is not null) return existingInMem;
            db.Pedidos.Add(pedido);
            await db.SaveChangesAsync(cancellationToken);
            return pedido;
        }

        // 1. Reserva atómica de idempotencia en IPwaMetadataStore (Azure Table Storage)
        var reserved = await metadataStore.TryReserveIdempotencyAsync(IdemCategory, pedido.Id, pedido.NumPedido, cancellationToken);
        if (!reserved)
        {
            var existingRef = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, pedido.Id, cancellationToken);
            if (!string.IsNullOrWhiteSpace(existingRef))
            {
                var existingOrder = await ObtenerPorNumeroAsync(existingRef, cancellationToken);
                if (existingOrder is not null)
                {
                    SyncOrderId(existingOrder, pedido.Id);
                    return existingOrder;
                }
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                var conn = await OpenConnectionAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var dbTx = transaction.GetDbTransaction();

                // Verificación de inventario directa sobre tablas/vistas nativas de existencias
                var stockTables = await ResolveStockTablesAsync(conn, dbTx, pedido.Pais, cancellationToken);
                if (stockTables.Count > 0)
                {
                    foreach (var detalle in pedido.Detalles)
                    {
                        var stock = await ReadNativeStockAsync(conn, dbTx, stockTables, detalle.CodProducto, cancellationToken);
                        if (stock.HasValue && detalle.Cantidad > stock.Value)
                        {
                            throw new InvalidOperationException($"Inventario insuficiente al confirmar el producto '{detalle.NomProducto}'. Disponible: {stock.Value}.");
                        }
                    }
                }

                await InsertNativeOrderAsync(conn, dbTx, pedido, cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, pedido.Id, pedido.NumPedido, cancellationToken);
                await metadataStore.SaveOrderMetadataAsync(
                    new OrderMetadataRecord(pedido.NumPedido, pedido.Id, pedido.Latitud, pedido.Longitud, pedido.DireccionEntrega, DateTime.UtcNow),
                    cancellationToken);

                return pedido;
            });
        }
        catch
        {
            if (reserved)
                await metadataStore.ReleaseIdempotencyAsync(IdemCategory, pedido.Id, cancellationToken);
            throw;
        }
    }

    public async Task<string> ObtenerSiguienteCorrelativoAsync(string? pais = null, CancellationToken cancellationToken = default)
    {
        var paisParam = NormalizarPaisNativo(pais, null, null);

        if (!db.Database.IsSqlServer())
            return DateTime.UtcNow.ToString("yyMMddHHmmss");

        try
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
IF OBJECT_ID('dbo.Correlativo1', 'U') IS NOT NULL
BEGIN
    DECLARE @next numeric(18,0);
    UPDATE dbo.Correlativo1 WITH (UPDLOCK, HOLDLOCK)
    SET @next = TRY_CONVERT(numeric(18,0), NumSiguiente),
        NumSiguiente = TRY_CONVERT(numeric(18,0), NumSiguiente) + 1
    WHERE RTRIM(Pais) = @p AND RTRIM(IdCorrelativo) = 'PEDIDO';

    IF @next IS NULL AND OBJECT_ID('dbo.PedidoEncabezado', 'U') IS NOT NULL
    BEGIN
        SELECT @next = ISNULL(MAX(NumPedido), 230075) + 1
        FROM dbo.PedidoEncabezado WITH (UPDLOCK, HOLDLOCK)
        WHERE RTRIM(Pais) = @p;
    END
    SELECT CONVERT(varchar(20), @next);
END
ELSE IF OBJECT_ID('dbo.PedidoEncabezado', 'U') IS NOT NULL
BEGIN
    SELECT CONVERT(varchar(20), ISNULL(MAX(NumPedido), 230075) + 1)
    FROM dbo.PedidoEncabezado WITH (UPDLOCK, HOLDLOCK)
    WHERE RTRIM(Pais) = @p;
END";
            AddParam(cmd, "@p", paisParam);
            var result = await cmd.ExecuteScalarAsync(cancellationToken);
            if (result != null && result != DBNull.Value && !string.IsNullOrWhiteSpace(result.ToString()))
                return result.ToString()!.Trim();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "No fue posible obtener correlativo en dbo.Correlativo1 para Pais={Pais}.", paisParam);
        }

        return DateTime.UtcNow.ToString("yyMMddHHmmss");
    }

    public Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, CancellationToken cancellationToken = default)
        => ActualizarEstadoAsync(numero, estatus, numFactura, null, cancellationToken);

    public async Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, string? pais, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numero)) return false;
        var numTrim = numero.Trim();

        if (!db.Database.IsSqlServer())
        {
            var pedido = await db.Pedidos.FirstOrDefaultAsync(x => x.NumPedido == numTrim, cancellationToken);
            if (pedido is null) return false;
            pedido.Estatus = estatus;
            pedido.Status = MapOrderStatus(estatus);
            if (!string.IsNullOrWhiteSpace(numFactura)) pedido.NumFactura = numFactura.Trim();
            pedido.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        if (!decimal.TryParse(numTrim, NumberStyles.Number, CultureInfo.InvariantCulture, out var numNumeric))
        {
            logger?.LogWarning("ActualizarEstadoAsync recibió NumPedido no numérico: '{NumPedido}'.", numTrim);
            return false;
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return false;

        var nativeCode = MapToNativeEstatusCode(estatus);
        var hasPais = !string.IsNullOrWhiteSpace(pais);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasPais
            ? @"
UPDATE dbo.PedidoEncabezado
SET estatus = @Estatus,
    NumFactura = COALESCE(@NumFactura, NumFactura)
WHERE NumPedido = @NumPedido
  AND RTRIM(Pais) = @Pais;"
            : @"
UPDATE dbo.PedidoEncabezado
SET estatus = @Estatus,
    NumFactura = COALESCE(@NumFactura, NumFactura)
WHERE NumPedido = @NumPedido;";
        AddParam(cmd, "@Estatus", nativeCode);
        AddParam(cmd, "@NumFactura", string.IsNullOrWhiteSpace(numFactura) ? DBNull.Value : Trunc(numFactura, 20));
        AddParam(cmd, "@NumPedido", numNumeric);
        if (hasPais)
            AddParam(cmd, "@Pais", NormalizarPaisNativo(pais, null, null));

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return rows > 0;
    }

    private async Task InsertNativeOrderAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        Pedido pedido,
        CancellationToken cancellationToken)
    {
        var paisNativo = NormalizarPaisNativo(pedido.Pais, pedido.CodCliente, pedido.CodVendedor);
        var numPedidoStr = (pedido.NumPedido ?? string.Empty).Trim();
        if (!decimal.TryParse(numPedidoStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var numPedidoNumeric) || numPedidoNumeric <= 0m)
        {
            logger?.LogWarning(
                "No se insertó el pedido Id={PedidoId} en dbo.PedidoEncabezado porque NumPedido='{NumPedido}' no es numérico válido.",
                pedido.Id,
                numPedidoStr);
            throw new InvalidOperationException($"Número de pedido inválido para SQL Server nativo: '{numPedidoStr}'.");
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = dbTx;
            cmd.CommandText = @"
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
            AddParam(cmd, "@Estatus", MapToNativeEstatusCode(pedido.Estatus));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (pedido.Detalles.Count == 0) return;

        foreach (var d in pedido.Detalles)
        {
            using var detCmd = conn.CreateCommand();
            detCmd.Transaction = dbTx;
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

    private static async Task<int> CountOrdersAsync(
        System.Data.Common.DbConnection conn,
        string? codVendedor,
        string? codCliente,
        CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(codVendedor))
        {
            filters.Add("RTRIM(CodVendedor) = @CodVendedor");
            AddParam(cmd, "@CodVendedor", codVendedor.Trim());
        }
        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            filters.Add("RTRIM(CodCliente) = @CodCliente");
            AddParam(cmd, "@CodCliente", codCliente.Trim());
        }

        var where = filters.Count > 0 ? $" WHERE {string.Join(" AND ", filters)}" : string.Empty;
        cmd.CommandText = $"SELECT COUNT(*) FROM dbo.PedidoEncabezado{where};";
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj is null || obj == DBNull.Value ? 0 : Convert.ToInt32(obj);
    }

    private static async Task<List<Pedido>> LoadOrdersAsync(
        System.Data.Common.DbConnection conn,
        string? codVendedor,
        string? codCliente,
        string? numPedido,
        int? offset,
        int? take,
        CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        using var cmd = conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(codVendedor))
        {
            filters.Add("RTRIM(CodVendedor) = @CodVendedor");
            AddParam(cmd, "@CodVendedor", codVendedor.Trim());
        }
        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            filters.Add("RTRIM(CodCliente) = @CodCliente");
            AddParam(cmd, "@CodCliente", codCliente.Trim());
        }
        if (!string.IsNullOrWhiteSpace(numPedido))
        {
            if (decimal.TryParse(numPedido.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var numDec))
            {
                filters.Add("NumPedido = @NumPedido");
                AddParam(cmd, "@NumPedido", numDec);
            }
            else
            {
                return [];
            }
        }

        var where = filters.Count > 0 ? $" WHERE {string.Join(" AND ", filters)}" : string.Empty;
        var paging = offset.HasValue && take.HasValue
            ? $" OFFSET {offset.Value} ROWS FETCH NEXT {take.Value} ROWS ONLY"
            : string.Empty;

        cmd.CommandText = $@"
SELECT
    NumPedido,
    RTRIM(ISNULL(CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(Tpago, 'Contado')) AS Tpago,
    ISNULL(FechaPedido, ISNULL(FechHoraInsert, GETDATE())) AS FechaPedido,
    FechaEntrega,
    ISNULL(PlazoEntregaPedido, 2) AS PlazoEntregaPedido,
    RTRIM(ISNULL(Observacion, '')) AS Observacion,
    ISNULL(TotalPedido, 0) AS TotalPedido,
    RTRIM(ISNULL(Pais, 'EL SALVADOR')) AS Pais,
    RTRIM(ISNULL(IdDireccion, '')) AS IdDireccion,
    ISNULL(FechHoraInsert, ISNULL(FechaPedido, GETDATE())) AS FechHoraInsert,
    RTRIM(ISNULL(Origen, 'MOV')) AS Origen,
    RTRIM(ISNULL(estatus, 'Ap')) AS estatus,
    RTRIM(ISNULL(NumFactura, '')) AS NumFactura
FROM dbo.PedidoEncabezado{where}
ORDER BY ISNULL(FechaPedido, FechHoraInsert) DESC, NumPedido DESC{paging};";

        var list = new List<Pedido>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var numStr = Convert.ToDecimal(reader.GetValue(0)).ToString("0", CultureInfo.InvariantCulture);
            var estatusRaw = reader.GetString(13);
            var fechaPedido = reader.GetDateTime(4);
            var fechInsert = reader.GetDateTime(11);

            list.Add(new Pedido
            {
                Id = CreateDeterministicGuid($"sagrisa-pedido:{numStr}"),
                NumPedido = numStr,
                CodCliente = reader.GetString(1),
                CodVendedor = reader.GetString(2),
                Tpago = reader.GetString(3),
                FechaPedido = fechaPedido,
                FechaEntrega = reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                PlazoEntregaPedido = Convert.ToInt32(reader.GetValue(6)),
                Observacion = reader.GetString(7),
                TotalPedido = Convert.ToDecimal(reader.GetValue(8)),
                Pais = NormalizarPaisNativo(reader.GetString(9), reader.GetString(1), reader.GetString(2)),
                DireccionEntrega = reader.GetString(10),
                FechHoraInsert = fechInsert,
                Origen = reader.GetString(12),
                Estatus = MapFromNativeEstatusLabel(estatusRaw),
                Status = MapOrderStatus(estatusRaw),
                NumFactura = reader.GetString(14),
                CreatedAt = fechInsert,
                UpdatedAt = fechInsert,
                Detalles = []
            });
        }

        return list;
    }

    private static async Task AttachDetallesAsync(
        System.Data.Common.DbConnection conn,
        List<Pedido> orders,
        CancellationToken cancellationToken)
    {
        if (orders.Count == 0 || !await ObjectExistsAsync(conn, "dbo.PedidoDetalle", cancellationToken))
            return;

        var byNumber = orders
            .GroupBy(x => x.NumPedido, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var numbers = byNumber.Keys.ToList();

        // Consultar en bloques de 100 para no exceder límites de parámetros SQL
        for (var i = 0; i < numbers.Count; i += 100)
        {
            var chunk = numbers.Skip(i).Take(100).ToList();
            using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(chunk.Count);
            for (var j = 0; j < chunk.Count; j++)
            {
                var pName = $"@n{j}";
                paramNames.Add(pName);
                AddParam(cmd, pName, chunk[j]);
            }

            cmd.CommandText = $@"
SELECT
    RTRIM(ISNULL(NumPedido, '')) AS NumPedido,
    RTRIM(ISNULL(CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(CodProducto, '')) AS CodProducto,
    RTRIM(ISNULL(NomProducto, '')) AS NomProducto,
    RTRIM(ISNULL(Presentacion, 'Unidad')) AS Presentacion,
    ISNULL(Cantidad, 0) AS Cantidad,
    ISNULL(PrecioUnitario, 0) AS PrecioUnitario,
    ISNULL(PrecioTotal, 0) AS PrecioTotal,
    RTRIM(ISNULL(CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(Bodega, '')) AS Bodega,
    RTRIM(ISNULL(Origen, 'MOV')) AS Origen
FROM dbo.PedidoDetalle
WHERE RTRIM(NumPedido) IN ({string.Join(", ", paramNames)});";

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            int seq = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                var num = reader.GetString(0);
                if (!byNumber.TryGetValue(num, out var parents)) continue;
                seq++;
                var codCliente = reader.GetString(1);
                var codProducto = reader.GetString(2);
                var nomProducto = reader.GetString(3);
                var presentacion = reader.GetString(4);
                var cantidad = Convert.ToDecimal(reader.GetValue(5));
                var precioUnitario = Convert.ToDecimal(reader.GetValue(6));
                var precioTotal = Convert.ToDecimal(reader.GetValue(7));
                var codVendedor = reader.GetString(8);
                var bodega = reader.GetString(9);
                var origen = reader.GetString(10);

                var parent = parents.FirstOrDefault(p => string.Equals(p.CodCliente, codCliente, StringComparison.OrdinalIgnoreCase)) ?? parents[0];
                parent.Detalles.Add(new PedidoDetalle
                {
                    Id = CreateDeterministicGuid($"sagrisa-pedido-det:{num}:{codProducto}:{seq}"),
                    OrderId = parent.Id,
                    NumPedido = num,
                    CodCliente = codCliente,
                    CodProducto = codProducto,
                    NomProducto = nomProducto,
                    Presentacion = presentacion,
                    Cantidad = cantidad,
                    PrecioUnitario = precioUnitario,
                    PrecioTotal = precioTotal,
                    CodVendedor = codVendedor,
                    Bodega = bodega,
                    Origen = origen,
                    CreatedAt = parent.CreatedAt
                });
            }
        }
    }

    private async Task EnrichOrderMetadataAsync(Pedido pedido, CancellationToken cancellationToken)
    {
        var meta = await metadataStore.GetOrderMetadataAsync(pedido.NumPedido, cancellationToken);
        if (meta is null) return;
        if (meta.OrderId != Guid.Empty) SyncOrderId(pedido, meta.OrderId);
        pedido.Latitud = meta.Latitud;
        pedido.Longitud = meta.Longitud;
        if (!string.IsNullOrWhiteSpace(meta.DireccionEntrega))
            pedido.DireccionEntrega = meta.DireccionEntrega;
    }

    private static void SyncOrderId(Pedido pedido, Guid orderId)
    {
        if (orderId == Guid.Empty) return;
        pedido.Id = orderId;
        foreach (var detalle in pedido.Detalles)
            detalle.OrderId = orderId;
    }

    private static async Task<IReadOnlyList<string>> ResolveStockTablesAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        string? pais,
        CancellationToken cancellationToken)
    {
        if (await ObjectExistsAsync(conn, "dbo.SAGMovilExistencias", cancellationToken, dbTx))
            return ["dbo.SAGMovilExistencias"];

        var isGt = string.Equals(pais?.Trim(), "GUATEMALA", StringComparison.OrdinalIgnoreCase);
        var preferred = isGt ? "dbo.SAGMovilExistenciasGT" : "dbo.SAGMovilExistenciasSV";
        var secondary = isGt ? "dbo.SAGMovilExistenciasSV" : "dbo.SAGMovilExistenciasGT";

        var list = new List<string>(2);
        if (await ObjectExistsAsync(conn, preferred, cancellationToken, dbTx))
            list.Add(preferred);
        else if (await ObjectExistsAsync(conn, secondary, cancellationToken, dbTx))
            list.Add(secondary);
        return list;
    }

    private static async Task<decimal?> ReadNativeStockAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        IReadOnlyList<string> stockTables,
        string codProducto,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = dbTx;
        var unions = stockTables.Select(t => $"SELECT ISNULL(Existencia, 0) AS Existencia FROM {t} WHERE RTRIM(LTRIM(CodProducto)) = @Cod");
        cmd.CommandText = $"SELECT SUM(Existencia) FROM ({string.Join(" UNION ALL ", unions)}) AS s;";
        AddParam(cmd, "@Cod", codProducto.Trim());
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj is null || obj == DBNull.Value ? null : Convert.ToDecimal(obj);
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
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? tx = null)
        => SqlObjectMetadataCache.ExistsAsync(conn, objectName, null, cancellationToken, tx);

    private static OrderStatus MapOrderStatus(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "ap" or "aprobado" or "approved" or "ac" => OrderStatus.Approved,
        "re" or "rechazado" or "rejected" or "anulado" => OrderStatus.Rejected,
        "nu" or "procesado" or "procesado_erp" or "facturado" => OrderStatus.Fulfilled,
        "pe" or "pendiente" or "pending" => OrderStatus.PendingApproval,
        _ => OrderStatus.Approved
    };

    private static string MapFromNativeEstatusLabel(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "pe" or "pendiente" or "pending" => "Pendiente",
        "re" or "rechazado" or "rejected" or "anulado" => "Rechazado",
        "nu" or "procesado" or "procesado_erp" or "facturado" => "Procesado",
        _ => "Aprobado"
    };

    private static string MapToNativeEstatusCode(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "pe" or "pendiente" or "pending" => "Pe",
        "re" or "rechazado" or "rejected" or "anulado" => "Re",
        "nu" or "procesado" or "procesado_erp" or "facturado" => "NU",
        _ => "Ap"
    };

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

    private static Guid CreateDeterministicGuid(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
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
}
